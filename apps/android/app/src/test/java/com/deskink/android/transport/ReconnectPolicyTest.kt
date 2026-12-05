package com.deskink.android.transport

import java.io.EOFException
import java.net.ConnectException
import java.net.SocketTimeoutException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ReconnectPolicyTest {
    @Test
    fun exponentialBackoffCapsAtMaximumAndResetsCleanly() {
        val policy = ReconnectPolicy(initialDelayMs = 1_000L, maxDelayMs = 10_000L)
        assertEquals(1_000L, policy.nextDelayMs())
        assertEquals(2_000L, policy.nextDelayMs())
        assertEquals(4_000L, policy.nextDelayMs())
        assertEquals(8_000L, policy.nextDelayMs())
        assertEquals(10_000L, policy.nextDelayMs())
        assertEquals(10_000L, policy.nextDelayMs())
        assertEquals(6, policy.attemptCount)

        policy.reset()
        assertEquals(0, policy.attemptCount)
        assertEquals(1_000L, policy.nextDelayMs())
    }

    @Test
    fun distinguishesPermanentPairingErrorsFromTransientDrops() {
        assertTrue(ReconnectPolicy.isPermanentPairingError("Código de pareamento não confere"))
        assertTrue(ReconnectPolicy.isPermanentPairingError("Identidade do PC mudou; confira um novo código"))
        assertTrue(ReconnectPolicy.isPermanentPairingError("Digite o IP do PC"))
        assertFalse(ReconnectPolicy.isPermanentPairingError("Conexão encerrada pelo PC"))
        assertFalse(ReconnectPolicy.isPermanentPairingError("Tempo esgotado na LAN"))
        assertFalse(ReconnectPolicy.isPermanentPairingError(null))
    }

    @Test
    fun formatsFriendlyPortugueseMessagesForCommonSocketFailures() {
        assertTrue(
            ReconnectPolicy.friendlyErrorMessage(isUsb = true, ConnectException("ECONNREFUSED"))
                .contains("Preparar USB"),
        )
        assertTrue(
            ReconnectPolicy.friendlyErrorMessage(isUsb = false, SocketTimeoutException("timed out"))
                .contains("Firewall"),
        )
        assertEquals(
            "Conexão encerrada pelo PC",
            ReconnectPolicy.friendlyErrorMessage(isUsb = true, EOFException()),
        )
    }
}
