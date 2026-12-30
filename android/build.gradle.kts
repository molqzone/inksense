plugins {
    alias(libs.plugins.application) apply false
    alias(libs.plugins.library) apply false
    alias(libs.plugins.jvm) apply false
    alias(libs.plugins.android) apply false
    alias(libs.plugins.compose) apply false
    alias(libs.plugins.ksp) apply false
    alias(libs.plugins.hilt) apply false
    alias(libs.plugins.spotless)
    alias(libs.plugins.detekt)
}

spotless {
    kotlin {
        target("*/src/**/*.kt")
        ktlint("1.5.0").editorConfigOverride(mapOf(
            "ktlint_function_naming_ignore_when_annotated_with" to "Composable"
        ))
    }
}

detekt {
    source.setFrom(files("protocol/src", "app/src", "designsystem/src"))
    buildUponDefaultConfig = true
    config.setFrom("detekt.yml")
}
