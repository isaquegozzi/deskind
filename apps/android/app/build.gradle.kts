plugins {
    id("com.android.application")
}

val deskinkVersionName = (project.findProperty("deskinkVersion") as String?)
    ?.trim()
    ?.takeIf { it.isNotEmpty() }
    ?: "1.0.0"
val deskinkVersionCode = (project.findProperty("deskinkVersionCode") as String?)
    ?.trim()
    ?.toIntOrNull()
    ?: 10000

val releaseKeystorePath = providers.gradleProperty("deskinkKeystorePath")
    .orElse(providers.environmentVariable("DESKINK_KEYSTORE_PATH"))
    .orNull
val releaseKeystorePassword = providers.gradleProperty("deskinkKeystorePassword")
    .orElse(providers.environmentVariable("DESKINK_KEYSTORE_PASSWORD"))
    .orNull
val releaseKeyAlias = providers.gradleProperty("deskinkKeyAlias")
    .orElse(providers.environmentVariable("DESKINK_KEY_ALIAS"))
    .orNull
val releaseKeyPassword = providers.gradleProperty("deskinkKeyPassword")
    .orElse(providers.environmentVariable("DESKINK_KEY_PASSWORD"))
    .orNull

val missingReleaseSigningReasons = buildList {
    if (releaseKeystorePath.isNullOrBlank()) {
        add("DESKINK_KEYSTORE_PATH")
    } else if (!file(releaseKeystorePath).isFile) {
        add("DESKINK_KEYSTORE_PATH (file not found)")
    }
    if (releaseKeystorePassword.isNullOrBlank()) add("DESKINK_KEYSTORE_PASSWORD")
    if (releaseKeyAlias.isNullOrBlank()) add("DESKINK_KEY_ALIAS")
    if (releaseKeyPassword.isNullOrBlank()) add("DESKINK_KEY_PASSWORD")
}
val hasReleaseSigning = missingReleaseSigningReasons.isEmpty()

android {
    namespace = "com.deskink.android"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.deskink.android"
        minSdk = 26
        targetSdk = 36
        versionCode = deskinkVersionCode
        versionName = deskinkVersionName

        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }

    signingConfigs {
        if (hasReleaseSigning) {
            create("release") {
                storeFile = file(releaseKeystorePath!!)
                storePassword = releaseKeystorePassword
                keyAlias = releaseKeyAlias
                keyPassword = releaseKeyPassword
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            // Fail closed: never fall back to the debug signing key for release builds.
            signingConfig = if (hasReleaseSigning) {
                signingConfigs.getByName("release")
            } else {
                null
            }
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro",
            )
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    testOptions {
        unitTests.isReturnDefaultValues = true
    }

    sourceSets.getByName("test").resources.directories.add(
        rootProject.layout.projectDirectory.dir("../../protocol/test-vectors").asFile.absolutePath,
    )
}

dependencies {
    testImplementation("junit:junit:4.13.2")
}

val verifyReleaseSigningConfig = tasks.register("verifyReleaseSigningConfig") {
    val signingConfigured = hasReleaseSigning
    val missingDetails = missingReleaseSigningReasons
    doLast {
        if (!signingConfigured) {
            throw GradleException(
                "Release signing is required (fail-closed): refusing to build or sign a release APK " +
                    "without dedicated release credentials (never falling back to the debug key). " +
                    "Set DESKINK_KEYSTORE_PATH, DESKINK_KEYSTORE_PASSWORD, DESKINK_KEY_ALIAS, and " +
                    "DESKINK_KEY_PASSWORD (or -PdeskinkKeystore* Gradle properties). " +
                    "Missing/invalid: ${missingDetails.joinToString(", ")}",
            )
        }
    }
}

tasks.matching { task ->
    task.name == "assembleRelease" ||
        task.name == "bundleRelease" ||
        task.name == "packageRelease" ||
        task.name == "validateSigningRelease" ||
        task.name == "signReleaseBundle"
}.configureEach {
    dependsOn(verifyReleaseSigningConfig)
}
