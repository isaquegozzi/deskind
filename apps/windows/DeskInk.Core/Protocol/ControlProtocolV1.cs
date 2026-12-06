using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DeskInk.Core.Input;
using DeskInk.Core.Overlay;
using DeskInk.Core.Transport;

namespace DeskInk.Core.Protocol;

public enum ControlMessageType : byte
{
    Hello = 0x01,
    HelloAck = 0x02,
    InputBind = 0x03,
    Ping = 0x04,
    Pong = 0x05,
    Goodbye = 0x06,
    SetClockSync = 0x07,
    SetMouseMode = 0x20,
    SetMonitor = 0x21,
    SetOverlayTool = 0x22,
    OverlayCommand = 0x23,
    SetOverlayMode = 0x24,
    SetOutputMode = 0x25,
    ExecuteShortcut = 0x26,
    SetSurfaceMetrics = 0x27,
    SetMappingConfig = 0x28,
    DisplayMappingState = 0x29,
    LanPairChallenge = 0x30,
    LanPairConfirm = 0x31,
    LanPairAck = 0x32,
    LanPairReject = 0x33,
}

public enum MouseMode : byte
{
    ClickDrag = 0,
    PenScroll = 1,
}

public readonly record struct HelloMessage(ulong ClientNonce);
public readonly record struct HelloAckMessage(
    ulong SessionId,
    byte[] InputBindToken,
    byte MonitorCount,
    byte SelectedMonitorIndex);
public readonly record struct InputBindMessage(ulong SessionId, byte[] InputBindToken);
public readonly record struct PingMessage(ulong SessionId, long ClientTimeUs);
public readonly record struct PongMessage(ulong SessionId, long ClientTimeUs, long HostReceiveTimeUs, long HostSendTimeUs);
public readonly record struct SetClockSyncMessage(ulong SessionId, long HostMinusClientUs, uint UncertaintyUs);
public readonly record struct SetMouseModeMessage(ulong SessionId, MouseMode Mode);
public readonly record struct SetMonitorMessage(ulong SessionId, byte MonitorIndex);
public enum OverlayControlCommand : byte { Undo = 0, Redo = 1, Clear = 2 }
public enum OverlayMode : byte { Hidden = 0, ClickThrough = 1, Interactive = 2 }
public readonly record struct SetOverlayToolMessage(ulong SessionId, OverlayTool Tool);
public readonly record struct OverlayCommandMessage(ulong SessionId, OverlayControlCommand Command);
public readonly record struct SetOverlayModeMessage(ulong SessionId, OverlayMode Mode);
public enum DeskInkOutputMode : byte { Mouse = 0, SyntheticPen = 1, Overlay = 2 }
public readonly record struct SetOutputModeMessage(ulong SessionId, DeskInkOutputMode Mode);
public enum ShortcutCommand : byte
{
    Copy = 0,
    Paste = 1,
    Find = 2,
    PageUp = 3,
    PageDown = 4,
    MediaPlayPause = 5,
    VolumeDown = 6,
    VolumeUp = 7,
}
public readonly record struct ExecuteShortcutMessage(ulong SessionId, ShortcutCommand Command);
public readonly record struct SetSurfaceMetricsMessage(ulong SessionId, int WidthPx, int HeightPx);
public readonly record struct SetMappingConfigMessage(ulong SessionId, CoordinateMappingSettings Settings);
public readonly record struct DisplayMappingStateMessage(
    ulong SessionId,
    byte MonitorIndex,
    CoordinateMappingSettings Settings,
    int ActiveRegionWidthPx,
    int ActiveRegionHeightPx);
public enum LanAuthMode : byte
{
    Reconnect = 0x00,
    PairWithPin = 0x01,
}

[Flags]
public enum LanPairChallengeFlags : byte
{
    None = 0x00,
    PairingWindowOpen = 0x01,
}

public enum LanPairRejectReason : byte
{
    PairingRequired = 1,
    InvalidOrExpiredPin = 2,
    RateLimited = 3,
    InvalidSignature = 4,
    HostBusy = 5,
}

public readonly record struct LanPairChallengeMessage(
    byte[] CertificateFingerprint,
    byte[] ServerNonce,
    LanPairChallengeFlags Flags);

public readonly record struct LanPairConfirmMessage(
    byte[] CertificateFingerprint,
    LanAuthMode AuthMode,
    byte[] PinProof,
    byte[] ClientPublicKeySpki,
    byte[] SignatureDer,
    string ClientName);

public readonly record struct LanPairRejectMessage(LanPairRejectReason Reason);

public readonly record struct LanPairAckMessage(
    ulong SessionId,
    byte[] SessionSecret,
    byte MonitorCount,
    byte SelectedMonitorIndex,
    ushort UdpInputPort);

public static class ControlProtocolV1
{
    private delegate void PayloadWriter(Span<byte> payload);

    public const int BindTokenBytes = 16;
    public const int LanServerNonceBytes = 32;
    public const int LanPinProofBytes = 32;
    public const int LanChallengePayloadBytes = SHA256.HashSizeInBytes + LanServerNonceBytes + 1;
    public const int LanConfirmFixedPayloadBytes = SHA256.HashSizeInBytes + 2 + LanPinProofBytes + 6;
    public const int LanMinClientPublicKeyBytes = 64;
    public const int LanMaxClientPublicKeyBytes = 256;
    public const int LanMinSignatureBytes = 64;
    public const int LanMaxSignatureBytes = 128;
    public const int LanMaxClientNameBytes = 64;

    public static byte[] EncodeHello(HelloMessage message)
    {
        if (message.ClientNonce == 0) throw new ProtocolException("HELLO nonce is zero");
        return Encode(ControlMessageType.Hello, 0, sizeof(ulong), payload =>
            BinaryPrimitives.WriteUInt64LittleEndian(payload, message.ClientNonce));
    }

    public static HelloAckMessage DecodeHelloAck(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.HelloAck, BindTokenBytes + 2);
        var sessionId = ReadSession(frame, "HELLO_ACK");
        var monitorCount = payload[BindTokenBytes];
        var selectedMonitorIndex = payload[BindTokenBytes + 1];
        if (monitorCount == 0 || selectedMonitorIndex >= monitorCount)
        {
            throw new ProtocolException("Invalid monitor selection in HELLO_ACK");
        }
        return new HelloAckMessage(
            sessionId,
            payload[..BindTokenBytes].ToArray(),
            monitorCount,
            selectedMonitorIndex);
    }

    public static byte[] EncodeInputBind(InputBindMessage message)
    {
        if (message.SessionId == 0) throw new ProtocolException("INPUT_BIND session is zero");
        if (message.InputBindToken.Length != BindTokenBytes)
        {
            throw new ProtocolException("Invalid bind token length");
        }
        return Encode(ControlMessageType.InputBind, message.SessionId, BindTokenBytes, payload =>
            message.InputBindToken.CopyTo(payload));
    }

    public static byte[] EncodeHelloAck(HelloAckMessage message)
    {
        if (message.SessionId == 0) throw new ProtocolException("HELLO_ACK session is zero");
        if (message.InputBindToken.Length != BindTokenBytes)
        {
            throw new ProtocolException("Invalid bind token length");
        }
        if (message.MonitorCount == 0 || message.SelectedMonitorIndex >= message.MonitorCount)
        {
            throw new ProtocolException("Invalid monitor selection in HELLO_ACK");
        }
        return Encode(
            ControlMessageType.HelloAck,
            message.SessionId,
            BindTokenBytes + 2,
            payload =>
            {
                message.InputBindToken.CopyTo(payload);
                payload[BindTokenBytes] = message.MonitorCount;
                payload[BindTokenBytes + 1] = message.SelectedMonitorIndex;
            });
    }

    public static HelloMessage DecodeHello(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.Hello, expectedPayloadBytes: sizeof(ulong));
        return new HelloMessage(BinaryPrimitives.ReadUInt64LittleEndian(payload));
    }

    public static InputBindMessage DecodeInputBind(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.InputBind, BindTokenBytes);
        var sessionId = BinaryPrimitives.ReadUInt64LittleEndian(frame[12..20]);
        if (sessionId == 0) throw new ProtocolException("INPUT_BIND session is zero");
        return new InputBindMessage(sessionId, payload.ToArray());
    }

    public static PingMessage DecodePing(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.Ping, sizeof(long));
        return new PingMessage(ReadSession(frame, "PING"), BinaryPrimitives.ReadInt64LittleEndian(payload));
    }

    public static byte[] EncodePong(PongMessage message)
    {
        if (message.SessionId == 0) throw new ProtocolException("PONG session is zero");
        return Encode(ControlMessageType.Pong, message.SessionId, sizeof(long) * 3, payload =>
        {
            BinaryPrimitives.WriteInt64LittleEndian(payload[0..8], message.ClientTimeUs);
            BinaryPrimitives.WriteInt64LittleEndian(payload[8..16], message.HostReceiveTimeUs);
            BinaryPrimitives.WriteInt64LittleEndian(payload[16..24], message.HostSendTimeUs);
        });
    }

    public static SetClockSyncMessage DecodeSetClockSync(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.SetClockSync, 12);
        return new SetClockSyncMessage(
            ReadSession(frame, "SET_CLOCK_SYNC"),
            BinaryPrimitives.ReadInt64LittleEndian(payload[0..8]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload[8..12]));
    }

    public static SetMouseModeMessage DecodeSetMouseMode(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.SetMouseMode, expectedPayloadBytes: 1);
        var sessionId = BinaryPrimitives.ReadUInt64LittleEndian(frame[12..20]);
        if (sessionId == 0) throw new ProtocolException("SET_MOUSE_MODE session is zero");
        if (!Enum.IsDefined(typeof(MouseMode), payload[0]))
        {
            throw new ProtocolException($"Unknown mouse mode: {payload[0]}");
        }
        return new SetMouseModeMessage(sessionId, (MouseMode)payload[0]);
    }

    public static SetMonitorMessage DecodeSetMonitor(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.SetMonitor, expectedPayloadBytes: 1);
        var sessionId = BinaryPrimitives.ReadUInt64LittleEndian(frame[12..20]);
        if (sessionId == 0) throw new ProtocolException("SET_MONITOR session is zero");
        return new SetMonitorMessage(sessionId, payload[0]);
    }

    public static SetOverlayToolMessage DecodeSetOverlayTool(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.SetOverlayTool, 1);
        var sessionId = ReadSession(frame, "SET_OVERLAY_TOOL");
        if (!Enum.IsDefined(typeof(OverlayTool), payload[0]))
            throw new ProtocolException($"Unknown overlay tool: {payload[0]}");
        return new SetOverlayToolMessage(sessionId, (OverlayTool)payload[0]);
    }

    public static OverlayCommandMessage DecodeOverlayCommand(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.OverlayCommand, 1);
        var sessionId = ReadSession(frame, "OVERLAY_COMMAND");
        if (!Enum.IsDefined(typeof(OverlayControlCommand), payload[0]))
            throw new ProtocolException($"Unknown overlay command: {payload[0]}");
        return new OverlayCommandMessage(sessionId, (OverlayControlCommand)payload[0]);
    }

    public static SetOverlayModeMessage DecodeSetOverlayMode(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.SetOverlayMode, 1);
        var sessionId = ReadSession(frame, "SET_OVERLAY_MODE");
        if (!Enum.IsDefined(typeof(OverlayMode), payload[0]))
            throw new ProtocolException($"Unknown overlay mode: {payload[0]}");
        return new SetOverlayModeMessage(sessionId, (OverlayMode)payload[0]);
    }

    public static SetOutputModeMessage DecodeSetOutputMode(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.SetOutputMode, 1);
        var sessionId = ReadSession(frame, "SET_OUTPUT_MODE");
        if (!Enum.IsDefined(typeof(DeskInkOutputMode), payload[0]))
            throw new ProtocolException($"Unknown output mode: {payload[0]}");
        return new SetOutputModeMessage(sessionId, (DeskInkOutputMode)payload[0]);
    }

    public static ExecuteShortcutMessage DecodeExecuteShortcut(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.ExecuteShortcut, 1);
        var sessionId = ReadSession(frame, "EXECUTE_SHORTCUT");
        if (!Enum.IsDefined(typeof(ShortcutCommand), payload[0]))
            throw new ProtocolException($"Unknown shortcut command: {payload[0]}");
        return new ExecuteShortcutMessage(sessionId, (ShortcutCommand)payload[0]);
    }

    public static byte[] EncodeGoodbye(ulong sessionId)
    {
        if (sessionId == 0) throw new ProtocolException("GOODBYE session is zero");
        return Encode(ControlMessageType.Goodbye, sessionId, 0, _ => { });
    }

    public static ulong DecodeGoodbye(ReadOnlySpan<byte> frame)
    {
        _ = Validate(frame, ControlMessageType.Goodbye, 0);
        return ReadSession(frame, "GOODBYE");
    }

    public static byte[] EncodeSetSurfaceMetrics(SetSurfaceMetricsMessage message)
    {
        if (message.SessionId == 0) throw new ProtocolException("SET_SURFACE_METRICS session is zero");
        if (!new SurfaceSize(message.WidthPx, message.HeightPx).IsValid)
            throw new ProtocolException("Invalid tablet surface dimensions");
        return Encode(ControlMessageType.SetSurfaceMetrics, message.SessionId, 8, payload =>
        {
            BinaryPrimitives.WriteUInt32LittleEndian(payload[0..4], checked((uint)message.WidthPx));
            BinaryPrimitives.WriteUInt32LittleEndian(payload[4..8], checked((uint)message.HeightPx));
        });
    }

    public static SetSurfaceMetricsMessage DecodeSetSurfaceMetrics(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.SetSurfaceMetrics, 8);
        var sessionId = ReadSession(frame, "SET_SURFACE_METRICS");
        var width = BinaryPrimitives.ReadUInt32LittleEndian(payload[0..4]);
        var height = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
        if (width is 0 or > SurfaceSize.MaximumDimension || height is 0 or > SurfaceSize.MaximumDimension)
            throw new ProtocolException("Invalid tablet surface dimensions");
        return new SetSurfaceMetricsMessage(sessionId, (int)width, (int)height);
    }

    public static byte[] EncodeSetMappingConfig(SetMappingConfigMessage message)
    {
        if (message.SessionId == 0) throw new ProtocolException("SET_MAPPING_CONFIG session is zero");
        if (!message.Settings.IsValid) throw new ProtocolException("Invalid mapping settings");
        return Encode(ControlMessageType.SetMappingConfig, message.SessionId, 10, payload =>
        {
            payload[0] = (byte)message.Settings.AspectMode;
            payload[1] = (byte)message.Settings.Alignment;
            BinaryPrimitives.WriteUInt16LittleEndian(payload[2..4], message.Settings.MonitorRegion.LeftBps);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[4..6], message.Settings.MonitorRegion.TopBps);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[6..8], message.Settings.MonitorRegion.WidthBps);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[8..10], message.Settings.MonitorRegion.HeightBps);
        });
    }

    public static SetMappingConfigMessage DecodeSetMappingConfig(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.SetMappingConfig, 10);
        var sessionId = ReadSession(frame, "SET_MAPPING_CONFIG");
        if (!Enum.IsDefined(typeof(AspectRatioMode), payload[0]))
            throw new ProtocolException($"Unknown aspect ratio mode: {payload[0]}");
        if (!Enum.IsDefined(typeof(AspectAlignment), payload[1]))
            throw new ProtocolException($"Unknown aspect alignment: {payload[1]}");
        var region = new MonitorRegion(
            BinaryPrimitives.ReadUInt16LittleEndian(payload[2..4]),
            BinaryPrimitives.ReadUInt16LittleEndian(payload[4..6]),
            BinaryPrimitives.ReadUInt16LittleEndian(payload[6..8]),
            BinaryPrimitives.ReadUInt16LittleEndian(payload[8..10]));
        var settings = new CoordinateMappingSettings(
            (AspectRatioMode)payload[0],
            (AspectAlignment)payload[1],
            region);
        if (!settings.IsValid) throw new ProtocolException("Invalid monitor region in SET_MAPPING_CONFIG");
        return new SetMappingConfigMessage(sessionId, settings);
    }

    public static byte[] EncodeDisplayMappingState(DisplayMappingStateMessage message)
    {
        if (message.SessionId == 0) throw new ProtocolException("DISPLAY_MAPPING_STATE session is zero");
        if (!message.Settings.IsValid) throw new ProtocolException("Invalid mapping settings");
        if (!new SurfaceSize(message.ActiveRegionWidthPx, message.ActiveRegionHeightPx).IsValid)
            throw new ProtocolException("Invalid active monitor dimensions");
        return Encode(ControlMessageType.DisplayMappingState, message.SessionId, 20, payload =>
        {
            payload[0] = message.MonitorIndex;
            payload[1] = (byte)message.Settings.AspectMode;
            payload[2] = (byte)message.Settings.Alignment;
            payload[3] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(payload[4..8], checked((uint)message.ActiveRegionWidthPx));
            BinaryPrimitives.WriteUInt32LittleEndian(payload[8..12], checked((uint)message.ActiveRegionHeightPx));
            BinaryPrimitives.WriteUInt16LittleEndian(payload[12..14], message.Settings.MonitorRegion.LeftBps);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[14..16], message.Settings.MonitorRegion.TopBps);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[16..18], message.Settings.MonitorRegion.WidthBps);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[18..20], message.Settings.MonitorRegion.HeightBps);
        });
    }

    public static DisplayMappingStateMessage DecodeDisplayMappingState(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.DisplayMappingState, 20);
        var sessionId = ReadSession(frame, "DISPLAY_MAPPING_STATE");
        if (!Enum.IsDefined(typeof(AspectRatioMode), payload[1]))
            throw new ProtocolException($"Unknown aspect ratio mode: {payload[1]}");
        if (!Enum.IsDefined(typeof(AspectAlignment), payload[2]))
            throw new ProtocolException($"Unknown aspect alignment: {payload[2]}");
        if (payload[3] != 0) throw new ProtocolException("Reserved byte in DISPLAY_MAPPING_STATE is non-zero");
        var width = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
        var height = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..12]);
        if (width is 0 or > SurfaceSize.MaximumDimension || height is 0 or > SurfaceSize.MaximumDimension)
            throw new ProtocolException("Invalid active monitor dimensions");
        var region = new MonitorRegion(
            BinaryPrimitives.ReadUInt16LittleEndian(payload[12..14]),
            BinaryPrimitives.ReadUInt16LittleEndian(payload[14..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(payload[16..18]),
            BinaryPrimitives.ReadUInt16LittleEndian(payload[18..20]));
        var settings = new CoordinateMappingSettings(
            (AspectRatioMode)payload[1],
            (AspectAlignment)payload[2],
            region);
        if (!settings.IsValid) throw new ProtocolException("Invalid monitor region in DISPLAY_MAPPING_STATE");
        return new DisplayMappingStateMessage(sessionId, payload[0], settings, (int)width, (int)height);
    }

    public static byte[] EncodeLanPairChallenge(
        ReadOnlySpan<byte> certificateFingerprint,
        ReadOnlySpan<byte> serverNonce,
        LanPairChallengeFlags flags = LanPairChallengeFlags.None)
    {
        if (certificateFingerprint.Length != SHA256.HashSizeInBytes)
            throw new ProtocolException("LAN certificate fingerprint must be SHA-256");
        if (serverNonce.Length != LanServerNonceBytes || IsAllZero(serverNonce))
            throw new ProtocolException("LAN server nonce must be 32 non-zero bytes");
        if (((byte)flags & ~(byte)LanPairChallengeFlags.PairingWindowOpen) != 0)
            throw new ProtocolException("Unknown LAN challenge flags");
        var fingerprintCopy = certificateFingerprint.ToArray();
        var nonceCopy = serverNonce.ToArray();
        return Encode(ControlMessageType.LanPairChallenge, 0, LanChallengePayloadBytes, payload =>
        {
            fingerprintCopy.CopyTo(payload[0..32]);
            nonceCopy.CopyTo(payload[32..64]);
            payload[64] = (byte)flags;
        });
    }

    public static LanPairChallengeMessage DecodeLanPairChallenge(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.LanPairChallenge, LanChallengePayloadBytes);
        if (BinaryPrimitives.ReadUInt64LittleEndian(frame[12..20]) != 0)
            throw new ProtocolException("LAN_PAIR_CHALLENGE session must be zero");
        var serverNonce = payload[32..64];
        if (IsAllZero(serverNonce))
            throw new ProtocolException("LAN server nonce is all zero");
        var rawFlags = payload[64];
        if ((rawFlags & ~(byte)LanPairChallengeFlags.PairingWindowOpen) != 0)
            throw new ProtocolException("Unknown LAN challenge flags");
        return new LanPairChallengeMessage(
            payload[0..32].ToArray(),
            serverNonce.ToArray(),
            (LanPairChallengeFlags)rawFlags);
    }

    public static byte[] EncodeLanPairConfirm(LanPairConfirmMessage message)
    {
        if (message.CertificateFingerprint.Length != SHA256.HashSizeInBytes)
            throw new ProtocolException("LAN certificate fingerprint must be SHA-256");
        if (!Enum.IsDefined(typeof(LanAuthMode), message.AuthMode))
            throw new ProtocolException("Unknown LAN authentication mode");
        if (message.PinProof.Length != LanPinProofBytes)
            throw new ProtocolException("LAN PIN proof must be 32 bytes");
        if (message.AuthMode == LanAuthMode.Reconnect && !IsAllZero(message.PinProof))
            throw new ProtocolException("LAN reconnect PIN proof must be zero");
        if (message.ClientPublicKeySpki.Length is < LanMinClientPublicKeyBytes or > LanMaxClientPublicKeyBytes)
            throw new ProtocolException("LAN client public key length is outside limits");
        if (message.SignatureDer.Length is < LanMinSignatureBytes or > LanMaxSignatureBytes)
            throw new ProtocolException("LAN client signature length is outside limits");
        var nameBytes = Encoding.UTF8.GetBytes(message.ClientName ?? string.Empty);
        if (nameBytes.Length > LanMaxClientNameBytes)
            throw new ProtocolException("LAN client name exceeds 64 UTF-8 bytes");

        var payloadBytes = LanConfirmFixedPayloadBytes +
            message.ClientPublicKeySpki.Length +
            message.SignatureDer.Length +
            nameBytes.Length;
        return Encode(ControlMessageType.LanPairConfirm, 0, payloadBytes, payload =>
        {
            message.CertificateFingerprint.CopyTo(payload[0..32]);
            payload[32] = (byte)message.AuthMode;
            payload[33] = 0;
            message.PinProof.CopyTo(payload[34..66]);
            BinaryPrimitives.WriteUInt16LittleEndian(payload[66..68], checked((ushort)message.ClientPublicKeySpki.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(payload[68..70], checked((ushort)message.SignatureDer.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(payload[70..72], checked((ushort)nameBytes.Length));
            var offset = LanConfirmFixedPayloadBytes;
            message.ClientPublicKeySpki.CopyTo(payload[offset..(offset + message.ClientPublicKeySpki.Length)]);
            offset += message.ClientPublicKeySpki.Length;
            message.SignatureDer.CopyTo(payload[offset..(offset + message.SignatureDer.Length)]);
            offset += message.SignatureDer.Length;
            nameBytes.CopyTo(payload[offset..(offset + nameBytes.Length)]);
        });
    }

    public static LanPairConfirmMessage DecodeLanPairConfirm(ReadOnlySpan<byte> frame)
    {
        var payload = ValidateVariablePayload(frame, ControlMessageType.LanPairConfirm, LanConfirmFixedPayloadBytes);
        if (BinaryPrimitives.ReadUInt64LittleEndian(frame[12..20]) != 0)
            throw new ProtocolException("LAN_PAIR_CONFIRM session must be zero");

        var rawMode = payload[32];
        if (!Enum.IsDefined(typeof(LanAuthMode), rawMode))
            throw new ProtocolException($"Unknown LAN authentication mode: {rawMode}");
        var authMode = (LanAuthMode)rawMode;
        if (payload[33] != 0)
            throw new ProtocolException("Reserved byte in LAN_PAIR_CONFIRM is non-zero");

        var pinProof = payload[34..66];
        if (authMode == LanAuthMode.Reconnect && !IsAllZero(pinProof))
            throw new ProtocolException("LAN reconnect PIN proof must be zero");

        var publicKeyLength = BinaryPrimitives.ReadUInt16LittleEndian(payload[66..68]);
        var signatureLength = BinaryPrimitives.ReadUInt16LittleEndian(payload[68..70]);
        var clientNameLength = BinaryPrimitives.ReadUInt16LittleEndian(payload[70..72]);

        if (publicKeyLength is < LanMinClientPublicKeyBytes or > LanMaxClientPublicKeyBytes)
            throw new ProtocolException("LAN client public key length is outside limits");
        if (signatureLength is < LanMinSignatureBytes or > LanMaxSignatureBytes)
            throw new ProtocolException("LAN client signature length is outside limits");
        if (clientNameLength > LanMaxClientNameBytes)
            throw new ProtocolException("LAN client name length is outside limits");

        var expectedPayloadBytes = LanConfirmFixedPayloadBytes + publicKeyLength + signatureLength + clientNameLength;
        if (payload.Length != expectedPayloadBytes)
            throw new ProtocolException("LAN_PAIR_CONFIRM payload length mismatch");

        var offset = LanConfirmFixedPayloadBytes;
        var publicKeySpki = payload[offset..(offset + publicKeyLength)].ToArray();
        offset += publicKeyLength;
        var signatureDer = payload[offset..(offset + signatureLength)].ToArray();
        offset += signatureLength;
        string clientName;
        try
        {
            clientName = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(payload[offset..(offset + clientNameLength)]);
        }
        catch (DecoderFallbackException exception)
        {
            throw new ProtocolException($"LAN client name is not valid UTF-8: {exception.Message}");
        }

        return new LanPairConfirmMessage(
            payload[0..32].ToArray(),
            authMode,
            pinProof.ToArray(),
            publicKeySpki,
            signatureDer,
            clientName);
    }

    public static byte[] EncodeLanPairReject(LanPairRejectReason reason)
    {
        if (!Enum.IsDefined(typeof(LanPairRejectReason), reason))
            throw new ProtocolException("Unknown LAN pair reject reason");
        return Encode(ControlMessageType.LanPairReject, 0, 2, payload =>
        {
            payload[0] = (byte)reason;
            payload[1] = 0;
        });
    }

    public static LanPairRejectMessage DecodeLanPairReject(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.LanPairReject, 2);
        if (BinaryPrimitives.ReadUInt64LittleEndian(frame[12..20]) != 0)
            throw new ProtocolException("LAN_PAIR_REJECT session must be zero");
        if (!Enum.IsDefined(typeof(LanPairRejectReason), payload[0]))
            throw new ProtocolException($"Unknown LAN pair reject reason: {payload[0]}");
        if (payload[1] != 0)
            throw new ProtocolException("Reserved byte in LAN_PAIR_REJECT is non-zero");
        return new LanPairRejectMessage((LanPairRejectReason)payload[0]);
    }

    public static byte[] EncodeLanPairAck(LanPairAckMessage message)
    {
        if (message.SessionId == 0) throw new ProtocolException("LAN_PAIR_ACK session is zero");
        if (message.SessionSecret.Length != LanAuthenticatedDatagram.SessionSecretBytes)
            throw new ProtocolException("Invalid LAN session secret length");
        if (message.MonitorCount == 0 || message.SelectedMonitorIndex >= message.MonitorCount)
            throw new ProtocolException("Invalid LAN monitor selection");
        if (message.UdpInputPort == 0) throw new ProtocolException("LAN UDP port is zero");
        return Encode(ControlMessageType.LanPairAck, message.SessionId, 36, payload =>
        {
            message.SessionSecret.CopyTo(payload);
            payload[32] = message.MonitorCount;
            payload[33] = message.SelectedMonitorIndex;
            BinaryPrimitives.WriteUInt16LittleEndian(payload[34..36], message.UdpInputPort);
        });
    }

    public static LanPairAckMessage DecodeLanPairAck(ReadOnlySpan<byte> frame)
    {
        var payload = Validate(frame, ControlMessageType.LanPairAck, 36);
        var sessionId = ReadSession(frame, "LAN_PAIR_ACK");
        var monitorCount = payload[32];
        var selectedMonitorIndex = payload[33];
        var udpPort = BinaryPrimitives.ReadUInt16LittleEndian(payload[34..36]);
        if (monitorCount == 0 || selectedMonitorIndex >= monitorCount || udpPort == 0)
            throw new ProtocolException("Invalid LAN pair metadata");
        return new LanPairAckMessage(
            sessionId,
            payload[0..32].ToArray(),
            monitorCount,
            selectedMonitorIndex,
            udpPort);
    }

    private static ulong ReadSession(ReadOnlySpan<byte> frame, string messageName)
    {
        var sessionId = BinaryPrimitives.ReadUInt64LittleEndian(frame[12..20]);
        if (sessionId == 0) throw new ProtocolException($"{messageName} session is zero");
        return sessionId;
    }

    public static ControlMessageType PeekType(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < ProtocolV1Codec.HeaderBytes) throw new ProtocolException("Control frame is truncated");
        if (BinaryPrimitives.ReadUInt32LittleEndian(frame[0..4]) != DeskInkConstants.ProtocolMagic)
        {
            throw new ProtocolException("Bad protocol magic");
        }
        return (ControlMessageType)frame[6];
    }

    public static byte[] EncodeForTests(
        ControlMessageType type,
        ulong sessionId,
        ReadOnlySpan<byte> payload)
    {
        var copy = payload.ToArray();
        return Encode(type, sessionId, copy.Length, target => copy.CopyTo(target));
    }

    private static byte[] Encode(
        ControlMessageType type,
        ulong sessionId,
        int payloadBytes,
        PayloadWriter writePayload)
    {
        var frameBytes = ProtocolV1Codec.HeaderBytes + payloadBytes;
        if (frameBytes > DeskInkConstants.MaximumControlFrameBytes)
        {
            throw new ProtocolException("Control frame exceeds limit");
        }
        var frame = new byte[frameBytes];
        var span = frame.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], DeskInkConstants.ProtocolMagic);
        span[4] = DeskInkConstants.ProtocolMajor;
        span[5] = DeskInkConstants.ProtocolMinor;
        span[6] = (byte)type;
        span[7] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..10], ProtocolV1Codec.HeaderBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..12], checked((ushort)frameBytes));
        BinaryPrimitives.WriteUInt64LittleEndian(span[12..20], sessionId);
        writePayload(span[ProtocolV1Codec.HeaderBytes..]);
        return frame;
    }

    private static ReadOnlySpan<byte> Validate(
        ReadOnlySpan<byte> frame,
        ControlMessageType expectedType,
        int expectedPayloadBytes)
    {
        var expectedFrameBytes = ProtocolV1Codec.HeaderBytes + expectedPayloadBytes;
        if (frame.Length != expectedFrameBytes) throw new ProtocolException("Control frame length mismatch");
        return ValidateHeader(frame, expectedType);
    }

    private static ReadOnlySpan<byte> ValidateVariablePayload(
        ReadOnlySpan<byte> frame,
        ControlMessageType expectedType,
        int minimumPayloadBytes)
    {
        var minimumFrameBytes = ProtocolV1Codec.HeaderBytes + minimumPayloadBytes;
        if (frame.Length < minimumFrameBytes || frame.Length > DeskInkConstants.MaximumControlFrameBytes)
            throw new ProtocolException("Control frame length mismatch");
        return ValidateHeader(frame, expectedType);
    }

    private static ReadOnlySpan<byte> ValidateHeader(
        ReadOnlySpan<byte> frame,
        ControlMessageType expectedType)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(frame[0..4]) != DeskInkConstants.ProtocolMagic)
        {
            throw new ProtocolException("Bad protocol magic");
        }
        if (frame[4] != DeskInkConstants.ProtocolMajor || frame[5] != DeskInkConstants.ProtocolMinor)
        {
            throw new ProtocolException("Unsupported protocol version");
        }
        if (frame[6] != (byte)expectedType) throw new ProtocolException("Unexpected control message type");
        if (frame[7] != 0) throw new ProtocolException("Unknown control flags");
        if (BinaryPrimitives.ReadUInt16LittleEndian(frame[8..10]) != ProtocolV1Codec.HeaderBytes)
        {
            throw new ProtocolException("Unexpected control header size");
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(frame[10..12]) != frame.Length)
        {
            throw new ProtocolException("Control header length mismatch");
        }
        return frame[ProtocolV1Codec.HeaderBytes..];
    }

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
