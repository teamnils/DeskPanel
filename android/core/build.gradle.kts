plugins {
    id("org.jetbrains.kotlin.jvm")
}

java {
    sourceCompatibility = JavaVersion.VERSION_17
    targetCompatibility = JavaVersion.VERSION_17
}
kotlin { jvmToolchain(17) }

dependencies {
    // A plain-socket WebSocket client for the PC link.
    implementation("org.java-websocket:Java-WebSocket:1.6.0")
    implementation("org.slf4j:slf4j-nop:2.0.17")
    // Android ships its own org.json; the JVM tests need the library.
    compileOnly("org.json:json:20250517")
    testImplementation("org.json:json:20250517")
    testImplementation(kotlin("test"))
}

tasks.test {
    useJUnitPlatform()
    // Settings for the tests that talk to a running agent; without them those tests are skipped.
    listOf("DESKPANEL_TEST_HOST", "DESKPANEL_TEST_PORT", "DESKPANEL_TEST_TOKEN", "DESKPANEL_TEST_CODE").forEach { name ->
        inputs.property(name, System.getenv(name) ?: "")
    }
    testLogging { events("passed", "skipped", "failed") }
}
