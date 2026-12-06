package com.deskink.android.protocol

import com.deskink.android.input.AspectAlignment
import com.deskink.android.input.AspectRatioMode
import com.deskink.android.input.DisplayMappingState
import com.deskink.android.input.MonitorRegion
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.CharacterCodingException
import java.nio.charset.CodingErrorAction

data class HelloAck(
    val sessionId: Long,
    val inputBindToken: ByteArray,
    val monitorCount: Int,
    val selectedMonitorIndex: Int,
)

data class LanPairChallenge(
    val certificateFingerprint: ByteArray,
    val serverNonce: ByteArray,
    val pairingWindowOpen: Boolean,
)

data class LanPairConfirm(
    val certificateFingerprint: ByteArray,
    val authMode: Int,
    val pinProof: ByteArray,
    val clientPublicKeySpki: ByteArray,
    val signatureDer: ByteArray,
    val clientName: String,
)

data class LanPairReject(
    val reasonCode: Int,
)

data class LanPairAck(
    val sessionId: Long,
    val sessionSecret: ByteArray,
    val monitorCount: Int,
    val selectedMonitorIndex: Int,
    val udpInputPort: Int,
)

data class Pong(
    val sessionId: Long,
    val clientTimeUs: Long,
    val hostReceiveTimeUs: Long,
    val hostSendTimeUs: Long,
)

object ControlProtocolV1 {
    const val HELLO_TYPE = 0x01
    const val HELLO_ACK_TYPE = 0x02
    const val INPUT_BIND_TYPE = 0x03
    const val PING_TYPE = 0x04
    const val PONG_TYPE = 0x05
    const val GOODBYE_TYPE = 0x06
    const val SET_CLOCK_SYNC_TYPE = 0x07
    const val SET_MOUSE_MODE_TYPE = 0x20
    const val SET_MONITOR_TYPE = 0x21
    const val SET_OVERLAY_TOOL_TYPE = 0x22
    const val OVERLAY_COMMAND_TYPE = 0x23
    const val SET_OVERLAY_MODE_TYPE = 0x24
    const val SET_OUTPUT_MODE_TYPE = 0x25
    const val EXECUTE_SHORTCUT_TYPE = 0x26
    const val SET_SURFACE_METRICS_TYPE = 0x27
    const val SET_MAPPING_CONFIG_TYPE = 0x28
    const val DISPLAY_MAPPING_STATE_TYPE = 0x29
    const val LAN_PAIR_CHALLENGE_TYPE = 0x30
    const val LAN_PAIR_CONFIRM_TYPE = 0x31
    const val LAN_PAIR_ACK_TYPE = 0x32
    const val LAN_PAIR_REJECT_TYPE = 0x33
    const val LAN_AUTH_MODE_RECONNECT = 0x00
    const val LAN_AUTH_MODE_PAIR_WITH_PIN = 0x01
    const val LAN_CHALLENGE_FLAG_PAIRING_OPEN = 0x01
    const val LAN_REJECT_PAIRING_REQUIRED = 1
    const val LAN_REJECT_INVALID_OR_EXPIRED_PIN = 2
    const val LAN_REJECT_RATE_LIMITED = 3
    const val LAN_REJECT_INVALID_SIGNATURE = 4
    const val LAN_REJECT_HOST_BUSY = 5
    const val LAN_SERVER_NONCE_BYTES = 32
    const val LAN_PIN_PROOF_BYTES = 32
    const val LAN_CHALLENGE_PAYLOAD_BYTES = 32 + LAN_SERVER_NONCE_BYTES + 1
    const val LAN_CONFIRM_FIXED_PAYLOAD_BYTES = 32 + 2 + LAN_PIN_PROOF_BYTES + 6
    const val LAN_MIN_CLIENT_PUBLIC_KEY_BYTES = 64
    const val LAN_MAX_CLIENT_PUBLIC_KEY_BYTES = 256
    const val LAN_MIN_SIGNATURE_BYTES = 64
    const val LAN_MAX_SIGNATURE_BYTES = 128
    const val LAN_MAX_CLIENT_NAME_BYTES = 64
    const val BIND_TOKEN_BYTES = 16
    const val MAXIMUM_SURFACE_DIMENSION = 32_768

    private const val MAGIC = 0x494B5344
    private const val MAJOR = 1
    private const val MINOR = 0

    fun encodeHello(clientNonce: Long): ByteArray = encode(
        messageType = HELLO_TYPE,
        sessionId = 0,
        payloadBytes = Long.SIZE_BYTES,
    ) { putLong(clientNonce) }

    fun decodeHelloAck(frame: ByteArray): HelloAck {
        val payload = validate(frame, HELLO_ACK_TYPE, BIND_TOKEN_BYTES + 2)
        val sessionId = ByteBuffer.wrap(frame, 12, Long.SIZE_BYTES)
            .order(ByteOrder.LITTLE_ENDIAN)
            .long
        if (sessionId == 0L) throw ProtocolException("HELLO_ACK session is zero")
        val monitorCount = payload[BIND_TOKEN_BYTES].toInt() and 0xff
        val selectedMonitorIndex = payload[BIND_TOKEN_BYTES + 1].toInt() and 0xff
        if (monitorCount == 0 || selectedMonitorIndex >= monitorCount) {
            throw ProtocolException("Invalid monitor selection in HELLO_ACK")
        }
        return HelloAck(
            sessionId,
            payload.copyOfRange(0, BIND_TOKEN_BYTES),
            monitorCount,
            selectedMonitorIndex,
        )
    }

    fun encodeInputBind(sessionId: Long, token: ByteArray): ByteArray {
        if (sessionId == 0L) throw ProtocolException("INPUT_BIND session is zero")
        if (token.size != BIND_TOKEN_BYTES) throw ProtocolException("Invalid bind token length")
        return encode(INPUT_BIND_TYPE, sessionId, BIND_TOKEN_BYTES) { put(token) }
    }

    fun encodePing(sessionId: Long, clientTimeUs: Long): ByteArray {
        if (sessionId == 0L) throw ProtocolException("PING session is zero")
        return encode(PING_TYPE, sessionId, Long.SIZE_BYTES) { putLong(clientTimeUs) }
    }

    fun decodePong(frame: ByteArray): Pong {
        val payload = validate(frame, PONG_TYPE, Long.SIZE_BYTES * 3)
        val sessionId = ByteBuffer.wrap(frame).order(ByteOrder.LITTLE_ENDIAN).getLong(12)
        if (sessionId == 0L) throw ProtocolException("PONG session is zero")
        val values = ByteBuffer.wrap(payload).order(ByteOrder.LITTLE_ENDIAN)
        return Pong(sessionId, values.long, values.long, values.long)
    }

    fun encodeSetClockSync(sessionId: Long, hostMinusClientUs: Long, uncertaintyUs: Long): ByteArray {
        if (sessionId == 0L) throw ProtocolException("SET_CLOCK_SYNC session is zero")
        if (uncertaintyUs !in 0..0xffff_ffffL) throw ProtocolException("Clock uncertainty is outside u32")
        return encode(SET_CLOCK_SYNC_TYPE, sessionId, 12) {
            putLong(hostMinusClientUs)
            putInt(uncertaintyUs.toInt())
        }
    }

    fun encodeSetMouseMode(sessionId: Long, penScrollEnabled: Boolean): ByteArray {
        if (sessionId == 0L) throw ProtocolException("SET_MOUSE_MODE session is zero")
        return encode(SET_MOUSE_MODE_TYPE, sessionId, 1) {
            put(if (penScrollEnabled) 1.toByte() else 0.toByte())
        }
    }

    fun encodeSetMonitor(sessionId: Long, monitorIndex: Int): ByteArray {
        if (sessionId == 0L) throw ProtocolException("SET_MONITOR session is zero")
        if (monitorIndex !in 0..255) throw ProtocolException("Monitor index is outside u8")
        return encode(SET_MONITOR_TYPE, sessionId, 1) { put(monitorIndex.toByte()) }
    }

    fun encodeSetOutputMode(sessionId: Long, outputMode: Int): ByteArray {
        if (sessionId == 0L) throw ProtocolException("SET_OUTPUT_MODE session is zero")
        if (outputMode !in 0..2) throw ProtocolException("Unknown output mode")
        return encode(SET_OUTPUT_MODE_TYPE, sessionId, 1) { put(outputMode.toByte()) }
    }

    fun encodeSetOverlayTool(sessionId: Long, tool: Int): ByteArray {
        if (sessionId == 0L) throw ProtocolException("SET_OVERLAY_TOOL session is zero")
        if (tool !in 0..2) throw ProtocolException("Unknown overlay tool")
        return encode(SET_OVERLAY_TOOL_TYPE, sessionId, 1) { put(tool.toByte()) }
    }

    fun encodeOverlayCommand(sessionId: Long, command: Int): ByteArray {
        if (sessionId == 0L) throw ProtocolException("OVERLAY_COMMAND session is zero")
        if (command !in 0..2) throw ProtocolException("Unknown overlay command")
        return encode(OVERLAY_COMMAND_TYPE, sessionId, 1) { put(command.toByte()) }
    }

    fun encodeSetOverlayMode(sessionId: Long, mode: Int): ByteArray {
        if (sessionId == 0L) throw ProtocolException("SET_OVERLAY_MODE session is zero")
        if (mode !in 0..2) throw ProtocolException("Unknown overlay mode")
        return encode(SET_OVERLAY_MODE_TYPE, sessionId, 1) { put(mode.toByte()) }
    }

    fun encodeExecuteShortcut(sessionId: Long, command: Int): ByteArray {
        if (sessionId == 0L) throw ProtocolException("EXECUTE_SHORTCUT session is zero")
        if (command !in 0..7) throw ProtocolException("Unknown shortcut command")
        return encode(EXECUTE_SHORTCUT_TYPE, sessionId, 1) { put(command.toByte()) }
    }

    fun encodeGoodbye(sessionId: Long): ByteArray {
        if (sessionId == 0L) throw ProtocolException("GOODBYE session is zero")
        return encode(GOODBYE_TYPE, sessionId, 0) {}
    }

    fun encodeSetSurfaceMetrics(sessionId: Long, widthPx: Int, heightPx: Int): ByteArray {
        if (sessionId == 0L) throw ProtocolException("SET_SURFACE_METRICS session is zero")
        if (widthPx !in 1..MAXIMUM_SURFACE_DIMENSION || heightPx !in 1..MAXIMUM_SURFACE_DIMENSION) {
            throw ProtocolException("Invalid tablet surface dimensions")
        }
        return encode(SET_SURFACE_METRICS_TYPE, sessionId, 8) {
            putInt(widthPx)
            putInt(heightPx)
        }
    }

    fun encodeSetMappingConfig(
        sessionId: Long,
        aspectMode: Int,
        alignment: Int,
        region: MonitorRegion,
    ): ByteArray {
        if (sessionId == 0L) throw ProtocolException("SET_MAPPING_CONFIG session is zero")
        if (aspectMode !in AspectRatioMode.STRETCH..AspectRatioMode.FIT_MONITOR) {
            throw ProtocolException("Unknown aspect ratio mode")
        }
        if (alignment !in AspectAlignment.CENTER..AspectAlignment.END) {
            throw ProtocolException("Unknown aspect alignment")
        }
        if (!region.isValid()) throw ProtocolException("Invalid monitor region")
        return encode(SET_MAPPING_CONFIG_TYPE, sessionId, 10) {
            put(aspectMode.toByte())
            put(alignment.toByte())
            putShort(region.leftBps.toShort())
            putShort(region.topBps.toShort())
            putShort(region.widthBps.toShort())
            putShort(region.heightBps.toShort())
        }
    }

    fun decodeDisplayMappingState(frame: ByteArray): DisplayMappingState {
        val payload = validate(frame, DISPLAY_MAPPING_STATE_TYPE, 20)
        val sessionId = ByteBuffer.wrap(frame).order(ByteOrder.LITTLE_ENDIAN).getLong(12)
        if (sessionId == 0L) throw ProtocolException("DISPLAY_MAPPING_STATE session is zero")
        val values = ByteBuffer.wrap(payload).order(ByteOrder.LITTLE_ENDIAN)
        val monitorIndex = values.get().toInt() and 0xff
        val aspectMode = values.get().toInt() and 0xff
        val alignment = values.get().toInt() and 0xff
        val reserved = values.get().toInt() and 0xff
        if (aspectMode !in AspectRatioMode.STRETCH..AspectRatioMode.FIT_MONITOR) {
            throw ProtocolException("Unknown aspect ratio mode: $aspectMode")
        }
        if (alignment !in AspectAlignment.CENTER..AspectAlignment.END) {
            throw ProtocolException("Unknown aspect alignment: $alignment")
        }
        if (reserved != 0) throw ProtocolException("Reserved byte in DISPLAY_MAPPING_STATE is non-zero")
        val width = values.int
        val height = values.int
        if (width !in 1..MAXIMUM_SURFACE_DIMENSION || height !in 1..MAXIMUM_SURFACE_DIMENSION) {
            throw ProtocolException("Invalid active monitor dimensions")
        }
        val region = MonitorRegion(
            leftBps = values.short.toInt() and 0xffff,
            topBps = values.short.toInt() and 0xffff,
            widthBps = values.short.toInt() and 0xffff,
            heightBps = values.short.toInt() and 0xffff,
        )
        if (!region.isValid()) throw ProtocolException("Invalid monitor region in DISPLAY_MAPPING_STATE")
        return DisplayMappingState(sessionId, monitorIndex, aspectMode, alignment, width, height, region)
    }

    fun peekType(frame: ByteArray): Int {
        if (frame.size < ProtocolV1Codec.HEADER_BYTES) throw ProtocolException("Control frame is truncated")
        val buffer = ByteBuffer.wrap(frame).order(ByteOrder.LITTLE_ENDIAN)
        if (buffer.int != MAGIC) throw ProtocolException("Bad protocol magic")
        return frame[6].toInt() and 0xff
    }

    fun encodeLanPairChallenge(
        certificateFingerprint: ByteArray,
        serverNonce: ByteArray,
        pairingWindowOpen: Boolean = false,
    ): ByteArray {
        if (certificateFingerprint.size != 32) {
            throw ProtocolException("LAN certificate fingerprint must be SHA-256")
        }
        if (serverNonce.size != LAN_SERVER_NONCE_BYTES || isAllZero(serverNonce)) {
            throw ProtocolException("LAN server nonce must be 32 non-zero bytes")
        }
        return encode(LAN_PAIR_CHALLENGE_TYPE, 0, LAN_CHALLENGE_PAYLOAD_BYTES) {
            put(certificateFingerprint)
            put(serverNonce)
            put(if (pairingWindowOpen) LAN_CHALLENGE_FLAG_PAIRING_OPEN.toByte() else 0.toByte())
        }
    }

    fun decodeLanPairChallenge(frame: ByteArray): LanPairChallenge {
        val payload = validate(frame, LAN_PAIR_CHALLENGE_TYPE, LAN_CHALLENGE_PAYLOAD_BYTES)
        if (ByteBuffer.wrap(frame).order(ByteOrder.LITTLE_ENDIAN).getLong(12) != 0L) {
            throw ProtocolException("LAN_PAIR_CHALLENGE session must be zero")
        }
        val serverNonce = payload.copyOfRange(32, 64)
        if (isAllZero(serverNonce)) {
            throw ProtocolException("LAN server nonce is all zero")
        }
        val flags = payload[64].toInt() and 0xff
        if ((flags and LAN_CHALLENGE_FLAG_PAIRING_OPEN.inv()) != 0) {
            throw ProtocolException("Unknown LAN challenge flags")
        }
        return LanPairChallenge(
            certificateFingerprint = payload.copyOfRange(0, 32),
            serverNonce = serverNonce,
            pairingWindowOpen = (flags and LAN_CHALLENGE_FLAG_PAIRING_OPEN) != 0,
        )
    }

    fun encodeLanPairConfirm(confirm: LanPairConfirm): ByteArray {
        if (confirm.certificateFingerprint.size != 32) {
            throw ProtocolException("LAN certificate fingerprint must be SHA-256")
        }
        if (confirm.authMode != LAN_AUTH_MODE_RECONNECT && confirm.authMode != LAN_AUTH_MODE_PAIR_WITH_PIN) {
            throw ProtocolException("Unknown LAN authentication mode")
        }
        if (confirm.pinProof.size != LAN_PIN_PROOF_BYTES) {
            throw ProtocolException("LAN PIN proof must be 32 bytes")
        }
        if (confirm.authMode == LAN_AUTH_MODE_RECONNECT && !isAllZero(confirm.pinProof)) {
            throw ProtocolException("LAN reconnect PIN proof must be zero")
        }
        if (confirm.clientPublicKeySpki.size !in LAN_MIN_CLIENT_PUBLIC_KEY_BYTES..LAN_MAX_CLIENT_PUBLIC_KEY_BYTES) {
            throw ProtocolException("LAN client public key length is outside limits")
        }
        if (confirm.signatureDer.size !in LAN_MIN_SIGNATURE_BYTES..LAN_MAX_SIGNATURE_BYTES) {
            throw ProtocolException("LAN client signature length is outside limits")
        }
        val clientNameBytes = confirm.clientName.toByteArray(Charsets.UTF_8)
        if (clientNameBytes.size > LAN_MAX_CLIENT_NAME_BYTES) {
            throw ProtocolException("LAN client name exceeds 64 UTF-8 bytes")
        }
        val payloadBytes = LAN_CONFIRM_FIXED_PAYLOAD_BYTES +
            confirm.clientPublicKeySpki.size +
            confirm.signatureDer.size +
            clientNameBytes.size
        return encode(LAN_PAIR_CONFIRM_TYPE, 0, payloadBytes) {
            put(confirm.certificateFingerprint)
            put(confirm.authMode.toByte())
            put(0.toByte())
            put(confirm.pinProof)
            putShort(confirm.clientPublicKeySpki.size.toShort())
            putShort(confirm.signatureDer.size.toShort())
            putShort(clientNameBytes.size.toShort())
            put(confirm.clientPublicKeySpki)
            put(confirm.signatureDer)
            put(clientNameBytes)
        }
    }

    fun decodeLanPairConfirm(frame: ByteArray): LanPairConfirm {
        val payload = validateVariablePayload(frame, LAN_PAIR_CONFIRM_TYPE, LAN_CONFIRM_FIXED_PAYLOAD_BYTES)
        if (ByteBuffer.wrap(frame).order(ByteOrder.LITTLE_ENDIAN).getLong(12) != 0L) {
            throw ProtocolException("LAN_PAIR_CONFIRM session must be zero")
        }
        val authMode = payload[32].toInt() and 0xff
        if (authMode != LAN_AUTH_MODE_RECONNECT && authMode != LAN_AUTH_MODE_PAIR_WITH_PIN) {
            throw ProtocolException("Unknown LAN authentication mode: $authMode")
        }
        if (payload[33].toInt() != 0) {
            throw ProtocolException("Reserved byte in LAN_PAIR_CONFIRM is non-zero")
        }
        val pinProof = payload.copyOfRange(34, 66)
        if (authMode == LAN_AUTH_MODE_RECONNECT && !isAllZero(pinProof)) {
            throw ProtocolException("LAN reconnect PIN proof must be zero")
        }
        val lengths = ByteBuffer.wrap(payload, 66, 6).order(ByteOrder.LITTLE_ENDIAN)
        val publicKeyLength = lengths.short.toInt() and 0xffff
        val signatureLength = lengths.short.toInt() and 0xffff
        val clientNameLength = lengths.short.toInt() and 0xffff
        if (publicKeyLength !in LAN_MIN_CLIENT_PUBLIC_KEY_BYTES..LAN_MAX_CLIENT_PUBLIC_KEY_BYTES) {
            throw ProtocolException("LAN client public key length is outside limits")
        }
        if (signatureLength !in LAN_MIN_SIGNATURE_BYTES..LAN_MAX_SIGNATURE_BYTES) {
            throw ProtocolException("LAN client signature length is outside limits")
        }
        if (clientNameLength > LAN_MAX_CLIENT_NAME_BYTES) {
            throw ProtocolException("LAN client name length is outside limits")
        }
        val expectedPayloadBytes = LAN_CONFIRM_FIXED_PAYLOAD_BYTES + publicKeyLength + signatureLength + clientNameLength
        if (payload.size != expectedPayloadBytes) {
            throw ProtocolException("LAN_PAIR_CONFIRM payload length mismatch")
        }
        var offset = LAN_CONFIRM_FIXED_PAYLOAD_BYTES
        val publicKeySpki = payload.copyOfRange(offset, offset + publicKeyLength)
        offset += publicKeyLength
        val signatureDer = payload.copyOfRange(offset, offset + signatureLength)
        offset += signatureLength
        val clientName = try {
            Charsets.UTF_8.newDecoder()
                .onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT)
                .decode(ByteBuffer.wrap(payload, offset, clientNameLength))
                .toString()
        } catch (exception: CharacterCodingException) {
            throw ProtocolException("LAN client name is not valid UTF-8: ${exception.message}")
        }
        return LanPairConfirm(
            certificateFingerprint = payload.copyOfRange(0, 32),
            authMode = authMode,
            pinProof = pinProof,
            clientPublicKeySpki = publicKeySpki,
            signatureDer = signatureDer,
            clientName = clientName,
        )
    }

    fun encodeLanPairReject(reasonCode: Int): ByteArray {
        if (reasonCode !in LAN_REJECT_PAIRING_REQUIRED..LAN_REJECT_HOST_BUSY) {
            throw ProtocolException("Unknown LAN pair reject reason: $reasonCode")
        }
        return encode(LAN_PAIR_REJECT_TYPE, 0, 2) {
            put(reasonCode.toByte())
            put(0.toByte())
        }
    }

    fun decodeLanPairReject(frame: ByteArray): LanPairReject {
        val payload = validate(frame, LAN_PAIR_REJECT_TYPE, 2)
        if (ByteBuffer.wrap(frame).order(ByteOrder.LITTLE_ENDIAN).getLong(12) != 0L) {
            throw ProtocolException("LAN_PAIR_REJECT session must be zero")
        }
        val reasonCode = payload[0].toInt() and 0xff
        if (reasonCode !in LAN_REJECT_PAIRING_REQUIRED..LAN_REJECT_HOST_BUSY) {
            throw ProtocolException("Unknown LAN pair reject reason: $reasonCode")
        }
        if (payload[1].toInt() != 0) {
            throw ProtocolException("Reserved byte in LAN_PAIR_REJECT is non-zero")
        }
        return LanPairReject(reasonCode)
    }

    fun encodeLanPairAck(ack: LanPairAck): ByteArray {
        if (ack.sessionId == 0L) throw ProtocolException("LAN_PAIR_ACK session is zero")
        if (ack.sessionSecret.size != 32) throw ProtocolException("Invalid LAN session secret length")
        if (ack.monitorCount !in 1..255 || ack.selectedMonitorIndex !in 0 until ack.monitorCount || ack.udpInputPort !in 1..65535) {
            throw ProtocolException("Invalid LAN pair metadata")
        }
        return encode(LAN_PAIR_ACK_TYPE, ack.sessionId, 36) {
            put(ack.sessionSecret)
            put(ack.monitorCount.toByte())
            put(ack.selectedMonitorIndex.toByte())
            putShort(ack.udpInputPort.toShort())
        }
    }

    fun decodeLanPairAck(frame: ByteArray): LanPairAck {
        val payload = validate(frame, LAN_PAIR_ACK_TYPE, 36)
        val sessionId = ByteBuffer.wrap(frame).order(ByteOrder.LITTLE_ENDIAN).getLong(12)
        if (sessionId == 0L) throw ProtocolException("LAN_PAIR_ACK session is zero")
        val monitorCount = payload[32].toInt() and 0xff
        val selectedMonitorIndex = payload[33].toInt() and 0xff
        val udpPort = ByteBuffer.wrap(payload, 34, 2).order(ByteOrder.LITTLE_ENDIAN).short.toInt() and 0xffff
        if (monitorCount == 0 || selectedMonitorIndex >= monitorCount || udpPort == 0) {
            throw ProtocolException("Invalid LAN pair metadata")
        }
        return LanPairAck(
            sessionId,
            payload.copyOfRange(0, 32),
            monitorCount,
            selectedMonitorIndex,
            udpPort,
        )
    }

    private fun encode(
        messageType: Int,
        sessionId: Long,
        payloadBytes: Int,
        writePayload: ByteBuffer.() -> Unit,
    ): ByteArray {
        val frameBytes = ProtocolV1Codec.HEADER_BYTES + payloadBytes
        val buffer = ByteBuffer.allocate(frameBytes).order(ByteOrder.LITTLE_ENDIAN)
        buffer.putInt(MAGIC)
        buffer.put(MAJOR.toByte())
        buffer.put(MINOR.toByte())
        buffer.put(messageType.toByte())
        buffer.put(0.toByte())
        buffer.putShort(ProtocolV1Codec.HEADER_BYTES.toShort())
        buffer.putShort(frameBytes.toShort())
        buffer.putLong(sessionId)
        buffer.putInt(0)
        buffer.putLong(0)
        buffer.writePayload()
        return buffer.array()
    }

    private fun validate(frame: ByteArray, messageType: Int, payloadBytes: Int): ByteArray {
        val expectedBytes = ProtocolV1Codec.HEADER_BYTES + payloadBytes
        if (frame.size != expectedBytes) throw ProtocolException("Control frame length mismatch")
        return validateHeader(frame, messageType)
    }

    private fun validateVariablePayload(frame: ByteArray, messageType: Int, minimumPayloadBytes: Int): ByteArray {
        val minimumBytes = ProtocolV1Codec.HEADER_BYTES + minimumPayloadBytes
        if (frame.size < minimumBytes || frame.size > 65_535) {
            throw ProtocolException("Control frame length mismatch")
        }
        return validateHeader(frame, messageType)
    }

    private fun validateHeader(frame: ByteArray, messageType: Int): ByteArray {
        val buffer = ByteBuffer.wrap(frame).order(ByteOrder.LITTLE_ENDIAN)
        if (buffer.int != MAGIC) throw ProtocolException("Bad protocol magic")
        val major = buffer.get().toInt() and 0xff
        val minor = buffer.get().toInt() and 0xff
        if (major != MAJOR || minor != MINOR) throw ProtocolException("Unsupported protocol version")
        if (buffer.get().toInt() and 0xff != messageType) throw ProtocolException("Unexpected control type")
        if (buffer.get().toInt() != 0) throw ProtocolException("Unknown control flags")
        if (buffer.short.toInt() and 0xffff != ProtocolV1Codec.HEADER_BYTES) {
            throw ProtocolException("Unexpected control header size")
        }
        if (buffer.short.toInt() and 0xffff != frame.size) {
            throw ProtocolException("Control header length mismatch")
        }
        return frame.copyOfRange(ProtocolV1Codec.HEADER_BYTES, frame.size)
    }

    private fun isAllZero(bytes: ByteArray): Boolean {
        var accumulator = 0
        for (value in bytes) {
            accumulator = accumulator or (value.toInt() and 0xff)
        }
        return accumulator == 0
    }
}
