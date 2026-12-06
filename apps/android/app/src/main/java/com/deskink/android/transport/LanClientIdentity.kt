package com.deskink.android.transport

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import com.deskink.android.protocol.ControlProtocolV1
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.MessageDigest
import java.security.PrivateKey
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec
import java.util.Locale
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.PBEKeySpec

interface LanClientIdentity {
    val publicKeySpki: ByteArray
    val keyFingerprintHex: String
    fun sign(transcript: ByteArray): ByteArray
}

class SoftwareLanClientIdentity(
    private val privateKey: PrivateKey,
    publicKeySpki: ByteArray,
) : LanClientIdentity {
    override val publicKeySpki: ByteArray = publicKeySpki.copyOf()
    override val keyFingerprintHex: String = LanPairingAuthProtocol.computePublicKeyFingerprintHex(this.publicKeySpki)

    override fun sign(transcript: ByteArray): ByteArray {
        val signature = Signature.getInstance("SHA256withECDSA")
        signature.initSign(privateKey)
        signature.update(transcript)
        return signature.sign()
    }

    companion object {
        fun fromKeyPair(keyPair: KeyPair): SoftwareLanClientIdentity =
            SoftwareLanClientIdentity(keyPair.private, keyPair.public.encoded)

        fun generate(): SoftwareLanClientIdentity {
            val generator = KeyPairGenerator.getInstance("EC")
            generator.initialize(ECGenParameterSpec("secp256r1"))
            return fromKeyPair(generator.generateKeyPair())
        }
    }
}

object AndroidKeyStoreLanClientIdentity {
    private const val ANDROID_KEY_STORE = "AndroidKeyStore"
    private const val DEFAULT_KEY_ALIAS = "deskink_lan_client_ecdsa_p256_v1"

    fun loadOrCreate(alias: String = DEFAULT_KEY_ALIAS): LanClientIdentity {
        val keyStore = KeyStore.getInstance(ANDROID_KEY_STORE).apply { load(null) }
        val existing = keyStore.getEntry(alias, null) as? KeyStore.PrivateKeyEntry
        if (existing != null) {
            return SoftwareLanClientIdentity(
                privateKey = existing.privateKey,
                publicKeySpki = existing.certificate.publicKey.encoded,
            )
        }

        val generator = KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, ANDROID_KEY_STORE)
        val spec = KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
            .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
            .setDigests(KeyProperties.DIGEST_SHA256)
            .build()
        generator.initialize(spec)
        val keyPair = generator.generateKeyPair()
        return SoftwareLanClientIdentity(
            privateKey = keyPair.private,
            publicKeySpki = keyPair.public.encoded,
        )
    }
}

object LanPairingAuthProtocol {
    const val PIN_ALPHABET = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ"
    const val PIN_LENGTH = 8
    const val PIN_PBKDF2_ITERATIONS = 60_000
    const val PIN_PROOF_BYTES = 32
    const val SERVER_NONCE_BYTES = 32

    private val PIN_DOMAIN_BYTES = "DeskInk-LAN-Pair-PIN-v2".toByteArray(Charsets.US_ASCII)
    private val AUTH_DOMAIN_BYTES = "DeskInk-LAN-Auth-v2".toByteArray(Charsets.US_ASCII)

    fun tryNormalizePin(rawPin: String?): String? {
        if (rawPin.isNullOrBlank()) return null
        val builder = StringBuilder(PIN_LENGTH)
        for (ch in rawPin) {
            if (ch.isWhitespace() || ch == '-') continue
            val upper = ch.uppercaseChar()
            if (PIN_ALPHABET.indexOf(upper) < 0) return null
            builder.append(upper)
            if (builder.length > PIN_LENGTH) return null
        }
        return if (builder.length == PIN_LENGTH) builder.toString() else null
    }

    fun normalizePin(rawPin: String?): String =
        tryNormalizePin(rawPin)
            ?: throw IllegalArgumentException("PIN de pareamento deve ter 8 caracteres válidos (XXXX-XXXX)")

    fun formatPin(normalizedPin: String): String {
        val normalized = normalizePin(normalizedPin)
        return "${normalized.substring(0, 4)}-${normalized.substring(4, 8)}"
    }

    fun sanitizeClientName(name: String?): String {
        val cleaned = name.orEmpty()
            .trim()
            .filterNot { it.isISOControl() }
            .trim()
        if (cleaned.isEmpty()) return "Android Tablet"
        val bytes = cleaned.toByteArray(Charsets.UTF_8)
        if (bytes.size <= ControlProtocolV1.LAN_MAX_CLIENT_NAME_BYTES) return cleaned
        var length = ControlProtocolV1.LAN_MAX_CLIENT_NAME_BYTES
        while (length > 0 && (bytes[length - 1].toInt() and 0b1100_0000) == 0b1000_0000) {
            length--
        }
        if (length > 0 && (bytes[length - 1].toInt() and 0b1000_0000) != 0) {
            length--
        }
        return if (length > 0) String(bytes, 0, length, Charsets.UTF_8) else "Android Tablet"
    }

    fun computePinProof(
        normalizedPin: String,
        hostCertFingerprint: ByteArray,
        serverNonce: ByteArray,
        clientPublicKeySpki: ByteArray,
    ): ByteArray {
        val pin = normalizePin(normalizedPin)
        require(hostCertFingerprint.size == 32) { "Host certificate fingerprint must be SHA-256" }
        require(serverNonce.size == SERVER_NONCE_BYTES) { "Server nonce must be 32 bytes" }
        require(
            clientPublicKeySpki.size in
                ControlProtocolV1.LAN_MIN_CLIENT_PUBLIC_KEY_BYTES..ControlProtocolV1.LAN_MAX_CLIENT_PUBLIC_KEY_BYTES,
        ) { "Client public key SPKI length is outside limits" }

        val saltDigest = MessageDigest.getInstance("SHA-256")
        saltDigest.update(PIN_DOMAIN_BYTES)
        saltDigest.update(hostCertFingerprint)
        saltDigest.update(serverNonce)
        saltDigest.update(clientPublicKeySpki)
        val salt = saltDigest.digest()

        val pinChars = pin.toCharArray()
        val keySpec = PBEKeySpec(pinChars, salt, PIN_PBKDF2_ITERATIONS, PIN_PROOF_BYTES * 8)
        try {
            val factory = SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256")
            return factory.generateSecret(keySpec).encoded
        } finally {
            keySpec.clearPassword()
            pinChars.fill('\u0000')
            salt.fill(0)
        }
    }

    fun buildAuthTranscript(
        hostCertFingerprint: ByteArray,
        serverNonce: ByteArray,
        authMode: Int,
        pinProof: ByteArray,
        clientPublicKeySpki: ByteArray,
        clientNameUtf8: ByteArray,
    ): ByteArray {
        require(hostCertFingerprint.size == 32) { "Host certificate fingerprint must be SHA-256" }
        require(serverNonce.size == SERVER_NONCE_BYTES) { "Server nonce must be 32 bytes" }
        require(pinProof.size == PIN_PROOF_BYTES) { "PIN proof must be 32 bytes" }
        require(
            clientPublicKeySpki.size in
                ControlProtocolV1.LAN_MIN_CLIENT_PUBLIC_KEY_BYTES..ControlProtocolV1.LAN_MAX_CLIENT_PUBLIC_KEY_BYTES,
        ) { "Client public key SPKI length is outside limits" }
        require(clientNameUtf8.size <= ControlProtocolV1.LAN_MAX_CLIENT_NAME_BYTES) {
            "Client name UTF-8 length exceeds limit"
        }

        val totalBytes = AUTH_DOMAIN_BYTES.size +
            hostCertFingerprint.size +
            serverNonce.size +
            1 +
            pinProof.size +
            2 + clientPublicKeySpki.size +
            2 + clientNameUtf8.size
        return ByteBuffer.allocate(totalBytes).order(ByteOrder.LITTLE_ENDIAN).apply {
            put(AUTH_DOMAIN_BYTES)
            put(hostCertFingerprint)
            put(serverNonce)
            put(authMode.toByte())
            put(pinProof)
            putShort(clientPublicKeySpki.size.toShort())
            put(clientPublicKeySpki)
            putShort(clientNameUtf8.size.toShort())
            put(clientNameUtf8)
        }.array()
    }

    fun verifyClientSignature(
        clientPublicKeySpki: ByteArray,
        transcript: ByteArray,
        signatureDer: ByteArray,
    ): Boolean {
        if (clientPublicKeySpki.size !in
            ControlProtocolV1.LAN_MIN_CLIENT_PUBLIC_KEY_BYTES..ControlProtocolV1.LAN_MAX_CLIENT_PUBLIC_KEY_BYTES
        ) {
            return false
        }
        if (signatureDer.size !in
            ControlProtocolV1.LAN_MIN_SIGNATURE_BYTES..ControlProtocolV1.LAN_MAX_SIGNATURE_BYTES
        ) {
            return false
        }
        return runCatching {
            val publicKey = KeyFactory.getInstance("EC")
                .generatePublic(X509EncodedKeySpec(clientPublicKeySpki)) as? ECPublicKey
                ?: return false
            if (publicKey.params.order.bitLength() != 256) return false
            val verifier = Signature.getInstance("SHA256withECDSA")
            verifier.initVerify(publicKey)
            verifier.update(transcript)
            verifier.verify(signatureDer)
        }.getOrDefault(false)
    }

    fun computePublicKeyFingerprintHex(clientPublicKeySpki: ByteArray): String =
        LanTransport.hex(MessageDigest.getInstance("SHA-256").digest(clientPublicKeySpki))

    fun hexToBytes(hex: String): ByteArray {
        val normalized = hex.trim().uppercase(Locale.US)
        require(normalized.length % 2 == 0) { "Hex string must have even length" }
        return ByteArray(normalized.length / 2) { index ->
            normalized.substring(index * 2, index * 2 + 2).toInt(16).toByte()
        }
    }
}
