package com.deskink.android.transport

import com.deskink.android.protocol.ControlProtocolV1
import com.deskink.android.protocol.ProtocolV1Codec
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.file.Files
import java.security.KeyStore
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket

internal class EphemeralTlsIdentity(
    val sslContext: SSLContext,
    val certificateFingerprint: ByteArray,
    private val keystoreFile: File,
) : AutoCloseable {
    val fingerprintHex: String = LanTransport.hex(certificateFingerprint)

    fun createServerSocket(): SSLServerSocket {
        val server = sslContext.serverSocketFactory.createServerSocket(0) as SSLServerSocket
        server.enabledProtocols = server.supportedProtocols.filter {
            it == "TLSv1.3" || it == "TLSv1.2"
        }.toTypedArray()
        return server
    }

    override fun close() {
        runCatching { keystoreFile.delete() }
    }

    companion object {
        fun create(): EphemeralTlsIdentity {
            val keystoreFile = Files.createTempFile("deskink-test-tls-", ".p12").toFile()
            keystoreFile.delete()
            val password = "deskink-test-ephemeral"
            val javaHome = File(System.getProperty("java.home") ?: ".")
            val keytoolUnix = File(javaHome, "bin/keytool")
            val keytoolWin = File(javaHome, "bin/keytool.exe")
            val keytool = when {
                keytoolUnix.isFile -> keytoolUnix.absolutePath
                keytoolWin.isFile -> keytoolWin.absolutePath
                else -> "keytool"
            }

            val process = ProcessBuilder(
                keytool,
                "-genkeypair",
                "-alias", "deskink",
                "-keyalg", "EC",
                "-groupname", "secp256r1",
                "-sigalg", "SHA256withECDSA",
                "-dname", "CN=DeskInk LAN Pairing",
                "-validity", "1",
                "-keystore", keystoreFile.absolutePath,
                "-storetype", "PKCS12",
                "-storepass", password,
                "-keypass", password,
            ).redirectErrorStream(true).start()
            val output = process.inputStream.bufferedReader().readText()
            val exitCode = process.waitFor()
            check(exitCode == 0 && keystoreFile.isFile) {
                "keytool failed (exit=$exitCode): $output"
            }

            val passwordChars = password.toCharArray()
            val keyStore = KeyStore.getInstance("PKCS12").apply {
                keystoreFile.inputStream().use { load(it, passwordChars) }
            }
            val cert = keyStore.getCertificate("deskink") as X509Certificate
            val fingerprint = MessageDigest.getInstance("SHA-256").digest(cert.encoded)
            val kmf = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply {
                init(keyStore, passwordChars)
            }
            val sslContext = SSLContext.getInstance("TLS").apply {
                init(kmf.keyManagers, null, SecureRandom())
            }
            return EphemeralTlsIdentity(sslContext, fingerprint, keystoreFile)
        }
    }
}

internal object MockControlServerSupport {
    private const val MAGIC = 0x494B5344

    fun encodeHelloAck(
        sessionId: Long,
        bindToken: ByteArray,
        monitorCount: Int = 1,
        selectedMonitorIndex: Int = 0,
    ): ByteArray {
        val payload = ByteArray(ControlProtocolV1.BIND_TOKEN_BYTES + 2)
        bindToken.copyInto(payload, 0)
        payload[ControlProtocolV1.BIND_TOKEN_BYTES] = monitorCount.toByte()
        payload[ControlProtocolV1.BIND_TOKEN_BYTES + 1] = selectedMonitorIndex.toByte()
        return frame(ControlProtocolV1.HELLO_ACK_TYPE, sessionId, payload)
    }

    fun respondToClockCalibration(input: InputStream, output: OutputStream, sessionId: Long) {
        repeat(8) {
            val ping = TcpFraming.read(input, 65_535)
            check(ControlProtocolV1.peekType(ping) == ControlProtocolV1.PING_TYPE) {
                "Expected PING during clock calibration"
            }
            val clientTimeUs = ByteBuffer.wrap(ping, ProtocolV1Codec.HEADER_BYTES, 8)
                .order(ByteOrder.LITTLE_ENDIAN)
                .long
            val hostTimeUs = System.nanoTime() / 1_000L
            val pongPayload = ByteBuffer.allocate(24).order(ByteOrder.LITTLE_ENDIAN)
                .putLong(clientTimeUs)
                .putLong(hostTimeUs)
                .putLong(hostTimeUs + 1)
                .array()
            TcpFraming.write(output, frame(ControlProtocolV1.PONG_TYPE, sessionId, pongPayload))
        }
        val clockSync = TcpFraming.read(input, 65_535)
        check(ControlProtocolV1.peekType(clockSync) == ControlProtocolV1.SET_CLOCK_SYNC_TYPE) {
            "Expected SET_CLOCK_SYNC after clock calibration"
        }
    }

    private fun frame(type: Int, sessionId: Long, payload: ByteArray): ByteArray {
        val size = ProtocolV1Codec.HEADER_BYTES + payload.size
        return ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN).apply {
            putInt(MAGIC)
            put(1)
            put(0)
            put(type.toByte())
            put(0)
            putShort(ProtocolV1Codec.HEADER_BYTES.toShort())
            putShort(size.toShort())
            putLong(sessionId)
            putInt(0)
            putLong(0)
            put(payload)
        }.array()
    }
}
