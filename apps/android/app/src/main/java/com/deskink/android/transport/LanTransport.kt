package com.deskink.android.transport

import com.deskink.android.protocol.ControlProtocolV1
import com.deskink.android.protocol.LanPairConfirm
import com.deskink.android.protocol.ProtocolException
import java.io.InputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.Socket
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import java.util.concurrent.atomic.AtomicLong
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

class LanTransport(
    private val host: String,
    pairingPin: String? = null,
    trustedFingerprint: String? = null,
    expectedHostFingerprint: String? = null,
    private val clientIdentity: LanClientIdentity = SoftwareLanClientIdentity.generate(),
    private val clientName: String = "Android Tablet",
    private val controlPort: Int = 27185,
) : InputTransport {
    // Strict lock hierarchy: lifecycleGate -> controlWriteGate (inputWriteGate is a leaf lock).
    // Never acquire lifecycleGate while holding controlWriteGate or inputWriteGate.
    private val lifecycleGate = Any()
    private val controlWriteGate = Any()
    private val inputWriteGate = Any()
    private val connectionGeneration = AtomicLong(0)
    private val rawPairingPin = pairingPin?.trim().orEmpty()
    private val trustedFingerprint = trustedFingerprint?.trim()?.uppercase()?.takeIf { it.isNotEmpty() }
    private val expectedHostFingerprint = expectedHostFingerprint?.trim()?.uppercase()?.takeIf { it.isNotEmpty() }
    @Volatile private var controlSocket: SSLSocket? = null
    @Volatile private var inputSocket: DatagramSocket? = null
    @Volatile private var sessionSecret: ByteArray? = null

    @Volatile override var state = TransportState.DISCONNECTED
        private set
    @Volatile override var metrics = TransportMetrics()
        private set
    @Volatile override var lastError: String? = null
        private set
    @Volatile override var sessionId: Long = 0
        private set
    @Volatile override var monitorCount: Int = 0
        private set
    @Volatile override var selectedMonitorIndex: Int = 0
        private set
    @Volatile var certificateFingerprintHex: String? = null
        private set
    @Volatile override var eventListener: TransportEventListener? = null

    override fun connect() {
        synchronized(lifecycleGate) {
            val generation = connectionGeneration.incrementAndGet()
            disconnectLocked()
            require(host.isNotBlank()) { "Digite o IP do PC" }
            val normalizedPin = if (rawPairingPin.isNotEmpty()) {
                LanPairingAuthProtocol.normalizePin(rawPairingPin)
            } else {
                null
            }
            require(
                normalizedPin != null ||
                    trustedFingerprint?.matches(FINGERPRINT_PATTERN) == true,
            ) { "Digite o PIN de pareamento exibido no PC ou reconecte a um PC já pareado" }
            if (expectedHostFingerprint != null) {
                require(expectedHostFingerprint.matches(FINGERPRINT_PATTERN)) {
                    "Fingerprint esperado do PC é inválido"
                }
            }

            state = TransportState.CONNECTING
            lastError = null
            var rawSocket: Socket? = null
            var tls: SSLSocket? = null
            var udp: DatagramSocket? = null
            try {
                rawSocket = Socket().apply {
                    tcpNoDelay = true
                    keepAlive = true
                    connect(InetSocketAddress(host, controlPort), CONNECT_TIMEOUT_MS)
                }
                val trust = CapturingTrustManager()
                val context = SSLContext.getInstance("TLS").apply {
                    init(null, arrayOf(trust), SecureRandom())
                }
                tls = context.socketFactory.createSocket(
                    rawSocket,
                    host,
                    controlPort,
                    true,
                ) as SSLSocket
                tls.soTimeout = HANDSHAKE_TIMEOUT_MS
                tls.enabledProtocols = tls.supportedProtocols.filter {
                    it == "TLSv1.3" || it == "TLSv1.2"
                }.toTypedArray()
                tls.startHandshake()

                val certificateFingerprint = MessageDigest.getInstance("SHA-256")
                    .digest((tls.session.peerCertificates.first() as X509Certificate).encoded)
                val challenge = ControlProtocolV1.decodeLanPairChallenge(
                    TcpFraming.read(tls.inputStream, MAXIMUM_CONTROL_FRAME_BYTES),
                )
                check(MessageDigest.isEqual(certificateFingerprint, challenge.certificateFingerprint)) {
                    "Fingerprint TLS não corresponde ao desafio do host"
                }

                if (normalizedPin == null) {
                    val expectedTrustedBytes = LanPairingAuthProtocol.hexToBytes(trustedFingerprint!!)
                    check(MessageDigest.isEqual(certificateFingerprint, expectedTrustedBytes)) {
                        "Identidade do PC mudou; gere um novo PIN no PC"
                    }
                } else if (expectedHostFingerprint != null) {
                    val discoveredBytes = LanPairingAuthProtocol.hexToBytes(expectedHostFingerprint)
                    check(MessageDigest.isEqual(certificateFingerprint, discoveredBytes)) {
                        "Identidade do PC não corresponde à descoberta; confira o ID no PC"
                    }
                }

                val authMode = if (normalizedPin != null) {
                    ControlProtocolV1.LAN_AUTH_MODE_PAIR_WITH_PIN
                } else {
                    ControlProtocolV1.LAN_AUTH_MODE_RECONNECT
                }
                val clientPublicKeySpki = clientIdentity.publicKeySpki
                val sanitizedName = LanPairingAuthProtocol.sanitizeClientName(clientName)
                val pinProof = if (normalizedPin != null) {
                    LanPairingAuthProtocol.computePinProof(
                        normalizedPin = normalizedPin,
                        hostCertFingerprint = certificateFingerprint,
                        serverNonce = challenge.serverNonce,
                        clientPublicKeySpki = clientPublicKeySpki,
                    )
                } else {
                    ByteArray(ControlProtocolV1.LAN_PIN_PROOF_BYTES)
                }
                val transcript = LanPairingAuthProtocol.buildAuthTranscript(
                    hostCertFingerprint = certificateFingerprint,
                    serverNonce = challenge.serverNonce,
                    authMode = authMode,
                    pinProof = pinProof,
                    clientPublicKeySpki = clientPublicKeySpki,
                    clientNameUtf8 = sanitizedName.toByteArray(Charsets.UTF_8),
                )
                val signatureDer = clientIdentity.sign(transcript)
                val confirmFrame = ControlProtocolV1.encodeLanPairConfirm(
                    LanPairConfirm(
                        certificateFingerprint = certificateFingerprint,
                        authMode = authMode,
                        pinProof = pinProof,
                        clientPublicKeySpki = clientPublicKeySpki,
                        signatureDer = signatureDer,
                        clientName = sanitizedName,
                    ),
                )
                pinProof.fill(0)

                TcpFraming.write(tls.outputStream, confirmFrame)

                val responseFrame = TcpFraming.read(tls.inputStream, MAXIMUM_CONTROL_FRAME_BYTES)
                val ack = when (ControlProtocolV1.peekType(responseFrame)) {
                    ControlProtocolV1.LAN_PAIR_REJECT_TYPE -> {
                        val reject = ControlProtocolV1.decodeLanPairReject(responseFrame)
                        throw IllegalStateException(describeRejectReason(reject.reasonCode))
                    }
                    ControlProtocolV1.LAN_PAIR_ACK_TYPE -> ControlProtocolV1.decodeLanPairAck(responseFrame)
                    else -> throw ProtocolException("Resposta inesperada durante autenticação LAN")
                }

                val clock = ClockSynchronizer.calibrate(
                    tls.inputStream,
                    tls.outputStream,
                    ack.sessionId,
                )
                udp = DatagramSocket().apply {
                    connect(InetSocketAddress(host, ack.udpInputPort))
                }
                tls.soTimeout = HEARTBEAT_READ_TIMEOUT_MS
                controlSocket = tls
                inputSocket = udp
                sessionSecret = ack.sessionSecret
                sessionId = ack.sessionId
                monitorCount = ack.monitorCount
                selectedMonitorIndex = ack.selectedMonitorIndex
                certificateFingerprintHex = hex(certificateFingerprint)
                metrics = metrics.copy(
                    controlRttUs = clock.roundTripUs,
                    clockUncertaintyUs = clock.uncertaintyUs,
                )
                state = TransportState.CONNECTED
                startControlWatchers(generation, ack.sessionId, tls.inputStream)
            } catch (failure: Exception) {
                runCatching { udp?.close() }
                runCatching { tls?.close() }
                runCatching { rawSocket?.close() }
                disconnectLocked()
                lastError = ReconnectPolicy.friendlyErrorMessage(isUsb = false, failure)
                state = TransportState.ERROR
                throw failure
            }
        }
    }

    override fun disconnect() = synchronized(lifecycleGate) {
        connectionGeneration.incrementAndGet()
        val activeSession = sessionId
        if (state == TransportState.CONNECTED && activeSession != 0L) {
            runCatching {
                synchronized(controlWriteGate) {
                    controlSocket?.outputStream?.let { out ->
                        TcpFraming.write(out, ControlProtocolV1.encodeGoodbye(activeSession))
                    }
                }
            }
        }
        disconnectLocked()
        state = TransportState.DISCONNECTED
    }

    override fun sendInput(frame: ByteArray) {
        val generation = connectionGeneration.get()
        var writeFailure: Exception? = null
        synchronized(inputWriteGate) {
            if (connectionGeneration.get() != generation || state != TransportState.CONNECTED) {
                throw IllegalStateException("LAN transport is disconnected")
            }
            val udp = inputSocket ?: throw IllegalStateException("LAN transport is disconnected")
            val secret = sessionSecret ?: throw IllegalStateException("LAN session secret is unavailable")
            try {
                val authenticated = LanAuthenticatedDatagram.encode(frame, secret)
                udp.send(DatagramPacket(authenticated, authenticated.size))
                metrics = metrics.copy(
                    inputFramesSent = metrics.inputFramesSent + 1,
                    bytesSent = metrics.bytesSent + authenticated.size,
                )
            } catch (failure: Exception) {
                writeFailure = failure
            }
        }
        writeFailure?.let { failure ->
            handleRuntimeFailure(generation, failure)
            throw failure
        }
    }

    override fun sendControl(frame: ByteArray) {
        val generation = connectionGeneration.get()
        var writeFailure: Exception? = null
        synchronized(controlWriteGate) {
            if (connectionGeneration.get() != generation || state != TransportState.CONNECTED) {
                throw IllegalStateException("LAN transport is disconnected")
            }
            val tls = controlSocket ?: throw IllegalStateException("LAN transport is disconnected")
            try {
                TcpFraming.write(tls.outputStream, frame)
                metrics = metrics.copy(
                    controlFramesSent = metrics.controlFramesSent + 1,
                    bytesSent = metrics.bytesSent + frame.size,
                )
            } catch (failure: Exception) {
                writeFailure = failure
            }
        }
        writeFailure?.let { failure ->
            handleRuntimeFailure(generation, failure)
            throw failure
        }
    }

    private fun startControlWatchers(
        generation: Long,
        activeSessionId: Long,
        controlInput: InputStream,
    ) {
        Thread({
            try {
                while (connectionGeneration.get() == generation && state == TransportState.CONNECTED) {
                    val frame = TcpFraming.read(controlInput, MAXIMUM_CONTROL_FRAME_BYTES)
                    when (ControlProtocolV1.peekType(frame)) {
                        ControlProtocolV1.PONG_TYPE -> {
                            val pong = ControlProtocolV1.decodePong(frame)
                            if (pong.sessionId == activeSessionId) {
                                val nowUs = System.nanoTime() / 1_000L
                                val hostProcessingUs =
                                    (pong.hostSendTimeUs - pong.hostReceiveTimeUs).coerceAtLeast(0)
                                val rttUs = (nowUs - pong.clientTimeUs - hostProcessingUs).coerceAtLeast(0)
                                metrics = metrics.copy(controlRttUs = rttUs)
                            }
                        }
                        ControlProtocolV1.DISPLAY_MAPPING_STATE_TYPE -> {
                            val mapping = ControlProtocolV1.decodeDisplayMappingState(frame)
                            if (mapping.sessionId == activeSessionId) {
                                selectedMonitorIndex = mapping.monitorIndex
                                eventListener?.onDisplayMappingState(mapping)
                            }
                        }
                    }
                }
            } catch (failure: Exception) {
                if (connectionGeneration.get() == generation) {
                    handleRuntimeFailure(generation, failure)
                }
            }
        }, "DeskInk-LAN-ControlReader-$generation").apply {
            isDaemon = true
            start()
        }

        Thread({
            try {
                while (connectionGeneration.get() == generation && state == TransportState.CONNECTED) {
                    Thread.sleep(HEARTBEAT_INTERVAL_MS)
                    if (connectionGeneration.get() != generation || state != TransportState.CONNECTED) break
                    sendControl(ControlProtocolV1.encodePing(activeSessionId, System.nanoTime() / 1_000L))
                }
            } catch (_: InterruptedException) {
                // Expected shutdown.
            } catch (_: Exception) {
                // Failure already propagated by sendControl/reader.
            }
        }, "DeskInk-LAN-Heartbeat-$generation").apply {
            isDaemon = true
            start()
        }
    }

    private fun handleRuntimeFailure(generation: Long, failure: Exception) {
        var shouldNotify = false
        var reason = ""
        synchronized(lifecycleGate) {
            if (connectionGeneration.get() != generation || state != TransportState.CONNECTED) return
            connectionGeneration.incrementAndGet()
            reason = ReconnectPolicy.friendlyErrorMessage(isUsb = false, failure)
            lastError = reason
            state = TransportState.ERROR
            disconnectLocked()
            shouldNotify = true
        }
        if (shouldNotify) {
            eventListener?.onConnectionLost(reason)
        }
    }

    private fun disconnectLocked() {
        runCatching { inputSocket?.close() }
        runCatching { controlSocket?.close() }
        sessionSecret?.fill(0)
        inputSocket = null
        controlSocket = null
        sessionSecret = null
        sessionId = 0
        monitorCount = 0
        certificateFingerprintHex = null
    }

    private class CapturingTrustManager : X509TrustManager {
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            require(!chain.isNullOrEmpty()) { "Host TLS não apresentou certificado" }
        }
        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }

    companion object {
        private val FINGERPRINT_PATTERN = Regex("[0-9A-F]{64}")
        private const val CONNECT_TIMEOUT_MS = 5_000
        private const val HANDSHAKE_TIMEOUT_MS = 8_000
        private const val HEARTBEAT_INTERVAL_MS = 3_000L
        private const val HEARTBEAT_READ_TIMEOUT_MS = 9_500
        private const val MAXIMUM_CONTROL_FRAME_BYTES = 65_535

        internal fun describeRejectReason(reasonCode: Int): String = when (reasonCode) {
            ControlProtocolV1.LAN_REJECT_PAIRING_REQUIRED ->
                "Dispositivo não pareado neste PC; gere um PIN no PC e digite-o aqui"
            ControlProtocolV1.LAN_REJECT_INVALID_OR_EXPIRED_PIN ->
                "PIN inválido ou expirado; gere um novo PIN no PC"
            ControlProtocolV1.LAN_REJECT_RATE_LIMITED ->
                "Muitas tentativas de PIN incorretas; gere um novo PIN no PC"
            ControlProtocolV1.LAN_REJECT_INVALID_SIGNATURE ->
                "Falha na assinatura criptográfica do dispositivo"
            ControlProtocolV1.LAN_REJECT_HOST_BUSY ->
                "Outro dispositivo já está conectado na LAN deste PC"
            else -> "Autenticação LAN rejeitada pelo PC (código $reasonCode)"
        }

        internal fun comparisonCode(fingerprint: ByteArray): String {
            val value = hex(fingerprint).take(8)
            return "${value.substring(0, 4)}-${value.substring(4, 8)}"
        }

        internal fun hex(bytes: ByteArray): String =
            bytes.joinToString("") { "%02X".format(it.toInt() and 0xff) }
    }
}
