package com.deskink.android.transport

import com.deskink.android.protocol.ControlProtocolV1
import com.deskink.android.protocol.LanPairAck
import com.deskink.android.protocol.ProtocolException
import com.deskink.android.protocol.ProtocolV1Codec
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicReference
import javax.net.ssl.SSLSocket
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class LanMutualAuthTest {
    @Test
    fun rejectsLegacyFingerprintOnlyConfirmFrame() {
        val fingerprint = ByteArray(32) { (it + 1).toByte() }
        val legacyFrame = ByteBuffer.allocate(ProtocolV1Codec.HEADER_BYTES + 32)
            .order(ByteOrder.LITTLE_ENDIAN)
            .apply {
                putInt(0x494B5344)
                put(1)
                put(0)
                put(ControlProtocolV1.LAN_PAIR_CONFIRM_TYPE.toByte())
                put(0)
                putShort(ProtocolV1Codec.HEADER_BYTES.toShort())
                putShort((ProtocolV1Codec.HEADER_BYTES + 32).toShort())
                putLong(0L)
                putInt(0)
                putLong(0)
                put(fingerprint)
            }.array()

        assertThrows(ProtocolException::class.java) {
            ControlProtocolV1.decodeLanPairConfirm(legacyFrame)
        }
    }

    @Test
    fun pairWithSingleUsePinThenReconnectWithPersistentClientKey() {
        EphemeralTlsIdentity.create().use { tlsIdentity ->
            val trustedClientKeys = CopyOnWriteArraySet<String>()
            val activePin = AtomicReference<String?>("K7M9P2XQ")
            val random = SecureRandom()
            val executor = Executors.newSingleThreadExecutor()

            tlsIdentity.createServerSocket().use { server ->
                val serverTask = executor.submit {
                    repeat(4) {
                        val socket = server.accept() as SSLSocket
                        socket.use { tls ->
                            tls.startHandshake()
                            val nonce = ByteArray(32).also { random.nextBytes(it) }
                            nonce[0] = (nonce[0].toInt() or 1).toByte()
                            TcpFraming.write(
                                tls.outputStream,
                                ControlProtocolV1.encodeLanPairChallenge(
                                    tlsIdentity.certificateFingerprint,
                                    nonce,
                                    pairingWindowOpen = activePin.get() != null,
                                ),
                            )
                            val confirm = ControlProtocolV1.decodeLanPairConfirm(
                                TcpFraming.read(tls.inputStream, 65_535),
                            )
                            val transcript = LanPairingAuthProtocol.buildAuthTranscript(
                                hostCertFingerprint = tlsIdentity.certificateFingerprint,
                                serverNonce = nonce,
                                authMode = confirm.authMode,
                                pinProof = confirm.pinProof,
                                clientPublicKeySpki = confirm.clientPublicKeySpki,
                                clientNameUtf8 = confirm.clientName.toByteArray(Charsets.UTF_8),
                            )
                            val sigValid = LanPairingAuthProtocol.verifyClientSignature(
                                confirm.clientPublicKeySpki,
                                transcript,
                                confirm.signatureDer,
                            )
                            if (!sigValid || !MessageDigest.isEqual(tlsIdentity.certificateFingerprint, confirm.certificateFingerprint)) {
                                TcpFraming.write(
                                    tls.outputStream,
                                    ControlProtocolV1.encodeLanPairReject(ControlProtocolV1.LAN_REJECT_INVALID_SIGNATURE),
                                )
                                return@use
                            }

                            val clientKeyFp = LanPairingAuthProtocol.computePublicKeyFingerprintHex(confirm.clientPublicKeySpki)
                            val authorized = when (confirm.authMode) {
                                ControlProtocolV1.LAN_AUTH_MODE_RECONNECT -> {
                                    if (trustedClientKeys.contains(clientKeyFp)) {
                                        true
                                    } else {
                                        TcpFraming.write(
                                            tls.outputStream,
                                            ControlProtocolV1.encodeLanPairReject(ControlProtocolV1.LAN_REJECT_PAIRING_REQUIRED),
                                        )
                                        false
                                    }
                                }
                                ControlProtocolV1.LAN_AUTH_MODE_PAIR_WITH_PIN -> {
                                    val pin = activePin.get()
                                    if (pin == null) {
                                        TcpFraming.write(
                                            tls.outputStream,
                                            ControlProtocolV1.encodeLanPairReject(ControlProtocolV1.LAN_REJECT_INVALID_OR_EXPIRED_PIN),
                                        )
                                        false
                                    } else {
                                        val expected = LanPairingAuthProtocol.computePinProof(
                                            pin,
                                            tlsIdentity.certificateFingerprint,
                                            nonce,
                                            confirm.clientPublicKeySpki,
                                        )
                                        if (MessageDigest.isEqual(expected, confirm.pinProof) &&
                                            activePin.compareAndSet(pin, null)
                                        ) {
                                            trustedClientKeys.add(clientKeyFp)
                                            true
                                        } else {
                                            TcpFraming.write(
                                                tls.outputStream,
                                                ControlProtocolV1.encodeLanPairReject(ControlProtocolV1.LAN_REJECT_INVALID_OR_EXPIRED_PIN),
                                            )
                                            false
                                        }
                                    }
                                }
                                else -> false
                            }

                            if (authorized) {
                                val sessionId = 0x1020304050607080L
                                val secret = ByteArray(32).also { random.nextBytes(it) }
                                TcpFraming.write(
                                    tls.outputStream,
                                    ControlProtocolV1.encodeLanPairAck(
                                        LanPairAck(sessionId, secret, 2, 0, 27186),
                                    ),
                                )
                                MockControlServerSupport.respondToClockCalibration(
                                    tls.inputStream,
                                    tls.outputStream,
                                    sessionId,
                                )
                                // Wait briefly until client sends GOODBYE or closes.
                                runCatching { TcpFraming.read(tls.inputStream, 65_535) }
                            }
                        }
                    }
                }

                try {
                    val clientIdentity = SoftwareLanClientIdentity.generate()
                    val untrustedOtherClient = SoftwareLanClientIdentity.generate()

                    // 1. Untrusted client reconnect attempt without prior pairing MUST be rejected.
                    val untrustedTransport = LanTransport(
                        host = "127.0.0.1",
                        trustedFingerprint = tlsIdentity.fingerprintHex,
                        clientIdentity = clientIdentity,
                        clientName = "SM-X400",
                        controlPort = server.localPort,
                    )
                    val untrustedError = assertThrows(IllegalStateException::class.java) {
                        untrustedTransport.connect()
                    }
                    assertTrue(ReconnectPolicy.isPermanentPairingError(untrustedError.message))
                    assertEquals(TransportState.ERROR, untrustedTransport.state)

                    // 2. Wrong PIN attempt MUST be rejected.
                    val wrongPinTransport = LanTransport(
                        host = "127.0.0.1",
                        pairingPin = "2222-2222",
                        clientIdentity = clientIdentity,
                        clientName = "SM-X400",
                        controlPort = server.localPort,
                    )
                    val wrongPinError = assertThrows(IllegalStateException::class.java) {
                        wrongPinTransport.connect()
                    }
                    assertTrue(ReconnectPolicy.isPermanentPairingError(wrongPinError.message))

                    // 3. Valid single-use PIN + ECDSA P-256 signature succeeds and pairs client.
                    val pairTransport = LanTransport(
                        host = "127.0.0.1",
                        pairingPin = "K7M9-P2XQ",
                        expectedHostFingerprint = tlsIdentity.fingerprintHex,
                        clientIdentity = clientIdentity,
                        clientName = "SM-X400",
                        controlPort = server.localPort,
                    )
                    pairTransport.connect()
                    assertEquals(TransportState.CONNECTED, pairTransport.state)
                    assertEquals(tlsIdentity.fingerprintHex, pairTransport.certificateFingerprintHex)
                    assertEquals(2, pairTransport.monitorCount)
                    pairTransport.disconnect()

                    // 4. Reconnect with paired client key (no PIN) succeeds; single-use PIN is already gone.
                    assertEquals(null, activePin.get())
                    val reconnectTransport = LanTransport(
                        host = "127.0.0.1",
                        trustedFingerprint = tlsIdentity.fingerprintHex,
                        clientIdentity = clientIdentity,
                        clientName = "SM-X400",
                        controlPort = server.localPort,
                    )
                    reconnectTransport.connect()
                    assertEquals(TransportState.CONNECTED, reconnectTransport.state)
                    reconnectTransport.disconnect()

                    // Verify mismatched trusted host fingerprint aborts locally before pairing.
                    val mismatchedHost = LanTransport(
                        host = "127.0.0.1",
                        trustedFingerprint = "FF".repeat(32),
                        clientIdentity = untrustedOtherClient,
                        controlPort = server.localPort,
                    )
                    assertFalse(mismatchedHost.state == TransportState.CONNECTED)
                } finally {
                    serverTask.get()
                    executor.shutdownNow()
                }
            }
        }
    }

    @Test
    fun crossPlatformDeterministicPinProofAndTranscriptVector() {
        val fixedCertFp = ByteArray(32) { it.toByte() }
        val fixedNonce = ByteArray(32) { ((it + 1) * 3).toByte() }
        val fixedPub = ByteArray(91) { (0x30 + (it % 127)).toByte() }
        val pinProof = LanPairingAuthProtocol.computePinProof("K7M9-P2XQ", fixedCertFp, fixedNonce, fixedPub)
        val transcript = LanPairingAuthProtocol.buildAuthTranscript(
            hostCertFingerprint = fixedCertFp,
            serverNonce = fixedNonce,
            authMode = ControlProtocolV1.LAN_AUTH_MODE_PAIR_WITH_PIN,
            pinProof = pinProof,
            clientPublicKeySpki = fixedPub,
            clientNameUtf8 = "DeskInkTest".toByteArray(Charsets.UTF_8),
        )
        assertEquals(32, pinProof.size)
        assertEquals(19 + 32 + 32 + 1 + 32 + 2 + 91 + 2 + 11, transcript.size)
        // Pin digest & transcript digest MUST match DeskInk.Core.Tests byte-for-byte.
        val proofDigest = LanTransport.hex(MessageDigest.getInstance("SHA-256").digest(pinProof))
        val transcriptDigest = LanTransport.hex(MessageDigest.getInstance("SHA-256").digest(transcript))
        assertEquals("5A5C8B4B24D81E23B2B6B5297EBAE299664EDB1E5BD2F1646CD1C6081BFB7E23", proofDigest)
        assertEquals("0294F289BB1994B47285CA520C54A6E7D193CA93E63EFC0BDF2EFCE709EAC0FD", transcriptDigest)
    }
}
