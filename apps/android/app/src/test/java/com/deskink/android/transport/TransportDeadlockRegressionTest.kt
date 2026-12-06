package com.deskink.android.transport

import com.deskink.android.protocol.ControlProtocolV1
import com.deskink.android.protocol.LanPairAck
import java.lang.management.ManagementFactory
import java.net.ServerSocket
import java.security.SecureRandom
import java.util.concurrent.CyclicBarrier
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLSocket
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class TransportDeadlockRegressionTest {
    @Test(timeout = 30_000)
    fun adbUsbTransportSendControlErrorAndDisconnectNeverDeadlock() {
        val serverExecutor = Executors.newCachedThreadPool()
        val racerExecutor = Executors.newFixedThreadPool(3)
        val random = SecureRandom()

        ServerSocket(0).use { controlServer ->
            ServerSocket(0).use { inputServer ->
                try {
                    repeat(40) { round ->
                        val sessionId = (round + 1).toLong() shl 16
                        val bindToken = ByteArray(ControlProtocolV1.BIND_TOKEN_BYTES).also { random.nextBytes(it) }
                        val serverFuture = serverExecutor.submit {
                            val controlSock = controlServer.accept()
                            controlSock.use { c ->
                                val hello = TcpFraming.read(c.getInputStream(), 65_535)
                                check(ControlProtocolV1.peekType(hello) == ControlProtocolV1.HELLO_TYPE)
                                TcpFraming.write(
                                    c.getOutputStream(),
                                    MockControlServerSupport.encodeHelloAck(sessionId, bindToken),
                                )
                                MockControlServerSupport.respondToClockCalibration(
                                    c.getInputStream(),
                                    c.getOutputStream(),
                                    sessionId,
                                )
                                val inputSock = inputServer.accept()
                                inputSock.use { i ->
                                    val bind = TcpFraming.read(i.getInputStream(), 65_535)
                                    check(ControlProtocolV1.peekType(bind) == ControlProtocolV1.INPUT_BIND_TYPE)
                                    // Abruptly reset/close sockets to force write failures during the race.
                                    runCatching { c.setSoLinger(true, 0) }
                                    runCatching { i.setSoLinger(true, 0) }
                                }
                            }
                        }

                        val transport = AdbUsbTransport(
                            host = "127.0.0.1",
                            controlPort = controlServer.localPort,
                            inputPort = inputServer.localPort,
                        )
                        transport.connect()
                        assertEquals(TransportState.CONNECTED, transport.state)
                        // Wait until server closes its side so client writes trigger broken pipe / reset.
                        serverFuture.get(5, TimeUnit.SECONDS)

                        val barrier = CyclicBarrier(3)
                        val controlFrame = ControlProtocolV1.encodePing(sessionId, 1234L)
                        val inputFrame = ByteArray(64) { 0x5A }

                        val t1 = racerExecutor.submit {
                            barrier.await(5, TimeUnit.SECONDS)
                            repeat(12) {
                                runCatching { transport.sendControl(controlFrame) }
                            }
                        }
                        val t2 = racerExecutor.submit {
                            barrier.await(5, TimeUnit.SECONDS)
                            repeat(12) {
                                runCatching { transport.sendInput(inputFrame) }
                            }
                        }
                        val t3 = racerExecutor.submit {
                            barrier.await(5, TimeUnit.SECONDS)
                            transport.disconnect()
                        }

                        t1.get(5, TimeUnit.SECONDS)
                        t2.get(5, TimeUnit.SECONDS)
                        t3.get(5, TimeUnit.SECONDS)
                        assertNull(
                            "Detected JVM thread deadlock in AdbUsbTransport on round $round",
                            ManagementFactory.getThreadMXBean().findDeadlockedThreads(),
                        )
                    }
                } finally {
                    racerExecutor.shutdownNow()
                    serverExecutor.shutdownNow()
                }
            }
        }
    }

    @Test(timeout = 45_000)
    fun lanTransportSendControlErrorAndDisconnectNeverDeadlock() {
        val serverExecutor = Executors.newCachedThreadPool()
        val racerExecutor = Executors.newFixedThreadPool(3)
        val random = SecureRandom()
        val clientIdentity = SoftwareLanClientIdentity.generate()

        EphemeralTlsIdentity.create().use { tlsIdentity ->
            tlsIdentity.createServerSocket().use { tlsServer ->
                try {
                    repeat(25) { round ->
                        val sessionId = (round + 100).toLong() shl 16
                        val secret = ByteArray(32).also { random.nextBytes(it) }
                        val serverFuture = serverExecutor.submit {
                            val tls = tlsServer.accept() as SSLSocket
                            tls.use { socket ->
                                socket.startHandshake()
                                val nonce = ByteArray(32).also { random.nextBytes(it) }
                                nonce[0] = (nonce[0].toInt() or 1).toByte()
                                TcpFraming.write(
                                    socket.outputStream,
                                    ControlProtocolV1.encodeLanPairChallenge(
                                        tlsIdentity.certificateFingerprint,
                                        nonce,
                                        pairingWindowOpen = false,
                                    ),
                                )
                                val confirm = ControlProtocolV1.decodeLanPairConfirm(
                                    TcpFraming.read(socket.inputStream, 65_535),
                                )
                                check(confirm.authMode == ControlProtocolV1.LAN_AUTH_MODE_RECONNECT)
                                TcpFraming.write(
                                    socket.outputStream,
                                    ControlProtocolV1.encodeLanPairAck(
                                        LanPairAck(sessionId, secret, 1, 0, 27186),
                                    ),
                                )
                                MockControlServerSupport.respondToClockCalibration(
                                    socket.inputStream,
                                    socket.outputStream,
                                    sessionId,
                                )
                                runCatching { socket.setSoLinger(true, 0) }
                            }
                        }

                        val transport = LanTransport(
                            host = "127.0.0.1",
                            trustedFingerprint = tlsIdentity.fingerprintHex,
                            clientIdentity = clientIdentity,
                            clientName = "DeadlockTest",
                            controlPort = tlsServer.localPort,
                        )
                        transport.connect()
                        assertEquals(TransportState.CONNECTED, transport.state)
                        serverFuture.get(5, TimeUnit.SECONDS)

                        val barrier = CyclicBarrier(3)
                        val controlFrame = ControlProtocolV1.encodePing(sessionId, 5678L)
                        val inputFrame = ByteArray(64) { 0x3C }

                        val t1 = racerExecutor.submit {
                            barrier.await(5, TimeUnit.SECONDS)
                            repeat(12) {
                                runCatching { transport.sendControl(controlFrame) }
                            }
                        }
                        val t2 = racerExecutor.submit {
                            barrier.await(5, TimeUnit.SECONDS)
                            repeat(12) {
                                runCatching { transport.sendInput(inputFrame) }
                            }
                        }
                        val t3 = racerExecutor.submit {
                            barrier.await(5, TimeUnit.SECONDS)
                            transport.disconnect()
                        }

                        t1.get(5, TimeUnit.SECONDS)
                        t2.get(5, TimeUnit.SECONDS)
                        t3.get(5, TimeUnit.SECONDS)
                        assertNull(
                            "Detected JVM thread deadlock in LanTransport on round $round",
                            ManagementFactory.getThreadMXBean().findDeadlockedThreads(),
                        )
                    }
                } finally {
                    racerExecutor.shutdownNow()
                    serverExecutor.shutdownNow()
                }
            }
        }
    }
}
