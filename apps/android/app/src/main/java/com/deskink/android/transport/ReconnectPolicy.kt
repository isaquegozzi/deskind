package com.deskink.android.transport

import java.io.EOFException
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import javax.net.ssl.SSLException

class ReconnectPolicy(
    private val initialDelayMs: Long = 1_000L,
    private val maxDelayMs: Long = 10_000L,
) {
    init {
        require(initialDelayMs > 0) { "initialDelayMs must be positive" }
        require(maxDelayMs >= initialDelayMs) { "maxDelayMs must be >= initialDelayMs" }
    }

    var attemptCount: Int = 0
        private set

    fun nextDelayMs(): Long {
        val shift = attemptCount.coerceAtMost(10)
        val multiplier = 1L shl shift
        attemptCount += 1
        val candidate = if (initialDelayMs > Long.MAX_VALUE / multiplier) {
            maxDelayMs
        } else {
            initialDelayMs * multiplier
        }
        return candidate.coerceAtMost(maxDelayMs)
    }

    fun reset() {
        attemptCount = 0
    }

    companion object {
        fun isPermanentPairingError(message: String?): Boolean {
            if (message.isNullOrBlank()) return false
            val normalized = message.lowercase()
            return normalized.contains("código de pareamento") ||
                normalized.contains("pin de pareamento") ||
                normalized.contains("pin inválido") ||
                normalized.contains("dispositivo não pareado") ||
                normalized.contains("muitas tentativas") ||
                normalized.contains("assinatura criptográfica") ||
                normalized.contains("identidade do pc") ||
                normalized.contains("digite o ip do pc") ||
                normalized.contains("fingerprint tls")
        }

        fun friendlyErrorMessage(isUsb: Boolean, failure: Throwable): String {
            val raw = failure.message?.takeIf { it.isNotBlank() }
            if (failure is IllegalArgumentException || failure is IllegalStateException) {
                return raw ?: failure.javaClass.simpleName
            }
            return when (failure) {
                is ConnectException -> if (isUsb) {
                    "Host USB não respondeu (abra o DeskInk no PC e clique em Preparar USB)"
                } else {
                    "PC não acessível na LAN (confira IP, app aberto e Firewall)"
                }
                is SocketTimeoutException -> if (isUsb) {
                    "Tempo esgotado no canal USB (verifique o cabo e o DeskInk no PC)"
                } else {
                    "Tempo esgotado na LAN (verifique o Wi-Fi e o Firewall do PC)"
                }
                is UnknownHostException, is NoRouteToHostException ->
                    "Endereço de rede inacessível; confirme o IPv4 do PC"
                is SSLException ->
                    "Falha na sessão TLS da LAN (${raw ?: "reconecte ou confira o código"})"
                is EOFException -> "Conexão encerrada pelo PC"
                else -> raw ?: failure.javaClass.simpleName
            }
        }
    }
}
