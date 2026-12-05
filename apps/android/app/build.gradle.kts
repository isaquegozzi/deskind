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

val releaseKeystorePath = (project.findProperty("deskinkKeystorePath") as String?)
    ?: System.getenv("DESKINK_KEYSTORE_PATH")
val releaseKeystorePassword = (project.findProperty("deskinkKeystorePassword") as String?)
    ?: System.getenv("DESKINK_KEYSTORE_PASSWORD")
val releaseKeyAlias = (project.findProperty("deskinkKeyAlias") as String?)
    ?: System.getenv("DESKINK_KEY_ALIAS")
val releaseKeyPassword = (project.findProperty("deskinkKeyPassword") as String?)
    ?: System.getenv("DESKINK_KEY_PASSWORD")
val hasReleaseSigning = !releaseKeystorePath.isNullOrBlank() &&
    file(releaseKeystorePath).isFile &&
    !releaseKeystorePassword.isNullOrBlank() &&
    !releaseKeyAlias.isNullOrBlank() &&
    !releaseKeyPassword.isNullOrBlank()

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
            signingConfig = if (hasReleaseSigning) {
                signingConfigs.getByName("release")
            } else {
                signingConfigs.getByName("debug")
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
