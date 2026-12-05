pluginManagement {
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
    }
}
dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google()
        mavenCentral()
    }
}
rootProject.name = "DeskPanel"
include(":core")
// "-PcoreOnly" builds and tests the network code on a machine without the Android SDK.
if (!providers.gradleProperty("coreOnly").isPresent) include(":app")
