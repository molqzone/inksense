plugins {
    alias(libs.plugins.jvm)
}

kotlin {
    compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17)
}

java {
    sourceCompatibility = JavaVersion.VERSION_17
    targetCompatibility = JavaVersion.VERSION_17
}

dependencies {
    testImplementation(libs.junit)
}

tasks.test {
    val vectors = rootProject.file("../protocol/vectors/vectors.txt")
    inputs.file(vectors)
    systemProperty("vectors", vectors.absolutePath)
}
