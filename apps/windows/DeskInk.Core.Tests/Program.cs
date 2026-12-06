using DeskInk.Core;
using DeskInk.Core.Input;
using DeskInk.Core.Overlay;
using DeskInk.Core.Protocol;
using DeskInk.Core.Transport;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

var failures = new List<string>();

Run("foundation configuration", TestFoundationConfiguration);
Run("golden vector decode", TestGoldenVectorDecode);
Run("golden vector encode", TestGoldenVectorEncode);
Run("malformed frames", TestMalformedFrames);
Run("sequence tracking", TestSequenceTracking);
Run("pen state failsafe", TestPenStateFailsafe);
Run("control handshake codec", TestControlHandshakeCodec);
Run("TCP stream framing", TestStreamFraming);
Run("LAN authenticated datagram", TestLanAuthenticatedDatagram);
Run("LAN pairing identity", TestLanPairingIdentity);
Run("LAN TLS server identity", TestLanTlsServerIdentity);
Run("LAN opt-in disabled by default on startup", TestHostStartupLanDisabledByDefault);
Run("LAN mutual auth, PIN rate-limit/expiry, and no unauthenticated takeover", TestLanMutualAuthAndSessionTakeover);
Run("LAN per-IP pre-auth Slowloris rate limiter", TestLanPreAuthPerIpSlowlorisProtection);
Run("LAN concurrent PIN attempt cap", TestLanConcurrentPinAttemptCap);
Run("LAN TLS mutual auth end-to-end", TestLanTlsMutualAuthEndToEnd);
Run("LAN discovery codec", TestLanDiscoveryCodec);
Run("monitor mapping state thread safety", TestMonitorMappingStateThreadSafety);
Run("mouse input translation", TestMouseInputTranslation);
Run("synthetic pen translation", TestSyntheticPenTranslation);
Run("overlay stroke model", TestOverlayStrokeModel);
Run("overlay input translation", TestOverlayInputTranslation);
Run("desktop coordinate mapping", TestDesktopCoordinateMapping);
Run("aspect ratio and active region mapping", TestAspectRatioAndActiveRegionMapping);
Run("v1.0 control protocol extensions", TestV1ControlProtocolExtensions);
Run("100k synthetic samples", TestSyntheticLoad);

if (failures.Count != 0)
{
    foreach (var failure in failures) Console.Error.WriteLine($"FAIL: {failure}");
    return 1;
}

Console.WriteLine("DeskInk.Core protocol checks passed.");
return 0;

void Run(string name, Action test)
{
    try
    {
        test();
        Console.WriteLine($"PASS: {name}");
    }
    catch (Exception exception)
    {
        failures.Add($"{name}: {exception.Message}");
    }
}

void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

void ExpectProtocolError(Action action, string message)
{
    try
    {
        action();
    }
    catch (ProtocolException)
    {
        return;
    }
    throw new InvalidOperationException(message);
}

void TestFoundationConfiguration()
{
    Check(
        DeskInkConstants.HasIsolatedChannels(DeskInkConstants.ControlPort, DeskInkConstants.InputPort),
        "Control and input ports must be valid and isolated");
    Check(
        DeskInkConstants.HasIsolatedChannels(DeskInkConstants.LanControlPort, DeskInkConstants.LanInputPort),
        "LAN control and input ports must be valid and isolated");
    Check(
        new[]
        {
            DeskInkConstants.ControlPort,
            DeskInkConstants.InputPort,
            DeskInkConstants.LanControlPort,
            DeskInkConstants.LanInputPort,
        }.Distinct().Count() == 4,
        "USB and LAN ports must not overlap");
    Check(!DeskInkConstants.IsValidUserPort(1024), "Privileged ports must be rejected");
    Check(!DeskInkConstants.HasIsolatedChannels(27183, 27183), "Shared channel port must be rejected");
    Check(
        DeskInkConstants.HasValidFrameLimits(
            DeskInkConstants.MaximumInputFrameBytes,
            DeskInkConstants.MaximumControlFrameBytes),
        "Input frame limit must be bounded");
}

void TestGoldenVectorDecode()
{
    var frame = ProtocolV1Codec.DecodeInputBatch(LoadGoldenVector());
    Check(frame.SessionId == 0x0102030405060708, "sessionId mismatch");
    Check(frame.Sequence == 42, "sequence mismatch");
    Check(frame.BaseMonotonicTimeUs == 1_000_000, "base timestamp mismatch");
    Check(frame.ToolKind == ToolKind.Stylus, "tool mismatch");
    Check(frame.PointerId == 7, "pointer mismatch");
    Check(frame.Samples.Count == 1, "sample count mismatch");
    Check(frame.Samples[0].PressureNormalized == 49151, "pressure mismatch");
    Check(frame.Samples[0].OrientationCentidegrees == -9000, "orientation mismatch");
}

void TestGoldenVectorEncode()
{
    var encoded = ProtocolV1Codec.EncodeInputBatch(GoldenFrame());
    Check(encoded.AsSpan().SequenceEqual(LoadGoldenVector()), "C# encoder differs from Android golden bytes");
}

void TestMalformedFrames()
{
    var badMagic = LoadGoldenVector();
    badMagic[0] = 0;
    ExpectProtocolError(() => ProtocolV1Codec.DecodeInputBatch(badMagic), "Bad magic was accepted");

    var truncated = LoadGoldenVector()[..^1];
    ExpectProtocolError(() => ProtocolV1Codec.DecodeInputBatch(truncated), "Truncated frame was accepted");

    var badCount = LoadGoldenVector();
    badCount[32] = 0;
    ExpectProtocolError(() => ProtocolV1Codec.DecodeInputBatch(badCount), "Zero sample count was accepted");

    var impossibleState = GoldenFrame().Samples[0] with { State = PenSampleState.Contact };
    ExpectProtocolError(
        () => ProtocolV1Codec.EncodeInputBatch(GoldenFrame() with { Samples = [impossibleState] }),
        "CONTACT without IN_RANGE was accepted");

    var unsignedBoundaries = GoldenFrame().Samples[0] with
    {
        XNormalized = ushort.MinValue,
        YNormalized = ushort.MaxValue,
        PressureNormalized = ushort.MaxValue,
        State = PenSampleState.InRange | PenSampleState.PressureValid,
    };
    var boundaryFrame = ProtocolV1Codec.DecodeInputBatch(ProtocolV1Codec.EncodeInputBatch(
        GoldenFrame() with { Samples = [unsignedBoundaries] }));
    Check(
        boundaryFrame.Samples[0].XNormalized == ushort.MinValue &&
        boundaryFrame.Samples[0].YNormalized == ushort.MaxValue &&
        boundaryFrame.Samples[0].PressureNormalized == ushort.MaxValue,
        "Normalized coordinate/pressure ushort boundaries did not round-trip");
}

void TestSequenceTracking()
{
    var tracker = new SequenceTracker();
    Check(tracker.Observe(10).Disposition == SequenceDisposition.Accepted, "first sequence rejected");
    Check(tracker.Observe(10).Disposition == SequenceDisposition.Duplicate, "duplicate accepted");
    var gap = tracker.Observe(13);
    Check(gap.Disposition == SequenceDisposition.AcceptedWithGap && gap.Gap == 2, "gap not counted");
    Check(tracker.Observe(12).Disposition == SequenceDisposition.ReorderedOrStale, "stale accepted");

    tracker.Reset();
    Check(tracker.Observe(uint.MaxValue).Disposition == SequenceDisposition.Accepted, "wrap seed rejected");
    Check(tracker.Observe(0).Disposition == SequenceDisposition.Accepted, "sequence wrap rejected");
}

void TestPenStateFailsafe()
{
    var machine = new PenStateMachine();
    Check(machine.Apply(Sample(PenSampleState.InRange)) == PenTransition.Hover, "hover transition failed");
    Check(
        machine.Apply(Sample(PenSampleState.InRange | PenSampleState.Contact)) == PenTransition.Down,
        "down transition failed");
    Check(machine.ReleaseAll() == PenTransition.Up, "release-all did not emit UP");
    Check(
        machine.Apply(Sample(PenSampleState.InRange | PenSampleState.Contact)) == PenTransition.Suppressed,
        "stale contact resurrected after release");
    Check(machine.Apply(Sample(PenSampleState.InRange)) == PenTransition.None, "physical release did not rearm");
    Check(
        machine.Apply(Sample(PenSampleState.InRange | PenSampleState.Contact)) == PenTransition.Down,
        "new physical down was not accepted");
    Check(
        machine.Apply(Sample(PenSampleState.Canceled)) == PenTransition.Up,
        "cancel did not release contact");
}

void TestControlHandshakeCodec()
{
    const ulong nonce = 0x8877665544332211;
    var hello = ControlProtocolV1.EncodeHello(new HelloMessage(nonce));
    Check(ControlProtocolV1.DecodeHello(hello).ClientNonce == nonce, "HELLO nonce mismatch");
    ExpectProtocolError(
        () => ControlProtocolV1.EncodeHello(new HelloMessage(0)),
        "Zero HELLO nonce was accepted");

    const ulong sessionId = 0x1020304050607080;
    var token = Enumerable.Range(0, ControlProtocolV1.BindTokenBytes).Select(value => (byte)value).ToArray();
    var ack = ControlProtocolV1.EncodeHelloAck(new HelloAckMessage(sessionId, token, 2, 0));
    var decodedAck = ControlProtocolV1.DecodeHelloAck(ack);
    Check(decodedAck.SessionId == sessionId, "ACK session mismatch");
    Check(decodedAck.InputBindToken.AsSpan().SequenceEqual(token), "ACK token mismatch");
    Check(decodedAck.MonitorCount == 2 && decodedAck.SelectedMonitorIndex == 0,
        "ACK monitor metadata mismatch");

    var bind = ControlProtocolV1.EncodeInputBind(new InputBindMessage(sessionId, token));
    var decodedBind = ControlProtocolV1.DecodeInputBind(bind);
    Check(decodedBind.SessionId == sessionId, "INPUT_BIND session mismatch");
    Check(decodedBind.InputBindToken.AsSpan().SequenceEqual(token), "INPUT_BIND token mismatch");
    ExpectProtocolError(
        () => ControlProtocolV1.EncodeHelloAck(new HelloAckMessage(sessionId, token[..^1], 2, 0)),
        "Short bind token was accepted");
    ExpectProtocolError(
        () => ControlProtocolV1.EncodeInputBind(new InputBindMessage(sessionId, token[..^1])),
        "Short INPUT_BIND token was accepted");

    Span<byte> pingPayload = stackalloc byte[sizeof(long)];
    BinaryPrimitives.WriteInt64LittleEndian(pingPayload, 1234);
    var ping = ControlProtocolV1.DecodePing(
        ControlProtocolV1.EncodeForTests(ControlMessageType.Ping, sessionId, pingPayload));
    Check(ping.SessionId == sessionId && ping.ClientTimeUs == 1234, "PING mismatch");
    var pong = ControlProtocolV1.EncodePong(new PongMessage(sessionId, 1234, 1250, 1251));
    Check(ControlProtocolV1.PeekType(pong) == ControlMessageType.Pong, "PONG type mismatch");
    Span<byte> clockPayload = stackalloc byte[12];
    BinaryPrimitives.WriteInt64LittleEndian(clockPayload[0..8], 99);
    BinaryPrimitives.WriteUInt32LittleEndian(clockPayload[8..12], 12);
    var clock = ControlProtocolV1.DecodeSetClockSync(
        ControlProtocolV1.EncodeForTests(ControlMessageType.SetClockSync, sessionId, clockPayload));
    Check(clock.HostMinusClientUs == 99 && clock.UncertaintyUs == 12, "clock sync mismatch");

    var modeFrame = ControlProtocolV1.EncodeForTests(
        ControlMessageType.SetMouseMode,
        sessionId,
        [(byte)MouseMode.PenScroll]);
    var mode = ControlProtocolV1.DecodeSetMouseMode(modeFrame);
    Check(mode.SessionId == sessionId && mode.Mode == MouseMode.PenScroll,
        "SET_MOUSE_MODE mismatch");
    var invalidMode = ControlProtocolV1.EncodeForTests(
        ControlMessageType.SetMouseMode,
        sessionId,
        [0xff]);
    ExpectProtocolError(
        () => ControlProtocolV1.DecodeSetMouseMode(invalidMode),
        "Unknown mouse mode was accepted");

    var monitorFrame = ControlProtocolV1.EncodeForTests(
        ControlMessageType.SetMonitor,
        sessionId,
        [1]);
    var monitor = ControlProtocolV1.DecodeSetMonitor(monitorFrame);
    Check(monitor.SessionId == sessionId && monitor.MonitorIndex == 1,
        "SET_MONITOR mismatch");

    var shortcutFrame = ControlProtocolV1.EncodeForTests(
        ControlMessageType.ExecuteShortcut,
        sessionId,
        [(byte)ShortcutCommand.Find]);
    var shortcut = ControlProtocolV1.DecodeExecuteShortcut(shortcutFrame);
    Check(shortcut.SessionId == sessionId && shortcut.Command == ShortcutCommand.Find,
        "EXECUTE_SHORTCUT mismatch");
    ExpectProtocolError(
        () => ControlProtocolV1.DecodeExecuteShortcut(ControlProtocolV1.EncodeForTests(
            ControlMessageType.ExecuteShortcut,
            sessionId,
            [0xff])),
        "Unknown shortcut command was accepted");
}

void TestStreamFraming()
{
    using var stream = new MemoryStream();
    var first = new byte[] { 1, 2, 3 };
    var second = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
    FramedStream.WriteAsync(stream, first, CancellationToken.None).AsTask().GetAwaiter().GetResult();
    FramedStream.WriteAsync(stream, second, CancellationToken.None).AsTask().GetAwaiter().GetResult();
    stream.Position = 0;
    var decodedFirst = FramedStream.ReadAsync(stream, 128, CancellationToken.None)
        .AsTask().GetAwaiter().GetResult();
    var decodedSecond = FramedStream.ReadAsync(stream, 128, CancellationToken.None)
        .AsTask().GetAwaiter().GetResult();
    var eof = FramedStream.ReadAsync(stream, 128, CancellationToken.None)
        .AsTask().GetAwaiter().GetResult();
    Check(decodedFirst is not null && decodedFirst.AsSpan().SequenceEqual(first), "First framed message mismatch");
    Check(decodedSecond is not null && decodedSecond.AsSpan().SequenceEqual(second), "Second framed message mismatch");
    Check(eof is null, "Clean stream EOF was not detected");
}

void TestLanAuthenticatedDatagram()
{
    var secret = Enumerable.Range(0, LanAuthenticatedDatagram.SessionSecretBytes)
        .Select(value => (byte)value)
        .ToArray();
    var frame = ProtocolV1Codec.EncodeInputBatch(GoldenFrame());
    var datagram = LanAuthenticatedDatagram.Encode(frame, secret);
    Check(datagram.Length == frame.Length + LanAuthenticatedDatagram.AuthenticationTagBytes,
        "LAN authentication tag length mismatch");
    Check(LanAuthenticatedDatagram.Decode(datagram, secret).AsSpan().SequenceEqual(frame),
        "LAN authenticated frame roundtrip mismatch");

    var tampered = datagram.ToArray();
    tampered[ProtocolV1Codec.HeaderBytes] ^= 1;
    ExpectProtocolError(() => LanAuthenticatedDatagram.Decode(tampered, secret),
        "Tampered LAN datagram was accepted");
    var wrongSecret = secret.ToArray();
    wrongSecret[0] ^= 1;
    ExpectProtocolError(() => LanAuthenticatedDatagram.Decode(datagram, wrongSecret),
        "LAN datagram with wrong secret was accepted");
    ExpectProtocolError(() => LanAuthenticatedDatagram.Decode(datagram, secret[..^1]),
        "Short LAN session secret was accepted");
}

void TestLanPairingIdentity()
{
    using var identity = LanPairingIdentity.Create(TimeSpan.FromHours(1));
    Check(identity.Certificate.HasPrivateKey, "LAN pairing certificate has no private key");
    Check(identity.CertificateFingerprint.Length == 64, "LAN certificate fingerprint is not SHA-256");
    Check(identity.ComparisonCode.Length == 9 && identity.ComparisonCode[4] == '-',
        "LAN comparison code format mismatch");
    var first = identity.CreateSessionSecret();
    var second = identity.CreateSessionSecret();
    Check(first.Length == LanAuthenticatedDatagram.SessionSecretBytes,
        "LAN session secret length mismatch");
    Check(!first.AsSpan().SequenceEqual(second), "LAN session secrets were reused");

    var fingerprint = Convert.FromHexString(identity.CertificateFingerprint);
    var serverNonce = LanPairingAuthProtocol.CreateServerNonce();
    var challenge = ControlProtocolV1.EncodeLanPairChallenge(
        fingerprint,
        serverNonce,
        LanPairChallengeFlags.PairingWindowOpen);
    Check(ControlProtocolV1.PeekType(challenge) == ControlMessageType.LanPairChallenge,
        "LAN pair challenge type mismatch");
    var decodedChallenge = ControlProtocolV1.DecodeLanPairChallenge(challenge);
    Check(decodedChallenge.CertificateFingerprint.AsSpan().SequenceEqual(fingerprint),
        "LAN pair challenge fingerprint mismatch");
    Check(decodedChallenge.ServerNonce.AsSpan().SequenceEqual(serverNonce),
        "LAN pair challenge nonce mismatch");
    Check(decodedChallenge.Flags == LanPairChallengeFlags.PairingWindowOpen,
        "LAN pair challenge flags mismatch");

    // Legacy 32-byte fingerprint-only echo MUST be rejected!
    var legacyEchoConfirm = ControlProtocolV1.EncodeForTests(ControlMessageType.LanPairConfirm, 0, fingerprint);
    ExpectProtocolError(
        () => ControlProtocolV1.DecodeLanPairConfirm(legacyEchoConfirm),
        "Legacy fingerprint-only LAN_PAIR_CONFIRM echo was accepted");

    // Structured mutual-auth confirm round-trip
    using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var spki = clientKey.ExportSubjectPublicKeyInfo();
    var pinProof = LanPairingAuthProtocol.ComputePinProof("K7M9-P2XQ", fingerprint, serverNonce, spki);
    var transcript = LanPairingAuthProtocol.BuildAuthTranscript(
        fingerprint,
        serverNonce,
        LanAuthMode.PairWithPin,
        pinProof,
        spki,
        Encoding.UTF8.GetBytes("SM-X400"));
    var sig = clientKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    var confirm = ControlProtocolV1.EncodeLanPairConfirm(new LanPairConfirmMessage(
        fingerprint,
        LanAuthMode.PairWithPin,
        pinProof,
        spki,
        sig,
        "SM-X400"));
    var decodedConfirm = ControlProtocolV1.DecodeLanPairConfirm(confirm);
    Check(decodedConfirm.AuthMode == LanAuthMode.PairWithPin, "LAN pair confirm authMode mismatch");
    Check(decodedConfirm.ClientName == "SM-X400", "LAN pair confirm clientName mismatch");
    Check(decodedConfirm.ClientPublicKeySpki.AsSpan().SequenceEqual(spki), "LAN pair confirm SPKI mismatch");
    Check(decodedConfirm.SignatureDer.AsSpan().SequenceEqual(sig), "LAN pair confirm signature mismatch");

    var reject = ControlProtocolV1.EncodeLanPairReject(LanPairRejectReason.InvalidOrExpiredPin);
    Check(ControlProtocolV1.DecodeLanPairReject(reject).Reason == LanPairRejectReason.InvalidOrExpiredPin,
        "LAN pair reject roundtrip mismatch");

    var ack = ControlProtocolV1.EncodeLanPairAck(new LanPairAckMessage(7, first, 2, 1, 27186));
    Check(ControlProtocolV1.PeekType(ack) == ControlMessageType.LanPairAck,
        "LAN pair ack type mismatch");
    var decodedAck = ControlProtocolV1.DecodeLanPairAck(ack);
    Check(decodedAck.SessionId == 7 && decodedAck.MonitorCount == 2 &&
        decodedAck.SelectedMonitorIndex == 1 && decodedAck.UdpInputPort == 27186,
        "LAN pair ack metadata mismatch");
}

void TestHostStartupLanDisabledByDefault()
{
    var defaultStartup = HostStartupOptions.Parse([]);
    Check(defaultStartup.ShowUi, "Default no-arg startup should enable UI");
    Check(defaultStartup.EnableAll, "Default UI startup should enable outputs");
    Check(!defaultStartup.EnableLan, "LAN MUST be disabled by default when launched with no arguments");
    Check(!defaultStartup.StartLanPairing, "LAN pairing MUST be disabled by default");

    var uiStartup = HostStartupOptions.Parse(["--ui"]);
    Check(!uiStartup.EnableLan, "LAN MUST be disabled by default with --ui");

    var headlessStartup = HostStartupOptions.Parse(["--headless"]);
    Check(!headlessStartup.EnableLan, "LAN MUST be disabled by default with --headless");

    var enableAllStartup = HostStartupOptions.Parse(["--enable-all"]);
    Check(!enableAllStartup.EnableLan, "LAN MUST be disabled by default with --enable-all");

    var optInLan = HostStartupOptions.Parse(["--enable-lan"]);
    Check(optInLan.EnableLan && !optInLan.StartLanPairing, "Explicit --enable-lan should enable LAN without auto-opening pairing");

    var optInLanWithPair = HostStartupOptions.Parse(["--enable-lan", "--pair-lan"]);
    Check(optInLanWithPair.EnableLan && optInLanWithPair.StartLanPairing,
        "Explicit --enable-lan --pair-lan should enable LAN and pairing");

    var threwOnPairWithoutLan = false;
    try
    {
        _ = HostStartupOptions.Parse(["--pair-lan"]);
    }
    catch (ArgumentException)
    {
        threwOnPairWithoutLan = true;
    }
    Check(threwOnPairWithoutLan, "--pair-lan without --enable-lan must be rejected");
}

void TestLanMutualAuthAndSessionTakeover()
{
    var hostFingerprint = SHA256.HashData(Encoding.UTF8.GetBytes("deskink-test-host-cert"));
    var now = new DateTimeOffset(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
    var tempStorePath = Path.Combine(Path.GetTempPath(), $"deskink-trusted-{Guid.NewGuid():N}.json");
    try
    {
        var store = new LanTrustedClientStore(tempStorePath);
        using var auth = new LanPairingAuthenticator(store, () => now, maxFailedAttempts: 5, defaultWindow: TimeSpan.FromMinutes(2));

        using var clientA = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var clientB = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spkiA = clientA.ExportSubjectPublicKeyInfo();
        var spkiB = clientB.ExportSubjectPublicKeyInfo();

        LanPairConfirmMessage BuildConfirm(
            ECDsa key,
            byte[] spki,
            byte[] certFp,
            byte[] nonce,
            LanAuthMode mode,
            string? pin,
            string name)
        {
            var pinProof = mode == LanAuthMode.PairWithPin
                ? LanPairingAuthProtocol.ComputePinProof(pin!, certFp, nonce, spki)
                : new byte[LanPairingAuthProtocol.PinProofBytes];
            var transcript = LanPairingAuthProtocol.BuildAuthTranscript(
                certFp,
                nonce,
                mode,
                pinProof,
                spki,
                Encoding.UTF8.GetBytes(name));
            var sig = key.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return new LanPairConfirmMessage(certFp, mode, pinProof, spki, sig, name);
        }

        // 1. Untrusted client reconnect without prior pairing MUST fail (no blind auto-pairing).
        var nonce1 = LanPairingAuthProtocol.CreateServerNonce();
        var untrustedReconnect = auth.Authenticate(
            hostFingerprint,
            nonce1,
            BuildConfirm(clientA, spkiA, hostFingerprint, nonce1, LanAuthMode.Reconnect, null, "Tablet-A"));
        Check(!untrustedReconnect.Authenticated && untrustedReconnect.RejectReason == LanPairRejectReason.PairingRequired,
            "Untrusted client reconnect should be rejected with PairingRequired");

        // 2. PairWithPin while no pairing window is open MUST fail.
        var nonceClosed = LanPairingAuthProtocol.CreateServerNonce();
        var closedWindow = auth.Authenticate(
            hostFingerprint,
            nonceClosed,
            BuildConfirm(clientA, spkiA, hostFingerprint, nonceClosed, LanAuthMode.PairWithPin, "K7M9-P2XQ", "Tablet-A"));
        Check(!closedWindow.Authenticated && closedWindow.RejectReason == LanPairRejectReason.InvalidOrExpiredPin,
            "Pairing while window is closed must fail");

        // 3. Invalid PIN attempts are rate-limited and invalidate the pairing PIN after 5 failures.
        var window1 = auth.StartPairingWindow();
        Check(window1.IsOpen && !string.IsNullOrWhiteSpace(window1.FormattedPin), "Pairing window failed to open");
        var wrongPin = window1.FormattedPin == "2222-2222" ? "3333-3333" : "2222-2222";
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            var nonce = LanPairingAuthProtocol.CreateServerNonce();
            var wrongResult = auth.Authenticate(
                hostFingerprint,
                nonce,
                BuildConfirm(clientA, spkiA, hostFingerprint, nonce, LanAuthMode.PairWithPin, wrongPin, "Tablet-A"));
            Check(!wrongResult.Authenticated && wrongResult.RejectReason == LanPairRejectReason.InvalidOrExpiredPin,
                $"Expected InvalidOrExpiredPin on bad attempt {attempt}");
        }
        var nonce5 = LanPairingAuthProtocol.CreateServerNonce();
        var fifthBad = auth.Authenticate(
            hostFingerprint,
            nonce5,
            BuildConfirm(clientA, spkiA, hostFingerprint, nonce5, LanAuthMode.PairWithPin, wrongPin, "Tablet-A"));
        Check(!fifthBad.Authenticated && fifthBad.RejectReason == LanPairRejectReason.RateLimited,
            "5th bad PIN attempt must trigger RateLimited and invalidate PIN");
        Check(!auth.GetPairingWindowSnapshot().IsOpen, "Pairing window must close after rate limit");

        // Even the formerly valid PIN must fail after invalidation.
        var nonceAfterLockout = LanPairingAuthProtocol.CreateServerNonce();
        var afterLockout = auth.Authenticate(
            hostFingerprint,
            nonceAfterLockout,
            BuildConfirm(clientA, spkiA, hostFingerprint, nonceAfterLockout, LanAuthMode.PairWithPin, window1.FormattedPin, "Tablet-A"));
        Check(!afterLockout.Authenticated, "Invalidated PIN was accepted after rate limit");

        // 4. Expired PIN MUST be rejected.
        var window2 = auth.StartPairingWindow(TimeSpan.FromSeconds(120));
        now = now.AddSeconds(121);
        var nonceExpired = LanPairingAuthProtocol.CreateServerNonce();
        var expiredResult = auth.Authenticate(
            hostFingerprint,
            nonceExpired,
            BuildConfirm(clientA, spkiA, hostFingerprint, nonceExpired, LanAuthMode.PairWithPin, window2.FormattedPin, "Tablet-A"));
        Check(!expiredResult.Authenticated && expiredResult.RejectReason == LanPairRejectReason.InvalidOrExpiredPin,
            "Expired pairing PIN was accepted");

        // 5. MITM / wrong server cert fingerprint or wrong nonce signature MUST fail.
        var window3 = auth.StartPairingWindow();
        var nonceReal = LanPairingAuthProtocol.CreateServerNonce();
        var mitmCertFp = SHA256.HashData(Encoding.UTF8.GetBytes("mitm-fake-cert"));
        var mitmAttempt = BuildConfirm(clientA, spkiA, mitmCertFp, nonceReal, LanAuthMode.PairWithPin, window3.FormattedPin, "Tablet-A");
        var mitmResult = auth.Authenticate(hostFingerprint, nonceReal, mitmAttempt);
        Check(!mitmResult.Authenticated && mitmResult.RejectReason == LanPairRejectReason.InvalidSignature,
            "MITM mismatched certificate fingerprint was accepted");

        // Tampered signature MUST fail.
        var validConfirm = BuildConfirm(clientA, spkiA, hostFingerprint, nonceReal, LanAuthMode.PairWithPin, window3.FormattedPin, "Tablet-A");
        var badSig = validConfirm.SignatureDer.ToArray();
        badSig[^1] ^= 0xFF;
        var tamperedSigResult = auth.Authenticate(
            hostFingerprint,
            nonceReal,
            validConfirm with { SignatureDer = badSig });
        Check(!tamperedSigResult.Authenticated && tamperedSigResult.RejectReason == LanPairRejectReason.InvalidSignature,
            "Tampered ECDSA signature was accepted");

        // 6. Valid single-use PIN + valid ECDSA P-256 signature succeeds and persists key.
        var pairedA = auth.Authenticate(hostFingerprint, nonceReal, validConfirm);
        Check(pairedA.Authenticated && pairedA.NewlyPaired && pairedA.ClientName == "Tablet-A",
            "Valid pairing attempt was rejected");
        Check(!auth.GetPairingWindowSnapshot().IsOpen, "Single-use PIN must be wiped immediately after success");
        Check(store.Count == 1, "Trusted client was not persisted");

        // Single-use check: second client cannot reuse consumed PIN.
        var nonceReuse = LanPairingAuthProtocol.CreateServerNonce();
        var pinReuse = auth.Authenticate(
            hostFingerprint,
            nonceReuse,
            BuildConfirm(clientB, spkiB, hostFingerprint, nonceReuse, LanAuthMode.PairWithPin, window3.FormattedPin, "Tablet-B"));
        Check(!pinReuse.Authenticated, "Consumed single-use PIN was accepted for a second device");

        // Reload from disk and verify Client A reconnects with fresh nonce + signature (no PIN).
        var reloadedStore = new LanTrustedClientStore(tempStorePath);
        using var reloadedAuth = new LanPairingAuthenticator(reloadedStore, () => now);
        var nonceReconnect = LanPairingAuthProtocol.CreateServerNonce();
        var reconnectA = reloadedAuth.Authenticate(
            hostFingerprint,
            nonceReconnect,
            BuildConfirm(clientA, spkiA, hostFingerprint, nonceReconnect, LanAuthMode.Reconnect, null, "Tablet-A"));
        Check(reconnectA.Authenticated && !reconnectA.NewlyPaired,
            "Paired trusted client failed to reconnect with valid signature");

        // Replaying old signature against a fresh server nonce MUST fail.
        var nonceFresh = LanPairingAuthProtocol.CreateServerNonce();
        var replayAttempt = BuildConfirm(clientA, spkiA, hostFingerprint, nonceReconnect, LanAuthMode.Reconnect, null, "Tablet-A");
        var replayResult = reloadedAuth.Authenticate(hostFingerprint, nonceFresh, replayAttempt);
        Check(!replayResult.Authenticated && replayResult.RejectReason == LanPairRejectReason.InvalidSignature,
            "Replayed signature against new server nonce was accepted");

        // 7. Session takeover arbiter: NEVER allow unauthenticated takeover even after >8s (e.g. 60s) idle!
        var arbiter = new LanSessionArbiter(TimeSpan.FromSeconds(8), () => now);
        using var activeCts = new CancellationTokenSource();
        arbiter.Activate(reconnectA.ClientKeyFingerprintHex!, activeCts);

        // Advance time well beyond 8s stale window.
        now = now.AddSeconds(60);
        var unauthenticatedTakeover = arbiter.TryRequestTakeover(
            LanAuthResult.Rejected(LanPairRejectReason.PairingRequired));
        Check(!unauthenticatedTakeover, "Unauthenticated peer was allowed to supersede stale session");
        Check(!activeCts.IsCancellationRequested, "Unauthenticated peer cancelled active session");

        // Pair Client B legitimately so we can verify authenticated takeover rules.
        var windowB = reloadedAuth.StartPairingWindow();
        var nonceB = LanPairingAuthProtocol.CreateServerNonce();
        var pairedB = reloadedAuth.Authenticate(
            hostFingerprint,
            nonceB,
            BuildConfirm(clientB, spkiB, hostFingerprint, nonceB, LanAuthMode.PairWithPin, windowB.FormattedPin, "Tablet-B"));
        Check(pairedB.Authenticated && pairedB.NewlyPaired, "Client B pairing failed");

        // Reset activity so session is fresh (not stale): different trusted client reconnect must NOT hijack active session.
        arbiter.RecordActivity();
        now = now.AddSeconds(2);
        var reconnectB = LanAuthResult.Approved(pairedB.ClientKeyFingerprintHex!, "Tablet-B", newlyPaired: false);
        Check(!arbiter.TryRequestTakeover(reconnectB),
            "Different client superseded active non-stale session");
        Check(!activeCts.IsCancellationRequested, "Active non-stale session was cancelled by another client");

        // Same authenticated client reconnecting IS allowed to supersede its own session.
        Check(arbiter.TryRequestTakeover(reconnectA),
            "Same authenticated client could not supersede its own connection");
        Check(activeCts.IsCancellationRequested, "Previous connection CTS was not cancelled for same-client reconnect");

        // Fresh active session for Client A, now idle > 8s: authenticated trusted Client B CAN supersede stale session.
        using var staleCts = new CancellationTokenSource();
        arbiter.Activate(reconnectA.ClientKeyFingerprintHex!, staleCts);
        now = now.AddSeconds(10);
        Check(arbiter.TryRequestTakeover(reconnectB),
            "Authenticated trusted client should be allowed to replace stale (>8s) session");
        Check(staleCts.IsCancellationRequested, "Stale session was not cancelled for authenticated trusted client");

        // 8. Deterministic cross-platform PBKDF2 + transcript check (mirrored in Android LanMutualAuthTest).
        var fixedCertFp = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var fixedNonce = Enumerable.Range(1, 32).Select(i => (byte)(i * 3)).ToArray();
        var fixedPub = Enumerable.Range(0, 91).Select(i => (byte)(0x30 + (i % 127))).ToArray();
        var fixedProof = LanPairingAuthProtocol.ComputePinProof("K7M9-P2XQ", fixedCertFp, fixedNonce, fixedPub);
        var fixedTranscript = LanPairingAuthProtocol.BuildAuthTranscript(
            fixedCertFp,
            fixedNonce,
            LanAuthMode.PairWithPin,
            fixedProof,
            fixedPub,
            Encoding.UTF8.GetBytes("DeskInkTest"));
        Check(fixedProof.Length == 32 && fixedTranscript.Length == 19 + 32 + 32 + 1 + 32 + 2 + 91 + 2 + 11,
            "Deterministic cross-platform transcript/proof length mismatch");
        var proofHex = Convert.ToHexString(SHA256.HashData(fixedProof));
        var transcriptHex = Convert.ToHexString(SHA256.HashData(fixedTranscript));
        Check(proofHex == "5A5C8B4B24D81E23B2B6B5297EBAE299664EDB1E5BD2F1646CD1C6081BFB7E23",
            $"Cross-platform pinProof digest mismatch: {proofHex}");
        Check(transcriptHex == "0294F289BB1994B47285CA520C54A6E7D193CA93E63EFC0BDF2EFCE709EAC0FD",
            $"Cross-platform transcript digest mismatch: {transcriptHex}");
    }
    finally
    {
        if (File.Exists(tempStorePath)) File.Delete(tempStorePath);
    }
}

void TestLanPreAuthPerIpSlowlorisProtection()
{
    var limiter = new LanPreAuthRateLimiter(maxGlobalConcurrent: 16, maxPerIpConcurrent: 2);
    var rogueIp = IPAddress.Parse("192.168.1.50");
    var rogueIpMappedV6 = rogueIp.MapToIPv6();

    // Rogue IP acquires its 2 per-IP slots.
    Check(limiter.TryAcquire(rogueIp, out var rogueLease1) && rogueLease1 is not null, "Rogue slot 1 should succeed");
    Check(limiter.TryAcquire(rogueIp, out var rogueLease2) && rogueLease2 is not null, "Rogue slot 2 should succeed");

    // 3rd attempt from same IP (including IPv4-mapped IPv6 form) MUST be rejected immediately.
    Check(!limiter.TryAcquire(rogueIp, out var rogueBlocked) && rogueBlocked is null,
        "3rd concurrent pre-auth from same IP must be rejected");
    Check(!limiter.TryAcquire(rogueIpMappedV6, out var rogueMappedBlocked) && rogueMappedBlocked is null,
        "IPv4-mapped IPv6 form of same rogue IP must share per-IP quota");

    // Legitimate devices from other IPs MUST NOT be starved by the rogue IP.
    var legitimateLeases = new List<LanPreAuthRateLimiter.LanPreAuthLease>();
    for (var i = 0; i < 7; i++)
    {
        var legitIp = IPAddress.Parse($"192.168.1.{100 + i}");
        Check(limiter.TryAcquire(legitIp, out var l1) && l1 is not null, $"Legit IP {legitIp} slot 1 blocked");
        Check(limiter.TryAcquire(legitIp, out var l2) && l2 is not null, $"Legit IP {legitIp} slot 2 blocked");
        legitimateLeases.Add(l1!);
        legitimateLeases.Add(l2!);
    }
    Check(limiter.ActiveGlobalCount == 16, $"Expected 16 active global slots, got {limiter.ActiveGlobalCount}");

    // Global cap (16) reached: new IP rejected until a slot frees.
    var overflowIp = IPAddress.Parse("192.168.1.250");
    Check(!limiter.TryAcquire(overflowIp, out var overflowLease) && overflowLease is null,
        "17th global pre-auth slot should be rejected");

    // Idempotent double-dispose must not over-decrement.
    rogueLease1!.Dispose();
    rogueLease1.Dispose();
    Check(limiter.ActiveGlobalCount == 15, $"Double dispose corrupted global count: {limiter.ActiveGlobalCount}");
    Check(limiter.TryAcquire(overflowIp, out var recoveredLease) && recoveredLease is not null,
        "Slot did not become available after lease release");

    // Release all leases and verify dictionary tracking returns cleanly to 0 (no memory leak).
    recoveredLease!.Dispose();
    rogueLease2!.Dispose();
    foreach (var lease in legitimateLeases) lease.Dispose();
    Check(limiter.ActiveGlobalCount == 0, $"ActiveGlobalCount leaked: {limiter.ActiveGlobalCount}");
    Check(limiter.TrackedIpCount == 0, $"TrackedIpCount leaked: {limiter.TrackedIpCount}");
}

void TestLanConcurrentPinAttemptCap()
{
    var hostFingerprint = SHA256.HashData(Encoding.UTF8.GetBytes("deskink-concurrent-pin-host"));
    var store = new LanTrustedClientStore();
    using var auth = new LanPairingAuthenticator(store, maxFailedAttempts: 5);
    var window = auth.StartPairingWindow(TimeSpan.FromMinutes(2));
    var wrongPin = window.FormattedPin == "2222-2222" ? "3333-3333" : "2222-2222";

    using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var spki = clientKey.ExportSubjectPublicKeyInfo();

    const int concurrency = 20;
    var prepared = Enumerable.Range(0, concurrency).Select(_ =>
    {
        var nonce = LanPairingAuthProtocol.CreateServerNonce();
        var pinProof = LanPairingAuthProtocol.ComputePinProof(wrongPin, hostFingerprint, nonce, spki);
        var transcript = LanPairingAuthProtocol.BuildAuthTranscript(
            hostFingerprint,
            nonce,
            LanAuthMode.PairWithPin,
            pinProof,
            spki,
            Encoding.UTF8.GetBytes("BruteForcer"));
        var sig = clientKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var confirm = new LanPairConfirmMessage(
            hostFingerprint,
            LanAuthMode.PairWithPin,
            pinProof,
            spki,
            sig,
            "BruteForcer");
        return (nonce, confirm);
    }).ToArray();

    using var go = new ManualResetEventSlim(false);
    var tasks = prepared.Select(item => Task.Run(() =>
    {
        go.Wait();
        return auth.Authenticate(hostFingerprint, item.nonce, item.confirm);
    })).ToArray();

    go.Set();
    var results = Task.WhenAll(tasks).GetAwaiter().GetResult();

    Check(results.All(r => !r.Authenticated), "Wrong PIN attempt succeeded under concurrency");
    Check(auth.TotalPinProofEvaluations == 5,
        $"Concurrent wrong PINs must execute strictly <= 5 PBKDF2 evaluations (observed {auth.TotalPinProofEvaluations})");
    Check(results.Any(r => r.RejectReason == LanPairRejectReason.RateLimited),
        "Expected RateLimited rejection during concurrent brute-force burst");
    Check(!auth.GetPairingWindowSnapshot().IsOpen,
        "Pairing window must be closed and invalidated after concurrent failed attempts");

    // Verify valid PIN can no longer be used after concurrent lockout.
    var validNonce = LanPairingAuthProtocol.CreateServerNonce();
    var validProof = LanPairingAuthProtocol.ComputePinProof(window.FormattedPin!, hostFingerprint, validNonce, spki);
    var validTranscript = LanPairingAuthProtocol.BuildAuthTranscript(
        hostFingerprint,
        validNonce,
        LanAuthMode.PairWithPin,
        validProof,
        spki,
        Encoding.UTF8.GetBytes("Legit"));
    var validSig = clientKey.SignData(validTranscript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    var postLockout = auth.Authenticate(
        hostFingerprint,
        validNonce,
        new LanPairConfirmMessage(hostFingerprint, LanAuthMode.PairWithPin, validProof, spki, validSig, "Legit"));
    Check(!postLockout.Authenticated, "Valid PIN was accepted after concurrent lockout");
}

void TestLanTlsMutualAuthEndToEnd()
{
    using var hostIdentity = LanPairingIdentity.Create(TimeSpan.FromMinutes(10));
    var hostFingerprint = Convert.FromHexString(hostIdentity.CertificateFingerprint);
    var store = new LanTrustedClientStore();
    using var authenticator = new LanPairingAuthenticator(store);
    using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var clientSpki = clientKey.ExportSubjectPublicKeyInfo();

    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

    async Task ServeOneAsync(CancellationToken token)
    {
        using var accepted = await listener.AcceptTcpClientAsync(token);
        using var tls = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = hostIdentity.Certificate,
            ClientCertificateRequired = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        }, token);
        var serverNonce = LanPairingAuthProtocol.CreateServerNonce();
        var flags = authenticator.GetPairingWindowSnapshot().IsOpen
            ? LanPairChallengeFlags.PairingWindowOpen
            : LanPairChallengeFlags.None;
        await FramedStream.WriteAsync(
            tls,
            ControlProtocolV1.EncodeLanPairChallenge(hostFingerprint, serverNonce, flags),
            token);
        var confirmFrame = await FramedStream.ReadAsync(tls, DeskInkConstants.MaximumControlFrameBytes, token)
            ?? throw new EndOfStreamException();
        LanPairConfirmMessage confirm;
        try
        {
            confirm = ControlProtocolV1.DecodeLanPairConfirm(confirmFrame);
        }
        catch (ProtocolException)
        {
            await FramedStream.WriteAsync(
                tls,
                ControlProtocolV1.EncodeLanPairReject(LanPairRejectReason.InvalidSignature),
                token);
            return;
        }
        var result = authenticator.Authenticate(hostFingerprint, serverNonce, confirm);
        if (!result.Authenticated)
        {
            await FramedStream.WriteAsync(
                tls,
                ControlProtocolV1.EncodeLanPairReject(result.RejectReason ?? LanPairRejectReason.InvalidSignature),
                token);
            return;
        }
        var secret = hostIdentity.CreateSessionSecret();
        await FramedStream.WriteAsync(
            tls,
            ControlProtocolV1.EncodeLanPairAck(new LanPairAckMessage(0x123456789ABCDEF0, secret, 1, 0, 27186)),
            token);
    }

    async Task<byte[]> RunClientAsync(Func<LanPairChallengeMessage, byte[]> buildConfirmFrame, CancellationToken token)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, token);
        using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "DeskInk LAN Pairing",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        }, token);
        var challengeFrame = await FramedStream.ReadAsync(tls, DeskInkConstants.MaximumControlFrameBytes, token)
            ?? throw new EndOfStreamException();
        var challenge = ControlProtocolV1.DecodeLanPairChallenge(challengeFrame);
        await FramedStream.WriteAsync(tls, buildConfirmFrame(challenge), token);
        return await FramedStream.ReadAsync(tls, DeskInkConstants.MaximumControlFrameBytes, token)
            ?? throw new EndOfStreamException();
    }

    try
    {
        // 1. Legacy fingerprint-echo client over real TLS MUST be rejected.
        var s1 = ServeOneAsync(timeout.Token);
        var r1 = RunClientAsync(
            ch => ControlProtocolV1.EncodeForTests(ControlMessageType.LanPairConfirm, 0, ch.CertificateFingerprint),
            timeout.Token).GetAwaiter().GetResult();
        s1.GetAwaiter().GetResult();
        Check(ControlProtocolV1.PeekType(r1) == ControlMessageType.LanPairReject,
            "Legacy fingerprint echo over TLS did not receive LAN_PAIR_REJECT");

        // 2. Pair with valid single-use PIN + ECDSA P-256 signature over real TLS.
        var pinWindow = authenticator.StartPairingWindow();
        var s2 = ServeOneAsync(timeout.Token);
        var r2 = RunClientAsync(ch =>
        {
            var proof = LanPairingAuthProtocol.ComputePinProof(
                pinWindow.FormattedPin!,
                ch.CertificateFingerprint,
                ch.ServerNonce,
                clientSpki);
            var transcript = LanPairingAuthProtocol.BuildAuthTranscript(
                ch.CertificateFingerprint,
                ch.ServerNonce,
                LanAuthMode.PairWithPin,
                proof,
                clientSpki,
                Encoding.UTF8.GetBytes("Pixel-Tablet"));
            var sig = clientKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return ControlProtocolV1.EncodeLanPairConfirm(new LanPairConfirmMessage(
                ch.CertificateFingerprint,
                LanAuthMode.PairWithPin,
                proof,
                clientSpki,
                sig,
                "Pixel-Tablet"));
        }, timeout.Token).GetAwaiter().GetResult();
        s2.GetAwaiter().GetResult();
        Check(ControlProtocolV1.PeekType(r2) == ControlMessageType.LanPairAck,
            "Valid mutual-auth pairing over TLS did not receive LAN_PAIR_ACK");
        var ack2 = ControlProtocolV1.DecodeLanPairAck(r2);
        Check(ack2.SessionSecret.Length == 32, "Session secret missing from LAN_PAIR_ACK");

        // 3. Reconnect with trusted client key signature (no PIN) over real TLS.
        var s3 = ServeOneAsync(timeout.Token);
        var r3 = RunClientAsync(ch =>
        {
            var zeroProof = new byte[LanPairingAuthProtocol.PinProofBytes];
            var transcript = LanPairingAuthProtocol.BuildAuthTranscript(
                ch.CertificateFingerprint,
                ch.ServerNonce,
                LanAuthMode.Reconnect,
                zeroProof,
                clientSpki,
                Encoding.UTF8.GetBytes("Pixel-Tablet"));
            var sig = clientKey.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return ControlProtocolV1.EncodeLanPairConfirm(new LanPairConfirmMessage(
                ch.CertificateFingerprint,
                LanAuthMode.Reconnect,
                zeroProof,
                clientSpki,
                sig,
                "Pixel-Tablet"));
        }, timeout.Token).GetAwaiter().GetResult();
        s3.GetAwaiter().GetResult();
        Check(ControlProtocolV1.PeekType(r3) == ControlMessageType.LanPairAck,
            "Trusted reconnect over TLS did not receive LAN_PAIR_ACK");
    }
    finally
    {
        listener.Stop();
    }
}

void TestMonitorMappingStateThreadSafety()
{
    var monitors = new[]
    {
        new DesktopRectangle(0, 0, 1920, 1080),
        new DesktopRectangle(1920, 0, 2560, 1440),
    };
    var virtualDesktop = new DesktopRectangle(0, 0, 4480, 1440);

    (DesktopCoordinateMapper Mapper, string Description) Factory(
        int monitorIndex,
        CoordinateMappingSettings settings,
        SurfaceSize? surface)
    {
        var rect = monitors[monitorIndex];
        return (new DesktopCoordinateMapper(rect, virtualDesktop, settings, surface), $"Monitor {monitorIndex}");
    }

    var initialSettings = CoordinateMappingSettings.Default;
    var (initialMapper, initialDesc) = Factory(0, initialSettings, null);
    var state = new MonitorMappingState(new MonitorMappingSnapshot(0, initialDesc, initialSettings, null, initialMapper));

    var settingsPool = new[]
    {
        CoordinateMappingSettings.Default,
        new CoordinateMappingSettings(AspectRatioMode.FitMonitor, AspectAlignment.Center, MonitorRegion.LeftHalf),
        new CoordinateMappingSettings(AspectRatioMode.FitTablet, AspectAlignment.End, MonitorRegion.RightHalf),
        new CoordinateMappingSettings(AspectRatioMode.FitMonitor, AspectAlignment.Start, MonitorRegion.Center80),
    };
    var surfaces = new SurfaceSize?[]
    {
        null,
        new SurfaceSize(2560, 1600),
        new SurfaceSize(2000, 1200),
    };

    var stop = 0;
    Exception? observedError = null;
    void RecordError(Exception exception) => Interlocked.CompareExchange(ref observedError, exception, null);

    var writers = Enumerable.Range(0, 4).Select(workerId => Task.Run(() =>
    {
        try
        {
            for (var i = 0; i < 4_000; i++)
            {
                if ((i + workerId) % 2 == 0)
                {
                    state.SetMonitor((i + workerId) % monitors.Length, Factory);
                }
                else
                {
                    var settings = settingsPool[(i + workerId) % settingsPool.Length];
                    var surface = surfaces[(i + workerId) % surfaces.Length];
                    state.SetMapping(
                        settings,
                        surface,
                        idx => Math.Clamp(idx, 0, monitors.Length - 1),
                        Factory);
                }
            }
        }
        catch (Exception exception)
        {
            RecordError(exception);
        }
    })).ToArray();

    var readers = Enumerable.Range(0, 4).Select(readerId => Task.Run(() =>
    {
        _ = readerId;
        try
        {
            while (Volatile.Read(ref stop) == 0)
            {
                var snapshot = state.Current;
                if (snapshot.Mapper.Settings != snapshot.MappingSettings)
                    throw new InvalidOperationException("Observed torn mapping settings vs mapper");
                if (snapshot.Mapper.TabletSurface != snapshot.TabletSurface)
                    throw new InvalidOperationException("Observed torn tablet surface vs mapper");
                if (snapshot.Mapper.TargetMonitor != monitors[snapshot.MonitorIndex])
                    throw new InvalidOperationException("Observed torn monitor index vs target monitor");
                var mapped = snapshot.Mapper.Map(32768, 32768);
                var virtualPixel = snapshot.Mapper.MapToVirtualPixel(16384, 49152);
                if (mapped.X < 0 || virtualPixel.X < 0)
                    throw new InvalidOperationException("Unexpected negative mapped coordinate");
            }
        }
        catch (Exception exception)
        {
            RecordError(exception);
        }
    })).ToArray();

    Task.WaitAll(writers);
    Volatile.Write(ref stop, 1);
    Task.WaitAll(readers);
    if (observedError is not null)
        throw new InvalidOperationException($"MonitorMappingState concurrency failure: {observedError.Message}", observedError);
}

void TestLanTlsServerIdentity()
{
    using var identity = LanPairingIdentity.Create(TimeSpan.FromMinutes(5));
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var endpoint = (IPEndPoint)listener.LocalEndpoint;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var server = Task.Run(async () =>
    {
        using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
        using var tls = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = identity.Certificate,
            ClientCertificateRequired = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        }, timeout.Token);
    }, timeout.Token);

    using var client = new TcpClient();
    client.ConnectAsync(IPAddress.Loopback, endpoint.Port, timeout.Token).GetAwaiter().GetResult();
    using var clientTls = new SslStream(
        client.GetStream(),
        leaveInnerStreamOpen: false,
        (_, _, _, _) => true);
    clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
    {
        TargetHost = "DeskInk LAN Pairing",
        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
    }, timeout.Token).GetAwaiter().GetResult();
    server.GetAwaiter().GetResult();
    listener.Stop();
}

void TestLanDiscoveryCodec()
{
    const ulong nonce = 0x1020304050607080;
    var query = LanDiscoveryProtocol.EncodeQuery(nonce);
    Check(query.Length == 16 && LanDiscoveryProtocol.DecodeQuery(query) == nonce,
        "LAN discovery query mismatch");
    var fingerprint = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
    var encoded = LanDiscoveryProtocol.EncodeReply(
        new LanDiscoveryReply(nonce, DeskInkConstants.LanControlPort, fingerprint, "DESK-PC"));
    var reply = LanDiscoveryProtocol.DecodeReply(encoded);
    Check(reply.Nonce == nonce && reply.ControlPort == DeskInkConstants.LanControlPort,
        "LAN discovery reply metadata mismatch");
    Check(reply.CertificateFingerprint.AsSpan().SequenceEqual(fingerprint) && reply.HostName == "DESK-PC",
        "LAN discovery identity mismatch");
    var tampered = encoded.ToArray();
    tampered[6]--;
    ExpectProtocolError(() => LanDiscoveryProtocol.DecodeReply(tampered),
        "LAN discovery bad length was accepted");
}

void TestMouseInputTranslation()
{
    var translator = new MouseInputTranslator();
    var actions = new List<MouseAction>();
    var hover = Sample(PenSampleState.InRange) with { XNormalized = 10, YNormalized = 20 };
    var contact = hover with { State = PenSampleState.InRange | PenSampleState.Contact };
    var release = hover;
    translator.Apply(GoldenFrame() with { Samples = [hover, contact, contact, release] }, actions.Add);
    Check(
        actions.Select(action => action.Kind).SequenceEqual([
            MouseActionKind.MoveAbsolute,
            MouseActionKind.MoveAbsolute,
            MouseActionKind.LeftDown,
            MouseActionKind.MoveAbsolute,
            MouseActionKind.MoveAbsolute,
            MouseActionKind.LeftUp,
        ]),
        "Stylus click/drag actions mismatch");

    actions.Clear();
    var sideButton = hover with { Buttons = 32 };
    translator.Apply(GoldenFrame() with { Samples = [sideButton, hover] }, actions.Add);
    Check(
        actions.Select(action => action.Kind).SequenceEqual([
            MouseActionKind.MoveAbsolute,
            MouseActionKind.RightDown,
            MouseActionKind.MoveAbsolute,
            MouseActionKind.RightUp,
        ]),
        "Stylus side-button actions mismatch");

    actions.Clear();
    translator = new MouseInputTranslator();
    var fingerFrame = GoldenFrame() with
    {
        ToolKind = ToolKind.Finger,
        PointerId = 3,
        Samples = [
            Sample(PenSampleState.InRange | PenSampleState.Contact) with { YNormalized = 10_000 },
            Sample(PenSampleState.InRange | PenSampleState.Contact) with { YNormalized = 10_400 },
            Sample(PenSampleState.InRange) with { YNormalized = 10_400 },
        ],
    };
    translator.Apply(fingerFrame, actions.Add);
    Check(actions.Count == 1 && actions[0] == new MouseAction(MouseActionKind.Wheel, WheelDelta: 8),
        "Finger scroll action mismatch");

    actions.Clear();
    translator = new MouseInputTranslator();
    translator.SetMode(MouseMode.PenScroll, actions.Add);
    translator.Apply(GoldenFrame() with
    {
        Samples = [
            hover,
            contact with { YNormalized = 10_000 },
            contact with { YNormalized = 10_400 },
            release with { YNormalized = 10_400 },
        ],
    }, actions.Add);
    Check(
        actions.Select(action => action.Kind).SequenceEqual([
            MouseActionKind.MoveAbsolute,
            MouseActionKind.Wheel,
            MouseActionKind.MoveAbsolute,
        ]),
        "Persistent pen-scroll actions mismatch");
    Check(!actions.Any(action => action.Kind is MouseActionKind.LeftDown or MouseActionKind.LeftUp),
        "Pen-scroll mode emitted a left button action");

    actions.Clear();
    translator = new MouseInputTranslator();
    translator.Apply(GoldenFrame() with { Samples = [hover] }, actions.Add);
    actions.Clear();
    translator.Apply(fingerFrame, actions.Add);
    Check(actions.Count == 0, "Finger/palm scroll was not suppressed while stylus was in range");

    actions.Clear();
    translator = new MouseInputTranslator();
    translator.Apply(GoldenFrame() with { Samples = [contact] }, actions.Add);
    actions.Clear();
    translator.ReleaseAll(actions.Add);
    Check(actions.Count == 1 && actions[0].Kind == MouseActionKind.LeftUp,
        "Mouse failsafe did not release left button");
}

void TestSyntheticPenTranslation()
{
    var translator = new PenInputTranslator();
    var actions = new List<SyntheticPenAction>();
    var hover = Sample(
        PenSampleState.InRange |
        PenSampleState.PressureValid |
        PenSampleState.TiltValid |
        PenSampleState.OrientationValid) with
    {
        XNormalized = 10,
        YNormalized = 20,
        PressureNormalized = ushort.MaxValue,
        TiltCentidegrees = 3000,
        OrientationCentidegrees = 9000,
    };
    var contact = hover with { State = hover.State | PenSampleState.Contact };
    translator.Apply(GoldenFrame() with { Samples = [hover, contact, contact, hover, Sample(PenSampleState.None)] },
        actions.Add);

    Check(actions.Count == 5, "Synthetic pen lifecycle action count mismatch");
    Check(actions[0].PointerFlags.HasFlag(SyntheticPointerFlags.New) &&
        actions[0].PointerFlags.HasFlag(SyntheticPointerFlags.InRange), "Initial hover flags mismatch");
    Check(actions[1].PointerFlags.HasFlag(SyntheticPointerFlags.Down), "Pen down was not emitted");
    Check(actions[2].PointerFlags.HasFlag(SyntheticPointerFlags.Update), "Contact update was not emitted");
    Check(actions[3].PointerFlags.HasFlag(SyntheticPointerFlags.Up), "Pen up was not emitted");
    Check(!actions[4].PointerFlags.HasFlag(SyntheticPointerFlags.InRange), "Hover exit retained in-range");
    Check(actions[1].Pressure == 1024, "Pressure was not normalized to 0..1024");
    Check(actions[1].TiltX == 30 && actions[1].TiltY == 0, "Tilt/orientation conversion mismatch");
    Check(actions[1].PenMask.HasFlag(SyntheticPenMask.Pressure | SyntheticPenMask.TiltX | SyntheticPenMask.TiltY),
        "Valid pen fields were not advertised");

    Check(PenInputTranslator.ResolveTilt(3000, 0) == (0, -30), "Up orientation tilt mismatch");
    Check(PenInputTranslator.ResolveTilt(3000, -9000) == (-30, 0), "Left orientation tilt mismatch");
    Check(PenInputTranslator.ResolveTilt(3000, 18000) == (0, 30), "Down orientation tilt mismatch");

    actions.Clear();
    translator = new PenInputTranslator();
    translator.Apply(GoldenFrame() with
    {
        ToolKind = ToolKind.Eraser,
        Samples = [contact with { Buttons = 32 }],
    }, actions.Add);
    Check(actions.Single().PenFlags.HasFlag(
        SyntheticPenFlags.Barrel | SyntheticPenFlags.Inverted | SyntheticPenFlags.Eraser),
        "Eraser/barrel flags mismatch");

    actions.Clear();
    translator.ReleaseAll(actions.Add);
    Check(actions.Single().PointerFlags.HasFlag(SyntheticPointerFlags.Up | SyntheticPointerFlags.Canceled),
        "Synthetic pen failsafe release mismatch");
    actions.Clear();
    translator.Apply(GoldenFrame() with { Samples = [contact] }, actions.Add);
    Check(actions.Count == 0, "Stale contact resurrected synthetic pen after failsafe");
    translator.Apply(GoldenFrame() with { Samples = [hover, contact] }, actions.Add);
    Check(actions.Count == 1 && actions[0].PointerFlags.HasFlag(SyntheticPointerFlags.Down),
        "Physical release did not rearm synthetic pen");
}

void TestOverlayStrokeModel()
{
    var document = new OverlayStrokeDocument();
    var start = new OverlayPoint(1_000, 2_000, 10_000);
    var end = new OverlayPoint(5_000, 2_000, 50_000);
    document.BeginStroke(OverlayTool.Pen, start, 123);
    document.AppendPoint(end);
    Check(document.EndStroke(), "Overlay stroke was not committed");
    Check(document.Strokes.Count == 1 && document.Strokes[0].Points.Count == 2,
        "Overlay stroke points mismatch");
    Check(document.Undo() && document.Strokes.Count == 0, "Overlay undo failed");
    Check(document.Redo() && document.Strokes.Count == 1, "Overlay redo failed");

    Check(document.EraseAt(new OverlayPoint(3_000, 2_100, 0), 200),
        "Segment eraser did not hit the stroke");
    Check(document.Strokes.Count == 0, "Eraser left the hit stroke behind");
    Check(document.Undo() && document.Strokes.Count == 1, "Undo eraser failed");
    Check(document.Clear() && document.Strokes.Count == 0, "Overlay clear failed");
    Check(document.Undo() && document.Strokes.Count == 1, "Undo clear failed");
    document.BeginStroke(OverlayTool.Highlighter, start, 456);
    Check(document.SnapshotActiveStroke()?.Brush.Opacity == 80,
        "Highlighter opacity/style mismatch");
    document.CancelStroke();
}

void TestOverlayInputTranslation()
{
    var translator = new OverlayInputTranslator();
    var actions = new List<OverlayInputAction>();
    var hover = Sample(PenSampleState.InRange) with { XNormalized = 10, YNormalized = 20 };
    var contact = hover with
    {
        State = PenSampleState.InRange | PenSampleState.Contact | PenSampleState.PressureValid,
        PressureNormalized = 30_000,
    };
    translator.Apply(GoldenFrame() with { Samples = [hover, contact, contact, hover] },
        OverlayTool.Pen, actions.Add);
    Check(actions.Select(action => action.Kind).SequenceEqual([
        OverlayInputActionKind.BeginStroke,
        OverlayInputActionKind.AppendPoint,
        OverlayInputActionKind.AppendPoint,
        OverlayInputActionKind.EndStroke,
    ]), "Overlay draw action sequence mismatch");
    Check(actions[0].Point.PressureNormalized == 30_000, "Overlay pressure was not preserved");

    actions.Clear();
    translator.Apply(GoldenFrame() with
    {
        Samples = [contact with { Buttons = 32 }],
    }, OverlayTool.Pen, actions.Add);
    Check(actions.Count == 1 && actions[0].Kind == OverlayInputActionKind.EraseAt,
        "Side-button eraser action mismatch");

    actions.Clear();
    translator.Apply(GoldenFrame() with { Samples = [contact] }, OverlayTool.Highlighter, actions.Add);
    translator.ReleaseAll(actions.Add);
    Check(actions.Select(action => action.Kind).SequenceEqual([
        OverlayInputActionKind.BeginStroke,
        OverlayInputActionKind.CancelStroke,
    ]), "Overlay disconnect cancel mismatch");
}

void TestDesktopCoordinateMapping()
{
    var mapper = new DesktopCoordinateMapper(
        new DesktopRectangle(0, 0, 1920, 1080),
        new DesktopRectangle(-1920, 0, 3840, 1080));
    var left = mapper.Map(0, 0);
    var right = mapper.Map(ushort.MaxValue, ushort.MaxValue);
    var primaryVirtualPixel = mapper.MapToVirtualPixel(0, 0);
    Check(left.X is >= 32760 and <= 32780 && left.Y == 0,
        $"Negative-origin left mapping mismatch: {left}");
    Check(right.X == ushort.MaxValue && right.Y == ushort.MaxValue,
        $"Selected-monitor bottom-right mapping mismatch: {right}");
    Check(primaryVirtualPixel == new AbsolutePoint(1920, 0),
        $"Primary monitor virtual-pixel origin mismatch: {primaryVirtualPixel}");

    var leftMonitor = new DesktopCoordinateMapper(
        new DesktopRectangle(-1920, 0, 1920, 1080),
        new DesktopRectangle(-1920, 0, 3840, 1080));
    Check(leftMonitor.Map(0, 0).X == 0, "Negative monitor origin did not map to virtual origin");
    Check(leftMonitor.MapToPixel(0, 0) == new AbsolutePoint(-1920, 0),
        "Synthetic pointer pixel mapping ignored monitor origin");
    Check(leftMonitor.MapToPixel(ushort.MaxValue, ushort.MaxValue) == new AbsolutePoint(-1, 1079),
        "Synthetic pointer pixel mapping missed monitor edge");
    Check(leftMonitor.MapToVirtualPixel(0, 0) == new AbsolutePoint(0, 0),
        "Synthetic pointer coordinates were not relative to virtual-screen origin");
}

void TestAspectRatioAndActiveRegionMapping()
{
    var monitor16x9 = new DesktopRectangle(0, 0, 1920, 1080);
    var virtualDesktop = monitor16x9;
    var tablet16x10 = new SurfaceSize(2560, 1600);

    // FitMonitor pillarbox: 16:10 tablet inside 16:9 monitor -> 1728x1080
    var pillarCenter = new DesktopCoordinateMapper(
        monitor16x9,
        virtualDesktop,
        new CoordinateMappingSettings(AspectRatioMode.FitMonitor, AspectAlignment.Center, MonitorRegion.Full),
        tablet16x10);
    Check(pillarCenter.EffectiveDestination == new DesktopRectangle(96, 0, 1728, 1080),
        $"Expected centered pillarbox 1728x1080 at x=96, got {pillarCenter.EffectiveDestination}");
    Check(pillarCenter.MapToPixel(0, 0) == new AbsolutePoint(96, 0), "Pillarbox left edge mismatch");
    Check(pillarCenter.MapToPixel(ushort.MaxValue, ushort.MaxValue) == new AbsolutePoint(1823, 1079),
        "Pillarbox right/bottom edge mismatch");

    var pillarStart = new DesktopCoordinateMapper(
        monitor16x9,
        virtualDesktop,
        new CoordinateMappingSettings(AspectRatioMode.FitMonitor, AspectAlignment.Start, MonitorRegion.Full),
        tablet16x10);
    Check(pillarStart.EffectiveDestination == new DesktopRectangle(0, 0, 1728, 1080),
        $"Expected start-aligned pillarbox, got {pillarStart.EffectiveDestination}");

    var pillarEnd = new DesktopCoordinateMapper(
        monitor16x9,
        virtualDesktop,
        new CoordinateMappingSettings(AspectRatioMode.FitMonitor, AspectAlignment.End, MonitorRegion.Full),
        tablet16x10);
    Check(pillarEnd.EffectiveDestination == new DesktopRectangle(192, 0, 1728, 1080),
        $"Expected end-aligned pillarbox, got {pillarEnd.EffectiveDestination}");

    // FitMonitor letterbox: 16:10 tablet inside vertical 9:16 monitor -> 1080x675
    var verticalMonitor = new DesktopRectangle(1920, 0, 1080, 1920);
    var letterboxCenter = new DesktopCoordinateMapper(
        verticalMonitor,
        new DesktopRectangle(0, 0, 3000, 1920),
        new CoordinateMappingSettings(AspectRatioMode.FitMonitor, AspectAlignment.Center, MonitorRegion.Full),
        tablet16x10);
    Check(letterboxCenter.EffectiveDestination == new DesktopRectangle(1920, 622, 1080, 675),
        $"Expected centered letterbox on vertical monitor, got {letterboxCenter.EffectiveDestination}");

    // Active monitor region combined with FitMonitor: LeftHalf (960x1080) + 16:10 tablet -> 960x600 centered at y=240
    var leftHalfFitted = new DesktopCoordinateMapper(
        monitor16x9,
        virtualDesktop,
        new CoordinateMappingSettings(AspectRatioMode.FitMonitor, AspectAlignment.Center, MonitorRegion.LeftHalf),
        tablet16x10);
    Check(leftHalfFitted.ActiveMonitorRegion == new DesktopRectangle(0, 0, 960, 1080),
        $"LeftHalf active region mismatch: {leftHalfFitted.ActiveMonitorRegion}");
    Check(leftHalfFitted.EffectiveDestination == new DesktopRectangle(0, 240, 960, 600),
        $"LeftHalf FitMonitor destination mismatch: {leftHalfFitted.EffectiveDestination}");

    // FitTablet keeps 100% of active monitor region reachable on Windows, shrinks tablet active box
    var fitTabletMapper = new DesktopCoordinateMapper(
        monitor16x9,
        virtualDesktop,
        new CoordinateMappingSettings(AspectRatioMode.FitTablet, AspectAlignment.Center, MonitorRegion.RightHalf),
        tablet16x10);
    Check(fitTabletMapper.EffectiveDestination == new DesktopRectangle(960, 0, 960, 1080),
        $"FitTablet must cover full active monitor region, got {fitTabletMapper.EffectiveDestination}");

    var tabletAreaLetterbox = CoordinateMappingMath.ResolveTabletActiveArea(
        monitor16x9,
        AspectRatioMode.FitTablet,
        AspectAlignment.Center,
        tablet16x10);
    Check(Math.Abs(tabletAreaLetterbox.Left) < 1e-6 &&
        Math.Abs(tabletAreaLetterbox.Width - 1.0) < 1e-6 &&
        Math.Abs(tabletAreaLetterbox.Height - 0.9) < 1e-6 &&
        Math.Abs(tabletAreaLetterbox.Top - 0.05) < 1e-6,
        $"Expected centered 0.9-height tablet letterbox, got {tabletAreaLetterbox}");

    var tabletAreaPillarbox = CoordinateMappingMath.ResolveTabletActiveArea(
        new DesktopRectangle(0, 0, 1600, 1200),
        AspectRatioMode.FitTablet,
        AspectAlignment.End,
        tablet16x10);
    Check(Math.Abs(tabletAreaPillarbox.Height - 1.0) < 1e-6 &&
        Math.Abs(tabletAreaPillarbox.Width - (5.0 / 6.0)) < 1e-6 &&
        Math.Abs(tabletAreaPillarbox.Left - (1.0 / 6.0)) < 1e-6,
        $"Expected end-aligned 4:3 tablet pillarbox, got {tabletAreaPillarbox}");

    // Overlay monitor-normalized coordinate mapping
    var stretchMapper = new DesktopCoordinateMapper(monitor16x9, virtualDesktop);
    Check(stretchMapper.MapToMonitorNormalized(12345, 54321) == new AbsolutePoint(12345, 54321),
        "Stretch full-monitor MapToMonitorNormalized must be exact identity");
    var rightHalfStart = fitTabletMapper.MapToMonitorNormalized(0, 0);
    var rightHalfEnd = fitTabletMapper.MapToMonitorNormalized(ushort.MaxValue, ushort.MaxValue);
    Check(rightHalfStart.X is >= 32770 and <= 32795 && rightHalfStart.Y == 0,
        $"RightHalf start monitor-normalized mismatch: {rightHalfStart}");
    Check(rightHalfEnd.X == ushort.MaxValue && rightHalfEnd.Y == ushort.MaxValue,
        $"RightHalf end monitor-normalized mismatch: {rightHalfEnd}");

    // MonitorRegion validation
    var custom = MonitorRegion.FromPercentages(10, 15, 70, 65);
    Check(custom == new MonitorRegion(1000, 1500, 7000, 6500), $"Custom percentage region mismatch: {custom}");
    Check(!new MonitorRegion(6000, 0, 5000, 10000).IsValid, "Overflowing region must be invalid");
    Check(!new MonitorRegion(0, 0, 400, 10000).IsValid, "Region smaller than 5% must be invalid");
}

void TestV1ControlProtocolExtensions()
{
    const ulong sessionId = 0x1122334455667788;

    var goodbye = ControlProtocolV1.EncodeGoodbye(sessionId);
    Check(ControlProtocolV1.PeekType(goodbye) == ControlMessageType.Goodbye, "GOODBYE type mismatch");
    Check(ControlProtocolV1.DecodeGoodbye(goodbye) == sessionId, "GOODBYE session mismatch");
    ExpectProtocolError(() => ControlProtocolV1.EncodeGoodbye(0), "Zero session GOODBYE accepted");

    var metrics = ControlProtocolV1.EncodeSetSurfaceMetrics(new SetSurfaceMetricsMessage(sessionId, 2560, 1600));
    var decodedMetrics = ControlProtocolV1.DecodeSetSurfaceMetrics(metrics);
    Check(decodedMetrics == new SetSurfaceMetricsMessage(sessionId, 2560, 1600), "SET_SURFACE_METRICS mismatch");
    ExpectProtocolError(
        () => ControlProtocolV1.EncodeSetSurfaceMetrics(new SetSurfaceMetricsMessage(sessionId, 0, 1600)),
        "Zero surface width accepted");

    var settings = new CoordinateMappingSettings(
        AspectRatioMode.FitTablet,
        AspectAlignment.End,
        MonitorRegion.FromPercentages(10, 5, 80, 90));
    var config = ControlProtocolV1.EncodeSetMappingConfig(new SetMappingConfigMessage(sessionId, settings));
    var decodedConfig = ControlProtocolV1.DecodeSetMappingConfig(config);
    Check(decodedConfig == new SetMappingConfigMessage(sessionId, settings), "SET_MAPPING_CONFIG mismatch");

    var state = new DisplayMappingStateMessage(sessionId, 1, settings, 1536, 972);
    var encodedState = ControlProtocolV1.EncodeDisplayMappingState(state);
    Check(ControlProtocolV1.PeekType(encodedState) == ControlMessageType.DisplayMappingState,
        "DISPLAY_MAPPING_STATE type mismatch");
    var decodedState = ControlProtocolV1.DecodeDisplayMappingState(encodedState);
    Check(decodedState == state, "DISPLAY_MAPPING_STATE roundtrip mismatch");

    var badReserved = encodedState.ToArray();
    badReserved[ProtocolV1Codec.HeaderBytes + 3] = 1;
    ExpectProtocolError(() => ControlProtocolV1.DecodeDisplayMappingState(badReserved),
        "Non-zero reserved byte in DISPLAY_MAPPING_STATE accepted");
}

void TestSyntheticLoad()
{
    const int batchSize = 32;
    const int batches = 3125;
    var samples = Enumerable.Range(0, batchSize)
        .Select(index => Sample(PenSampleState.InRange | PenSampleState.Contact) with
        {
            DeltaTimeUs = (uint)index * 100,
            StateGeneration = 1,
        })
        .ToArray();
    _ = ProtocolV1Codec.DecodeInputBatch(
        ProtocolV1Codec.EncodeInputBatch(GoldenFrame() with { Samples = samples }));
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    var memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
    long decodedSamples = 0;
    for (var index = 0; index < batches; index++)
    {
        var bytes = ProtocolV1Codec.EncodeInputBatch(
            GoldenFrame() with { Sequence = (uint)index, Samples = samples });
        decodedSamples += ProtocolV1Codec.DecodeInputBatch(bytes).Samples.Count;
    }
    Check(decodedSamples == 100_000, $"synthetic sample total was {decodedSamples}");
    var memoryAfter = GC.GetTotalMemory(forceFullCollection: true);
    var retainedGrowth = memoryAfter - memoryBefore;
    Check(retainedGrowth < 16 * 1024 * 1024, $"retained memory grew by {retainedGrowth} bytes");
    Console.WriteLine($"INFO: retained memory growth after 100k samples: {retainedGrowth} bytes");
}

InputBatchFrame GoldenFrame() => new(
    0x0102030405060708,
    42,
    1_000_000,
    ToolKind.Stylus,
    7,
    [new PenSample(250, 9, 32768, 16384, 49151, 1234, 567, -9000, 32, (PenSampleState)0x003f)]);

PenSample Sample(PenSampleState state) => new(0, 0, 1, 1, 0, 0, 0, 0, 0, state);

byte[] LoadGoldenVector()
{
    var path = Path.Combine(AppContext.BaseDirectory, "input-batch-v1.hex");
    return Convert.FromHexString(File.ReadAllText(path).Trim());
}
