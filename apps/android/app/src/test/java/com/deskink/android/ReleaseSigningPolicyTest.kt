package com.deskink.android

import java.io.File
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ReleaseSigningPolicyTest {
    @Test
    fun androidBuildScriptFailsClosedOnMissingReleaseSigningAndNeverUsesDebugKey() {
        val appBuildFile = locateFile("apps/android/app/build.gradle.kts", "build.gradle.kts")
        val content = appBuildFile.readText()

        assertFalse(
            "Release build type must NEVER fall back to signingConfigs.getByName(\"debug\")",
            content.contains("signingConfigs.getByName(\"debug\")"),
        )
        assertTrue(
            "build.gradle.kts must define verifyReleaseSigningConfig task",
            content.contains("verifyReleaseSigningConfig"),
        )
        assertTrue(
            "build.gradle.kts must wire assembleRelease to verifyReleaseSigningConfig",
            content.contains("assembleRelease") && content.contains("dependsOn(verifyReleaseSigningConfig)"),
        )
        assertTrue(
            "build.gradle.kts must wire bundleRelease and packageRelease to verifyReleaseSigningConfig",
            content.contains("bundleRelease") && content.contains("packageRelease"),
        )
    }

    @Test
    fun releaseWorkflowFailsClosedWhenAndroidSigningSecretsAreMissing() {
        val releaseWorkflow = locateFile(".github/workflows/release.yml", "../../../.github/workflows/release.yml")
        val content = releaseWorkflow.readText()

        assertFalse(
            "Release workflow must not fall back to sideload-debug-key",
            content.contains("sideload-debug-key"),
        )
        assertTrue(
            "Release workflow must validate all four Android signing secrets",
            content.contains("ANDROID_KEYSTORE_BASE64") &&
                content.contains("ANDROID_KEYSTORE_PASSWORD") &&
                content.contains("ANDROID_KEY_ALIAS") &&
                content.contains("ANDROID_KEY_PASSWORD") &&
                content.contains("fail-closed"),
        )
    }

    private fun locateFile(repoRelativePath: String, fallbackRelativePath: String): File {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").absoluteFile
        while (dir != null) {
            val candidate = File(dir, repoRelativePath)
            if (candidate.isFile) return candidate
            dir = dir.parentFile
        }
        val fallback = File(fallbackRelativePath).absoluteFile
        check(fallback.isFile) { "Unable to locate $repoRelativePath from ${System.getProperty("user.dir")}" }
        return fallback
    }
}
