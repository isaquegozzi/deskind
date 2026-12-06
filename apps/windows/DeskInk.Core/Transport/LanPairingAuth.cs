using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskInk.Core.Protocol;

namespace DeskInk.Core.Transport;

public static class LanPairingAuthProtocol
{
    public const string PinAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    public const int PinLength = 8;
    public const int PinPbkdf2Iterations = 60_000;
    public const int PinProofBytes = 32;
    public const int ServerNonceBytes = 32;
    public const int MaxFailedPairingAttempts = 5;
    public const string NistP256CurveOid = "1.2.840.10045.3.1.7";

    public static readonly TimeSpan DefaultPairingWindow = TimeSpan.FromMinutes(2);

    private static readonly byte[] PinDomainBytes = Encoding.ASCII.GetBytes("DeskInk-LAN-Pair-PIN-v2");
    private static readonly byte[] AuthDomainBytes = Encoding.ASCII.GetBytes("DeskInk-LAN-Auth-v2");

    public static byte[] CreateServerNonce()
    {
        var nonce = new byte[ServerNonceBytes];
        do
        {
            RandomNumberGenerator.Fill(nonce);
        } while (IsAllZero(nonce));
        return nonce;
    }

    public static string GeneratePairingPin()
    {
        Span<char> chars = stackalloc char[PinLength];
        for (var index = 0; index < PinLength; index++)
        {
            chars[index] = PinAlphabet[RandomNumberGenerator.GetInt32(PinAlphabet.Length)];
        }
        return new string(chars);
    }

    public static string FormatPin(string normalizedPin)
    {
        var normalized = NormalizePin(normalizedPin);
        return $"{normalized[..4]}-{normalized[4..]}";
    }

    public static string NormalizePin(string? rawPin)
    {
        if (!TryNormalizePin(rawPin, out var normalized))
            throw new ArgumentException("PIN de pareamento deve ter 8 caracteres válidos (XXXX-XXXX).", nameof(rawPin));
        return normalized;
    }

    public static bool TryNormalizePin(string? rawPin, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPin)) return false;
        var builder = new StringBuilder(PinLength);
        foreach (var ch in rawPin)
        {
            if (char.IsWhiteSpace(ch) || ch == '-') continue;
            var upper = char.ToUpperInvariant(ch);
            if (!PinAlphabet.Contains(upper, StringComparison.Ordinal)) return false;
            builder.Append(upper);
            if (builder.Length > PinLength) return false;
        }
        if (builder.Length != PinLength) return false;
        normalized = builder.ToString();
        return true;
    }

    public static string SanitizeClientName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Android Tablet";
        var cleaned = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            if (!char.IsControl(ch)) cleaned.Append(ch);
        }
        var value = cleaned.ToString().Trim();
        if (value.Length == 0) return "Android Tablet";
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= ControlProtocolV1.LanMaxClientNameBytes) return value;

        var length = ControlProtocolV1.LanMaxClientNameBytes;
        while (length > 0 && (bytes[length - 1] & 0b1100_0000) == 0b1000_0000)
        {
            length--;
        }
        if (length > 0 && (bytes[length - 1] & 0b1000_0000) != 0)
        {
            length--;
        }
        return length > 0 ? Encoding.UTF8.GetString(bytes, 0, length) : "Android Tablet";
    }

    public static byte[] ComputePinProof(
        string normalizedPin,
        ReadOnlySpan<byte> hostCertFingerprint,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientPublicKeySpki)
    {
        var pin = NormalizePin(normalizedPin);
        var pinBytes = Encoding.UTF8.GetBytes(pin);
        try
        {
            return ComputePinProof(pinBytes, hostCertFingerprint, serverNonce, clientPublicKeySpki);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pinBytes);
        }
    }

    public static byte[] ComputePinProof(
        ReadOnlySpan<byte> normalizedPinUtf8,
        ReadOnlySpan<byte> hostCertFingerprint,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientPublicKeySpki)
    {
        if (normalizedPinUtf8.Length != PinLength)
            throw new ArgumentException("Normalized PIN must be 8 ASCII bytes.", nameof(normalizedPinUtf8));
        if (hostCertFingerprint.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("Host certificate fingerprint must be SHA-256.", nameof(hostCertFingerprint));
        if (serverNonce.Length != ServerNonceBytes)
            throw new ArgumentException("Server nonce must be 32 bytes.", nameof(serverNonce));
        if (clientPublicKeySpki.Length is < ControlProtocolV1.LanMinClientPublicKeyBytes
            or > ControlProtocolV1.LanMaxClientPublicKeyBytes)
            throw new ArgumentException("Client public key SPKI length is outside limits.", nameof(clientPublicKeySpki));

        var saltInput = new byte[PinDomainBytes.Length + hostCertFingerprint.Length + serverNonce.Length + clientPublicKeySpki.Length];
        var span = saltInput.AsSpan();
        PinDomainBytes.CopyTo(span);
        var offset = PinDomainBytes.Length;
        hostCertFingerprint.CopyTo(span[offset..]);
        offset += hostCertFingerprint.Length;
        serverNonce.CopyTo(span[offset..]);
        offset += serverNonce.Length;
        clientPublicKeySpki.CopyTo(span[offset..]);

        Span<byte> salt = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(saltInput, salt);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(
                normalizedPinUtf8,
                salt,
                PinPbkdf2Iterations,
                HashAlgorithmName.SHA256,
                PinProofBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    public static byte[] BuildAuthTranscript(
        ReadOnlySpan<byte> hostCertFingerprint,
        ReadOnlySpan<byte> serverNonce,
        LanAuthMode authMode,
        ReadOnlySpan<byte> pinProof,
        ReadOnlySpan<byte> clientPublicKeySpki,
        ReadOnlySpan<byte> clientNameUtf8)
    {
        if (hostCertFingerprint.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("Host certificate fingerprint must be SHA-256.", nameof(hostCertFingerprint));
        if (serverNonce.Length != ServerNonceBytes)
            throw new ArgumentException("Server nonce must be 32 bytes.", nameof(serverNonce));
        if (pinProof.Length != PinProofBytes)
            throw new ArgumentException("PIN proof must be 32 bytes.", nameof(pinProof));
        if (clientPublicKeySpki.Length is < ControlProtocolV1.LanMinClientPublicKeyBytes
            or > ControlProtocolV1.LanMaxClientPublicKeyBytes)
            throw new ArgumentException("Client public key SPKI length is outside limits.", nameof(clientPublicKeySpki));
        if (clientNameUtf8.Length > ControlProtocolV1.LanMaxClientNameBytes)
            throw new ArgumentException("Client name UTF-8 length exceeds limit.", nameof(clientNameUtf8));

        var totalBytes = AuthDomainBytes.Length +
            hostCertFingerprint.Length +
            serverNonce.Length +
            1 +
            pinProof.Length +
            2 + clientPublicKeySpki.Length +
            2 + clientNameUtf8.Length;
        var transcript = new byte[totalBytes];
        var span = transcript.AsSpan();
        var offset = 0;

        AuthDomainBytes.CopyTo(span[offset..]);
        offset += AuthDomainBytes.Length;

        hostCertFingerprint.CopyTo(span[offset..]);
        offset += hostCertFingerprint.Length;

        serverNonce.CopyTo(span[offset..]);
        offset += serverNonce.Length;

        span[offset++] = (byte)authMode;

        pinProof.CopyTo(span[offset..]);
        offset += pinProof.Length;

        BinaryPrimitives.WriteUInt16LittleEndian(span[offset..(offset + 2)], checked((ushort)clientPublicKeySpki.Length));
        offset += 2;
        clientPublicKeySpki.CopyTo(span[offset..]);
        offset += clientPublicKeySpki.Length;

        BinaryPrimitives.WriteUInt16LittleEndian(span[offset..(offset + 2)], checked((ushort)clientNameUtf8.Length));
        offset += 2;
        clientNameUtf8.CopyTo(span[offset..]);

        return transcript;
    }

    public static bool IsValidP256PublicKeySpki(ReadOnlySpan<byte> clientPublicKeySpki)
    {
        if (clientPublicKeySpki.Length is < ControlProtocolV1.LanMinClientPublicKeyBytes
            or > ControlProtocolV1.LanMaxClientPublicKeyBytes)
        {
            return false;
        }
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(clientPublicKeySpki, out var bytesRead);
            if (bytesRead != clientPublicKeySpki.Length || key.KeySize != 256) return false;
            var parameters = key.ExportParameters(includePrivateParameters: false);
            return string.Equals(parameters.Curve.Oid?.Value, NistP256CurveOid, StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static bool VerifyClientSignature(
        ReadOnlySpan<byte> clientPublicKeySpki,
        ReadOnlySpan<byte> transcript,
        ReadOnlySpan<byte> signatureDer)
    {
        if (clientPublicKeySpki.Length is < ControlProtocolV1.LanMinClientPublicKeyBytes
            or > ControlProtocolV1.LanMaxClientPublicKeyBytes)
        {
            return false;
        }
        if (signatureDer.Length is < ControlProtocolV1.LanMinSignatureBytes
            or > ControlProtocolV1.LanMaxSignatureBytes)
        {
            return false;
        }
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(clientPublicKeySpki, out var bytesRead);
            if (bytesRead != clientPublicKeySpki.Length || key.KeySize != 256) return false;
            var parameters = key.ExportParameters(includePrivateParameters: false);
            if (!string.Equals(parameters.Curve.Oid?.Value, NistP256CurveOid, StringComparison.Ordinal))
            {
                return false;
            }
            return key.VerifyData(
                transcript,
                signatureDer,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static string ComputePublicKeyFingerprintHex(ReadOnlySpan<byte> clientPublicKeySpki) =>
        Convert.ToHexString(SHA256.HashData(clientPublicKeySpki));

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
    {
        byte accumulator = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            accumulator |= bytes[index];
        }
        return accumulator == 0;
    }
}

public sealed record TrustedLanClient(
    string KeyFingerprintHex,
    byte[] PublicKeySpki,
    string DeviceName,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset LastSeenUtc);

public sealed class LanTrustedClientStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _storagePath;
    private readonly Dictionary<string, TrustedLanClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public LanTrustedClientStore(string? storagePath = null)
    {
        _storagePath = storagePath;
        if (!string.IsNullOrWhiteSpace(storagePath))
        {
            LoadFromDisk(storagePath);
        }
    }

    public int Count
    {
        get
        {
            lock (_gate) return _clients.Count;
        }
    }

    public IReadOnlyList<TrustedLanClient> List()
    {
        lock (_gate)
        {
            return _clients.Values
                .OrderByDescending(client => client.LastSeenUtc)
                .ToArray();
        }
    }

    public bool TryGetTrusted(ReadOnlySpan<byte> clientPublicKeySpki, out TrustedLanClient? client)
    {
        var fingerprint = LanPairingAuthProtocol.ComputePublicKeyFingerprintHex(clientPublicKeySpki);
        lock (_gate)
        {
            if (_clients.TryGetValue(fingerprint, out var candidate) &&
                candidate.PublicKeySpki.Length == clientPublicKeySpki.Length &&
                CryptographicOperations.FixedTimeEquals(candidate.PublicKeySpki, clientPublicKeySpki))
            {
                client = candidate;
                return true;
            }
        }
        client = null;
        return false;
    }

    public TrustedLanClient TrustClient(byte[] clientPublicKeySpki, string? deviceName, DateTimeOffset nowUtc)
    {
        if (!LanPairingAuthProtocol.IsValidP256PublicKeySpki(clientPublicKeySpki))
            throw new ArgumentException("Client public key must be a valid NIST P-256 SPKI.", nameof(clientPublicKeySpki));
        var fingerprint = LanPairingAuthProtocol.ComputePublicKeyFingerprintHex(clientPublicKeySpki);
        var sanitizedName = LanPairingAuthProtocol.SanitizeClientName(deviceName);
        var keyCopy = clientPublicKeySpki.ToArray();
        TrustedLanClient entry;
        lock (_gate)
        {
            var pairedAt = _clients.TryGetValue(fingerprint, out var existing) ? existing.PairedAtUtc : nowUtc;
            entry = new TrustedLanClient(fingerprint, keyCopy, sanitizedName, pairedAt, nowUtc);
            _clients[fingerprint] = entry;
            SaveLocked();
        }
        return entry;
    }

    public void TouchLastSeen(string keyFingerprintHex, DateTimeOffset nowUtc, string? updatedName = null)
    {
        lock (_gate)
        {
            if (!_clients.TryGetValue(keyFingerprintHex, out var existing)) return;
            var name = string.IsNullOrWhiteSpace(updatedName)
                ? existing.DeviceName
                : LanPairingAuthProtocol.SanitizeClientName(updatedName);
            _clients[keyFingerprintHex] = existing with { LastSeenUtc = nowUtc, DeviceName = name };
            SaveLocked();
        }
    }

    public bool Remove(string keyFingerprintHex)
    {
        lock (_gate)
        {
            var removed = _clients.Remove(keyFingerprintHex);
            if (removed) SaveLocked();
            return removed;
        }
    }

    public void RevokeAll()
    {
        lock (_gate)
        {
            if (_clients.Count == 0) return;
            _clients.Clear();
            SaveLocked();
        }
    }

    private void LoadFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize<TrustedStoreDto>(json, JsonOptions);
            if (dto?.Clients is null) return;
            lock (_gate)
            {
                foreach (var item in dto.Clients)
                {
                    if (string.IsNullOrWhiteSpace(item.PublicKeySpkiBase64)) continue;
                    byte[] spki;
                    try { spki = Convert.FromBase64String(item.PublicKeySpkiBase64); }
                    catch (FormatException) { continue; }
                    if (!LanPairingAuthProtocol.IsValidP256PublicKeySpki(spki)) continue;
                    var fingerprint = LanPairingAuthProtocol.ComputePublicKeyFingerprintHex(spki);
                    _clients[fingerprint] = new TrustedLanClient(
                        fingerprint,
                        spki,
                        LanPairingAuthProtocol.SanitizeClientName(item.DeviceName),
                        item.PairedAtUtc == default ? DateTimeOffset.UtcNow : item.PairedAtUtc,
                        item.LastSeenUtc == default ? DateTimeOffset.UtcNow : item.LastSeenUtc);
                }
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"TRUSTED CLIENTS LOAD WARNING {exception.GetType().Name}: {exception.Message}; starting empty");
        }
    }

    private void SaveLocked()
    {
        if (string.IsNullOrWhiteSpace(_storagePath)) return;
        try
        {
            var directory = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var dto = new TrustedStoreDto
            {
                Version = 1,
                Clients = _clients.Values.Select(client => new TrustedClientDto
                {
                    KeyFingerprintHex = client.KeyFingerprintHex,
                    PublicKeySpkiBase64 = Convert.ToBase64String(client.PublicKeySpki),
                    DeviceName = client.DeviceName,
                    PairedAtUtc = client.PairedAtUtc,
                    LastSeenUtc = client.LastSeenUtc,
                }).ToList(),
            };
            var json = JsonSerializer.Serialize(dto, JsonOptions);
            var tempPath = $"{_storagePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _storagePath, overwrite: true);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"TRUSTED CLIENTS SAVE ERROR {exception.GetType().Name}: {exception.Message}");
        }
    }

    private sealed class TrustedStoreDto
    {
        public int Version { get; set; } = 1;
        public List<TrustedClientDto> Clients { get; set; } = [];
    }

    private sealed class TrustedClientDto
    {
        public string KeyFingerprintHex { get; set; } = string.Empty;
        public string PublicKeySpkiBase64 { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public DateTimeOffset PairedAtUtc { get; set; }
        public DateTimeOffset LastSeenUtc { get; set; }
    }
}

public readonly record struct LanPairingWindowSnapshot(
    bool IsOpen,
    string? FormattedPin,
    DateTimeOffset? ExpiresAtUtc,
    int RemainingAttempts);

public sealed record LanAuthResult(
    bool Authenticated,
    LanPairRejectReason? RejectReason,
    string? ClientKeyFingerprintHex,
    string? ClientName,
    bool NewlyPaired)
{
    public static LanAuthResult Approved(string keyFingerprintHex, string clientName, bool newlyPaired) =>
        new(true, null, keyFingerprintHex, clientName, newlyPaired);

    public static LanAuthResult Rejected(LanPairRejectReason reason) =>
        new(false, reason, null, null, false);
}

public sealed class LanPairingAuthenticator : IDisposable
{
    private readonly object _pairingGate = new();
    private readonly LanTrustedClientStore _trustedClients;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly int _maxFailedAttempts;
    private readonly TimeSpan _defaultWindow;

    private byte[]? _activePinUtf8;
    private DateTimeOffset _expiresAtUtc;
    private int _failedAttempts;
    private int _inFlightPinAttempts;
    private long _windowGeneration;
    private long _totalPinProofEvaluations;

    public LanPairingAuthenticator(
        LanTrustedClientStore trustedClients,
        Func<DateTimeOffset>? utcNow = null,
        int maxFailedAttempts = LanPairingAuthProtocol.MaxFailedPairingAttempts,
        TimeSpan? defaultWindow = null)
    {
        _trustedClients = trustedClients ?? throw new ArgumentNullException(nameof(trustedClients));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        if (maxFailedAttempts <= 0) throw new ArgumentOutOfRangeException(nameof(maxFailedAttempts));
        _maxFailedAttempts = maxFailedAttempts;
        _defaultWindow = defaultWindow ?? LanPairingAuthProtocol.DefaultPairingWindow;
        if (_defaultWindow <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(defaultWindow));
    }

    public LanTrustedClientStore TrustedClients => _trustedClients;
    public long TotalPinProofEvaluations => Interlocked.Read(ref _totalPinProofEvaluations);

    public LanPairingWindowSnapshot StartPairingWindow(TimeSpan? lifetime = null)
    {
        var window = lifetime ?? _defaultWindow;
        if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lifetime));
        var pin = LanPairingAuthProtocol.GeneratePairingPin();
        var pinBytes = Encoding.UTF8.GetBytes(pin);
        var now = _utcNow();
        var expiresAt = now.Add(window);
        lock (_pairingGate)
        {
            ClearActivePinLocked();
            _activePinUtf8 = pinBytes;
            _expiresAtUtc = expiresAt;
            _failedAttempts = 0;
            _inFlightPinAttempts = 0;
            _windowGeneration++;
        }
        return new LanPairingWindowSnapshot(
            IsOpen: true,
            FormattedPin: LanPairingAuthProtocol.FormatPin(pin),
            ExpiresAtUtc: expiresAt,
            RemainingAttempts: _maxFailedAttempts);
    }

    public void CancelPairingWindow()
    {
        lock (_pairingGate)
        {
            ClearActivePinLocked();
            _windowGeneration++;
        }
    }

    public LanPairingWindowSnapshot GetPairingWindowSnapshot()
    {
        var now = _utcNow();
        lock (_pairingGate)
        {
            if (_activePinUtf8 is null)
                return new LanPairingWindowSnapshot(false, null, null, 0);
            if (now >= _expiresAtUtc || _failedAttempts >= _maxFailedAttempts)
            {
                ClearActivePinLocked();
                return new LanPairingWindowSnapshot(false, null, null, 0);
            }
            var pinText = Encoding.UTF8.GetString(_activePinUtf8);
            return new LanPairingWindowSnapshot(
                IsOpen: true,
                FormattedPin: LanPairingAuthProtocol.FormatPin(pinText),
                ExpiresAtUtc: _expiresAtUtc,
                RemainingAttempts: Math.Max(0, _maxFailedAttempts - _failedAttempts - _inFlightPinAttempts));
        }
    }

    public LanAuthResult Authenticate(
        ReadOnlySpan<byte> hostCertFingerprint,
        ReadOnlySpan<byte> serverNonce,
        LanPairConfirmMessage confirm)
    {
        if (hostCertFingerprint.Length != SHA256.HashSizeInBytes ||
            confirm.CertificateFingerprint.Length != SHA256.HashSizeInBytes ||
            !CryptographicOperations.FixedTimeEquals(hostCertFingerprint, confirm.CertificateFingerprint))
        {
            return LanAuthResult.Rejected(LanPairRejectReason.InvalidSignature);
        }
        if (serverNonce.Length != LanPairingAuthProtocol.ServerNonceBytes)
        {
            return LanAuthResult.Rejected(LanPairRejectReason.InvalidSignature);
        }

        var clientNameUtf8 = Encoding.UTF8.GetBytes(confirm.ClientName ?? string.Empty);
        if (clientNameUtf8.Length > ControlProtocolV1.LanMaxClientNameBytes)
        {
            return LanAuthResult.Rejected(LanPairRejectReason.InvalidSignature);
        }

        var transcript = LanPairingAuthProtocol.BuildAuthTranscript(
            hostCertFingerprint,
            serverNonce,
            confirm.AuthMode,
            confirm.PinProof,
            confirm.ClientPublicKeySpki,
            clientNameUtf8);

        if (!LanPairingAuthProtocol.VerifyClientSignature(
            confirm.ClientPublicKeySpki,
            transcript,
            confirm.SignatureDer))
        {
            return LanAuthResult.Rejected(LanPairRejectReason.InvalidSignature);
        }

        var now = _utcNow();
        var keyFingerprint = LanPairingAuthProtocol.ComputePublicKeyFingerprintHex(confirm.ClientPublicKeySpki);

        if (confirm.AuthMode == LanAuthMode.Reconnect)
        {
            if (!_trustedClients.TryGetTrusted(confirm.ClientPublicKeySpki, out var trusted) || trusted is null)
            {
                return LanAuthResult.Rejected(LanPairRejectReason.PairingRequired);
            }
            _trustedClients.TouchLastSeen(trusted.KeyFingerprintHex, now, confirm.ClientName);
            return LanAuthResult.Approved(
                trusted.KeyFingerprintHex,
                LanPairingAuthProtocol.SanitizeClientName(confirm.ClientName),
                newlyPaired: false);
        }

        if (confirm.AuthMode != LanAuthMode.PairWithPin)
        {
            return LanAuthResult.Rejected(LanPairRejectReason.InvalidSignature);
        }

        byte[] pinCopy;
        long generation;
        lock (_pairingGate)
        {
            if (_activePinUtf8 is null)
                return LanAuthResult.Rejected(LanPairRejectReason.InvalidOrExpiredPin);
            if (now >= _expiresAtUtc)
            {
                ClearActivePinLocked();
                _windowGeneration++;
                return LanAuthResult.Rejected(LanPairRejectReason.InvalidOrExpiredPin);
            }
            if (_failedAttempts >= _maxFailedAttempts)
            {
                ClearActivePinLocked();
                _windowGeneration++;
                return LanAuthResult.Rejected(LanPairRejectReason.RateLimited);
            }
            if (_failedAttempts + _inFlightPinAttempts >= _maxFailedAttempts)
            {
                return LanAuthResult.Rejected(LanPairRejectReason.RateLimited);
            }
            pinCopy = _activePinUtf8.ToArray();
            generation = _windowGeneration;
            _inFlightPinAttempts++;
        }

        bool pinMatched;
        byte[]? expectedProof = null;
        try
        {
            Interlocked.Increment(ref _totalPinProofEvaluations);
            try
            {
                expectedProof = LanPairingAuthProtocol.ComputePinProof(
                    pinCopy,
                    hostCertFingerprint,
                    serverNonce,
                    confirm.ClientPublicKeySpki);
                pinMatched = CryptographicOperations.FixedTimeEquals(expectedProof, confirm.PinProof);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pinCopy);
                if (expectedProof is not null) CryptographicOperations.ZeroMemory(expectedProof);
            }

            var verifyNow = _utcNow();
            lock (_pairingGate)
            {
                if (_windowGeneration != generation || _activePinUtf8 is null || verifyNow >= _expiresAtUtc)
                {
                    if (_windowGeneration == generation && _inFlightPinAttempts > 0) _inFlightPinAttempts--;
                    if (_activePinUtf8 is not null && verifyNow >= _expiresAtUtc)
                    {
                        ClearActivePinLocked();
                        _windowGeneration++;
                    }
                    return LanAuthResult.Rejected(LanPairRejectReason.InvalidOrExpiredPin);
                }

                if (_inFlightPinAttempts > 0) _inFlightPinAttempts--;

                if (!pinMatched)
                {
                    _failedAttempts++;
                    if (_failedAttempts >= _maxFailedAttempts)
                    {
                        ClearActivePinLocked();
                        _windowGeneration++;
                        return LanAuthResult.Rejected(LanPairRejectReason.RateLimited);
                    }
                    return LanAuthResult.Rejected(LanPairRejectReason.InvalidOrExpiredPin);
                }

                // Single-use pairing PIN: wipe immediately upon successful verification.
                ClearActivePinLocked();
                _windowGeneration++;
            }

            var trustedClient = _trustedClients.TrustClient(confirm.ClientPublicKeySpki, confirm.ClientName, verifyNow);
            return LanAuthResult.Approved(trustedClient.KeyFingerprintHex, trustedClient.DeviceName, newlyPaired: true);
        }
        catch
        {
            lock (_pairingGate)
            {
                if (_windowGeneration == generation && _inFlightPinAttempts > 0)
                {
                    _inFlightPinAttempts--;
                }
            }
            throw;
        }
    }

    public void Dispose()
    {
        lock (_pairingGate)
        {
            ClearActivePinLocked();
            _windowGeneration++;
        }
    }

    private void ClearActivePinLocked()
    {
        if (_activePinUtf8 is not null)
        {
            CryptographicOperations.ZeroMemory(_activePinUtf8);
            _activePinUtf8 = null;
        }
        _expiresAtUtc = default;
        _failedAttempts = 0;
        _inFlightPinAttempts = 0;
    }
}

public sealed class LanPreAuthRateLimiter
{
    private readonly object _gate = new();
    private readonly int _maxGlobalConcurrent;
    private readonly int _maxPerIpConcurrent;
    private readonly Dictionary<IPAddress, int> _perIpCounts = [];
    private int _globalCount;

    public LanPreAuthRateLimiter(int maxGlobalConcurrent = 16, int maxPerIpConcurrent = 2)
    {
        if (maxGlobalConcurrent <= 0) throw new ArgumentOutOfRangeException(nameof(maxGlobalConcurrent));
        if (maxPerIpConcurrent <= 0 || maxPerIpConcurrent > maxGlobalConcurrent)
            throw new ArgumentOutOfRangeException(nameof(maxPerIpConcurrent));
        _maxGlobalConcurrent = maxGlobalConcurrent;
        _maxPerIpConcurrent = maxPerIpConcurrent;
    }

    public int ActiveGlobalCount
    {
        get
        {
            lock (_gate) return _globalCount;
        }
    }

    public int TrackedIpCount
    {
        get
        {
            lock (_gate) return _perIpCounts.Count;
        }
    }

    public bool TryAcquire(IPAddress? remoteAddress, out LanPreAuthLease? lease)
    {
        var key = NormalizeAddress(remoteAddress);
        lock (_gate)
        {
            if (_globalCount >= _maxGlobalConcurrent)
            {
                lease = null;
                return false;
            }
            _perIpCounts.TryGetValue(key, out var ipCount);
            if (ipCount >= _maxPerIpConcurrent)
            {
                lease = null;
                return false;
            }
            _globalCount++;
            _perIpCounts[key] = ipCount + 1;
            lease = new LanPreAuthLease(this, key);
            return true;
        }
    }

    private void Release(IPAddress key)
    {
        lock (_gate)
        {
            if (_globalCount > 0) _globalCount--;
            if (_perIpCounts.TryGetValue(key, out var ipCount))
            {
                if (ipCount <= 1)
                {
                    _perIpCounts.Remove(key);
                }
                else
                {
                    _perIpCounts[key] = ipCount - 1;
                }
            }
        }
    }

    private static IPAddress NormalizeAddress(IPAddress? address)
    {
        if (address is null) return IPAddress.None;
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    public sealed class LanPreAuthLease : IDisposable
    {
        private readonly LanPreAuthRateLimiter _owner;
        private readonly IPAddress _key;
        private int _released;

        internal LanPreAuthLease(LanPreAuthRateLimiter owner, IPAddress key)
        {
            _owner = owner;
            _key = key;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _owner.Release(_key);
            }
        }
    }
}

public sealed class LanSessionArbiter
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _staleThreshold;

    private string? _activeClientKeyFingerprintHex;
    private CancellationTokenSource? _activeSessionCts;
    private DateTimeOffset _lastActivityUtc;

    public LanSessionArbiter(
        TimeSpan staleThreshold,
        Func<DateTimeOffset>? utcNow = null)
    {
        if (staleThreshold <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(staleThreshold));
        _staleThreshold = staleThreshold;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public bool HasActiveSession
    {
        get
        {
            lock (_gate) return _activeSessionCts is not null;
        }
    }

    public string? ActiveClientKeyFingerprintHex
    {
        get
        {
            lock (_gate) return _activeClientKeyFingerprintHex;
        }
    }

    public bool TryRequestTakeover(LanAuthResult authResult)
    {
        if (!authResult.Authenticated || string.IsNullOrWhiteSpace(authResult.ClientKeyFingerprintHex))
        {
            // Never allow an unauthenticated peer to disturb or supersede an active LAN session.
            return false;
        }

        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            if (_activeSessionCts is null) return true;

            var sameAuthenticatedClient = string.Equals(
                _activeClientKeyFingerprintHex,
                authResult.ClientKeyFingerprintHex,
                StringComparison.OrdinalIgnoreCase);
            var isStale = (_utcNow() - _lastActivityUtc) >= _staleThreshold;

            if (!sameAuthenticatedClient && !authResult.NewlyPaired && !isStale)
            {
                return false;
            }

            toCancel = _activeSessionCts;
        }

        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        return true;
    }

    public void Activate(string authenticatedClientKeyFingerprintHex, CancellationTokenSource sessionCts)
    {
        if (string.IsNullOrWhiteSpace(authenticatedClientKeyFingerprintHex))
            throw new ArgumentException("Authenticated client fingerprint is required.", nameof(authenticatedClientKeyFingerprintHex));
        ArgumentNullException.ThrowIfNull(sessionCts);

        lock (_gate)
        {
            _activeClientKeyFingerprintHex = authenticatedClientKeyFingerprintHex;
            _activeSessionCts = sessionCts;
            _lastActivityUtc = _utcNow();
        }
    }

    public void RecordActivity()
    {
        lock (_gate)
        {
            if (_activeSessionCts is not null)
            {
                _lastActivityUtc = _utcNow();
            }
        }
    }

    public void Deactivate(CancellationTokenSource sessionCts)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_activeSessionCts, sessionCts)) return;
            _activeSessionCts = null;
            _activeClientKeyFingerprintHex = null;
            _lastActivityUtc = default;
        }
    }

    public void CancelActive()
    {
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            toCancel = _activeSessionCts;
            _activeSessionCts = null;
            _activeClientKeyFingerprintHex = null;
            _lastActivityUtc = default;
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
