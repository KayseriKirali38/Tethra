plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}

android {
    namespace = "app.tethra"
    compileSdk {
        version = release(37) { minorApiLevel = 1 }
    }

    defaultConfig {
        applicationId = "app.tethra"
        minSdk = 26
        targetSdk = 36
        versionCode = System.getenv("TETHRA_VERSION_CODE")?.toIntOrNull() ?: 1
        versionName = System.getenv("TETHRA_VERSION") ?: "0.1.0"
    }

    // Release key comes from the environment (GitHub Actions secrets). Never committed.
    val releaseKeystore = System.getenv("TETHRA_KEYSTORE")?.let { file(it) }?.takeIf { it.exists() }
    signingConfigs {
        if (releaseKeystore != null) {
            create("release") {
                storeFile = releaseKeystore
                storePassword = System.getenv("TETHRA_KEYSTORE_PASSWORD")
                keyAlias = System.getenv("TETHRA_KEY_ALIAS")
                keyPassword = System.getenv("TETHRA_KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"))
            // Signed with the release key in CI; locally falls back to the debug key so the APK installs.
            signingConfig = signingConfigs.findByName("release") ?: signingConfigs.getByName("debug")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures { compose = true }

    // Only the languages we ship.
    androidResources { localeFilters += listOf("en", "tr") }
}

dependencies {
    val bom = platform("androidx.compose:compose-bom:2026.12.00")
    implementation(bom)
    implementation("androidx.activity:activity-compose:1.13.0")
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-core")
}
