import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// The release key lives outside the repository; pass -Pdeskpanel.signing=<signing.properties>.
val signing: Properties? = providers.gradleProperty("deskpanel.signing").orNull?.let { path ->
    Properties().apply { file(path).inputStream().use { load(it) } }
}

android {
    namespace = "local.deskpanel"
    compileSdk = 35

    defaultConfig {
        applicationId = "local.deskpanel"
        minSdk = 26
        // One sideloaded phone with Android 9: target exactly that behaviour.
        targetSdk = 28
        versionCode = 16
        versionName = "1.11.0"
    }

    signingConfigs {
        if (signing != null) {
            create("release") {
                storeFile = file(signing.getProperty("storeFile"))
                storePassword = signing.getProperty("storePassword")
                keyAlias = signing.getProperty("keyAlias")
                keyPassword = signing.getProperty("keyPassword")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("release")
            vcsInfo.include = false
        }
    }

    // No dependency report inside the APK.
    dependenciesInfo {
        includeInApk = false
        includeInBundle = false
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }

    sourceSets.getByName("main").assets.srcDir(layout.buildDirectory.dir("generated/ui"))

    lint {
        // The Play Store rule does not apply to a sideloaded app for one old phone.
        disable += setOf("ExpiredTargetSdkVersion", "OldTargetApi")
    }
}

// The panel UI is the same files as in the browser preview; icons.js is built here (see phone/BRIDGE.md).
val uiAssets = tasks.register("uiAssets") {
    val source = rootProject.file("../phone/ui")
    val icons = rootProject.file("../shared/icons/lucide.json")
    val license = rootProject.file("../shared/icons/LICENSE-lucide.txt")
    val output = layout.buildDirectory.dir("generated/ui")
    inputs.dir(source)
    inputs.files(icons, license)
    outputs.dir(output)
    doLast {
        val ui = output.get().dir("ui").asFile
        ui.deleteRecursively()
        source.copyRecursively(ui, overwrite = true)
        ui.resolve("icons.js").writeText("window.LUCIDE=" + icons.readText() + ";")
        license.copyTo(ui.resolve("LICENSE-lucide.txt"), overwrite = true)
    }
}
tasks.named("preBuild") { dependsOn(uiAssets) }

dependencies {
    implementation(project(":core"))
    // QR decoding only; the camera is used directly.
    implementation("com.google.zxing:core:3.5.3")
}
