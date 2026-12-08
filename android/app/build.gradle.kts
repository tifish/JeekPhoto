import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.kotlin.serialization)
    alias(libs.plugins.openapi.generator)
}

kotlin {
    jvmToolchain(21)
}

// The API client is generated from the server's contract (api/openapi.json at the repo root),
// so the two sides cannot drift: an incompatible server change fails this build.
val openApiOutput = layout.buildDirectory.dir("generated/openapi")
openApiGenerate {
    generatorName.set("kotlin")
    inputSpec.set(rootProject.file("../api/openapi.json").path)
    outputDir.set(openApiOutput.get().asFile.path)
    packageName.set("com.tinyfish.jeekphoto.api")
    library.set("jvm-retrofit2")
    ignoreFileOverride.set(file("openapi-generator-ignore").path)
    cleanupOutput.set(true)
    configOptions.set(
        mapOf(
            "serializationLibrary" to "kotlinx_serialization",
            "useCoroutines" to "true",
            "enumPropertyNaming" to "UPPERCASE",
            "sourceFolder" to "src/main/kotlin",
            "omitGradleWrapper" to "true",
        )
    )
    globalProperties.set(mapOf("apiDocs" to "false", "modelDocs" to "false", "apiTests" to "false", "modelTests" to "false"))
}

// The version is a single number, the git commit count: every commit gets a higher one, so phones
// can tell a newer APK on the server apart. -PversionCodeOverride=N builds a specific version (for testing updates).
val gitCommitCount: Int = (findProperty("versionCodeOverride") as String?)?.toInt()
    ?: providers.exec { commandLine("git", "rev-list", "--count", "HEAD") }.standardOutput.asText.get().trim().toInt()

android {
    namespace = "com.tinyfish.jeekphoto"
    compileSdk = 37

    defaultConfig {
        applicationId = "com.tinyfish.jeekphoto"
        minSdk = 26
        targetSdk = 36
        versionCode = gitCommitCount
        versionName = "$gitCommitCount"
    }

    // Release signing comes from CI environment variables (JEEK_STOREFILE / JEEK_STOREPASSWORD /
    // JEEK_KEYALIAS / JEEK_KEYPASSWORD) or the shared ../../signing.properties next to the repositories.
    val envStoreFile = System.getenv("JEEK_STOREFILE")?.takeIf { it.isNotBlank() }
    val signingFile = rootProject.file("../../signing.properties")
    if (envStoreFile != null) {
        signingConfigs {
            create("release") {
                storeFile = file(envStoreFile)
                storePassword = System.getenv("JEEK_STOREPASSWORD")
                keyAlias = System.getenv("JEEK_KEYALIAS")
                keyPassword = System.getenv("JEEK_KEYPASSWORD")
            }
        }
    } else if (signingFile.exists()) {
        val signing = Properties().apply { signingFile.inputStream().use { load(it) } }
        signingConfigs {
            create("release") {
                storeFile = signingFile.parentFile.resolve(signing.getProperty("STORE_FILE"))
                storePassword = signing.getProperty("STORE_PASSWORD")
                keyAlias = signing.getProperty("KEY_ALIAS")
                keyPassword = signing.getProperty("KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        debug {
            applicationIdSuffix = ".debug"
        }
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("release")
        }
    }
    buildFeatures {
        buildConfig = true
        compose = true
    }
    sourceSets {
        getByName("main") {
            kotlin.directories += openApiOutput.get().dir("src/main/kotlin").asFile.path
        }
    }
}

tasks.named("preBuild") {
    dependsOn("openApiGenerate")
}

dependencies {
    implementation(project(":jeektools-update"))
    implementation(project(":jeektools-sync"))
    implementation(libs.core.ktx)
    implementation(libs.exifinterface)
    implementation(libs.activity.compose)
    implementation(libs.lifecycle.runtime.ktx)
    implementation(libs.lifecycle.runtime.compose)
    implementation(libs.lifecycle.viewmodel.compose)
    implementation(libs.navigation.compose)
    implementation(platform(libs.compose.bom))
    implementation(libs.ui)
    implementation(libs.ui.graphics)
    implementation(libs.ui.tooling.preview)
    implementation(libs.material3)
    implementation(libs.material.icons.extended)
    implementation(libs.datastore.preferences)
    implementation(libs.kotlinx.serialization.json)
    implementation(libs.okhttp)
    implementation(libs.retrofit)
    implementation(libs.retrofit.kotlinx.serialization)
    implementation(libs.retrofit.scalars)
    implementation(libs.coil.compose)
    implementation(libs.coil.network.okhttp)
    implementation(libs.telephoto.zoomable.image.coil3)
    implementation(libs.media3.exoplayer)
    implementation(libs.media3.ui)
    implementation(libs.media3.datasource.okhttp)
    implementation(libs.zxing.android.embedded)
    implementation(libs.work.runtime.ktx)
    debugImplementation(libs.ui.tooling)
    testImplementation(libs.junit)
}
