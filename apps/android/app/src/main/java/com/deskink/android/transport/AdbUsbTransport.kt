package com.deskink.android.transport

import com.deskink.android.protocol.ControlProtocolV1
import java.io.BufferedOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.security.SecureRandom
import java.util.concurrent.atomic.AtomicLong

class AdbUsbTransport(
    private val host: String = "127.0.0.1",
    private val controlPort: Int = 27183,
    private val inputPort: Int = 27184,
) : InputTransport {
    // Strict lock hierarchy: lifecycleGate -> controlWriteGate (inputWriteGate is a leaf lock).
    // Never acquire lifecycleGate while holding controlWriteGate or inputWriteGate.
    private val lifecycleGate = Any()
    private val controlWriteGate = Any()
    private val inputWriteGate = Any()
    private val random = SecureRandom()
    private val connectionGeneration = AtomicLong(0)
    @Volatile private var controlSocket: Socket? = null
    @Volatile private var inputSocket: Socket? = null
    @Volatile private var controlOutput: OutputStream? = null
    @Volatile private var inputOutput: OutputStream? = null

    @Volatile
    override var state: TransportState = TransportState.DISCONNECTED
        private set

    @Volatile
    override var metrics: TransportMetrics = TransportMetrics()
        private set

    @Volatile
    override var lastError: String? = null
        private set

    @Volatile
    override var sessionId: Long = 0
        private set

    @Volatile
    override var monitorCount: Int = 0
        private set

    @Volatile
    override var selectedMonitorIndex: Int = 0
        private set

    @Volatile
    override var eventListener: TransportEventListener? = null

    override fun connect() {
        synchronized(lifecycleGate) {
            val generation = connectionGeneration.incrementAndGet()
            closeSockets()
            sessionId = 0
            monitorCount = 0
            state = TransportState.CONNECTING
            lastError = null
            var newControl: Socket? = null
            var newInput: Socket? = null
            try {
                newControl = openSocket(controlPort)
                val newControlInput = newControl.getInputStream()
                val newControlOutput = BufferedOutputStream(newControl.getOutputStream(), SOCKET_BUFFER_BYTES)
                TcpFraming.write(newControlOutput, ControlProtocolV1.encodeHello(random.nextLong()))
                val helloAck = ControlProtocolV1.decodeHelloAck(
                    TcpFraming.read(newControlInput, MAXIMUM_CONTROL_FRAME_BYTES),
                )
                val clock = ClockSynchronizer.calibrate(
                    newControlInput,
                    newControlOutput,
                    helloAck.sessionId,
                )

                newInput = openSocket(inputPort)
                val newInputOutput = BufferedOutputStream(newInput.getOutputStream(), SOCKET_BUFFER_BYTES)
                TcpFraming.write(
                    newInputOutput,
                    ControlProtocolV1.encodeInputBind(helloAck.sessionId, helloAck.inputBindToken),
                )

                newControl.soTimeout = HEARTBEAT_READ_TIMEOUT_MS
                controlSocket = newControl
                inputSocket = newInput
                controlOutput = newControlOutput
                inputOutput = newInputOutput
                sessionId = helloAck.sessionId
                monitorCount = helloAck.monitorCount
                selectedMonitorIndex = helloAck.selectedMonitorIndex
                metrics = metrics.copy(
                    controlRttUs = clock.roundTripUs,
                    clockUncertaintyUs = clock.uncertaintyUs,
                )
                state = TransportState.CONNECTED
                startControlWatchers(generation, helloAck.sessionId, newControlInput)
            } catch (failure: Exception) {
                runCatching { newInput?.close() }
                runCatching { newControl?.close() }
                closeSockets()
                lastError = ReconnectPolicy.friendlyErrorMessage(isUsb = true, failure)
                state = TransportState.ERROR
                throw failure
            }
        }
    }

    override fun disconnect() {
        synchronized(lifecycleGate) {
            connectionGeneration.incrementAndGet()
            val activeSession = sessionId
            if (state == TransportState.CONNECTED && activeSession != 0L) {
                runCatching {
                    synchronized(controlWriteGate) {
                        controlOutput?.let { out ->
                            TcpFraming.write(out, ControlProtocolV1.encodeGoodbye(activeSession))
                        }
                    }
                }
            }
            closeSockets()
            sessionId = 0
            monitorCount = 0
            state = TransportState.DISCONNECTED
        }
    }

    override fun sendInput(frame: ByteArray) {
        val generation = connectionGeneration.get()
        var writeFailure: Exception? = null
        synchronized(inputWriteGate) {
            if (connectionGeneration.get() != generation || state != TransportState.CONNECTED) {
                throw IllegalStateException("USB transport is disconnected")
            }
            inputSocket ?: throw IllegalStateException("USB transport is disconnected")
            val output = inputOutput ?: throw IllegalStateException("USB input stream is unavailable")
            try {
                TcpFraming.write(output, frame)
                metrics = metrics.copy(
                    inputFramesSent = metrics.inputFramesSent + 1,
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

    override fun sendControl(frame: ByteArray) {
        val generation = connectionGeneration.get()
        var writeFailure: Exception? = null
        synchronized(controlWriteGate) {
            if (connectionGeneration.get() != generation || state != TransportState.CONNECTED) {
                throw IllegalStateException("USB transport is disconnected")
            }
            controlSocket ?: throw IllegalStateException("USB transport is disconnected")
            val output = controlOutput ?: throw IllegalStateException("USB control stream is unavailable")
            try {
                TcpFraming.write(output, frame)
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
        }, "DeskInk-USB-ControlReader-$generation").apply {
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
        }, "DeskInk-USB-Heartbeat-$generation").apply {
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
            reason = ReconnectPolicy.friendlyErrorMessage(isUsb = true, failure)
            lastError = reason
            state = TransportState.ERROR
            closeSockets()
            shouldNotify = true
        }
        if (shouldNotify) {
            eventListener?.onConnectionLost(reason)
        }
    }

    private fun openSocket(port: Int): Socket = Socket().apply {
        tcpNoDelay = true
        keepAlive = true
        connect(InetSocketAddress(host, port), CONNECT_TIMEOUT_MS)
        soTimeout = HANDSHAKE_TIMEOUT_MS
    }

    private fun closeSockets() {
        runCatching { inputSocket?.close() }
        runCatching { controlSocket?.close() }
        inputSocket = null
        controlSocket = null
        inputOutput = null
        controlOutput = null
    }

    companion object {
        private const val CONNECT_TIMEOUT_MS = 3_000
        private const val HANDSHAKE_TIMEOUT_MS = 5_000
        private const val HEARTBEAT_INTERVAL_MS = 3_000L
        private const val HEARTBEAT_READ_TIMEOUT_MS = 9_500
        private const val MAXIMUM_CONTROL_FRAME_BYTES = 65_535
        private const val SOCKET_BUFFER_BYTES = 8_192
    }
}
