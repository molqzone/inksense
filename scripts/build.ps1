[CmdletBinding()]
param(
    [switch]$TestOnly,
    [switch]$Gpu,
    [switch]$Offline,
    [switch]$SkipAndroid,
    [string]$Python = 'python'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Invoke-CheckedCommand {
    param([string]$Program, [string[]]$Arguments)
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program failed ($LASTEXITCODE)" }
}

Push-Location $root
try {
    # Optionally use workspace-local SDKs. A normal checkout uses the system toolchains.
    $tools = Join-Path $root '.toolchain'
    if (Test-Path "$tools\dotnet\dotnet.exe") {
        $env:DOTNET_ROOT = "$tools\dotnet"
        $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
        $env:NUGET_PACKAGES = "$tools\nuget"
    }
    if (Test-Path "$tools\cargo\bin\cargo.exe") {
        $env:CARGO_HOME = "$tools\cargo"
        $env:RUSTUP_HOME = "$tools\rustup"
        $env:PATH = "$tools\mingw64\bin;$env:CARGO_HOME\bin;$env:PATH"
    }
    if (Test-Path "$tools\gradle-home") {
        $env:GRADLE_USER_HOME = "$tools\gradle-home"
        $env:ANDROID_USER_HOME = "$tools\android-home"
    }
    if (Test-Path "$tools\jdk-21.0.2\bin\java.exe") { $env:JAVA_HOME = "$tools\jdk-21.0.2" }
    if (Test-Path "$root\.android-sdk\platforms") { $env:ANDROID_HOME = "$root\.android-sdk" }

    $cargoArgs = @('--locked','--manifest-path','core/Cargo.toml')
    $gradleArgs = @('-p','android',':protocol:test',':app:testDebugUnitTest','spotlessCheck','detekt')
    $nugetArgs = @()
    if ($Offline) {
        $cargoArgs += '--offline'
        $gradleArgs += '--offline'
        $nugetArgs += @('--source', "$tools\localfeed")
    }
    Invoke-CheckedCommand $Python @('tools/gen_vectors.py', '--check')
    Invoke-CheckedCommand cargo (@('test') + $cargoArgs)
    if ($Gpu) {
        Invoke-CheckedCommand cargo (@('test') + $cargoArgs + @('gpu_', '--', '--ignored', '--test-threads=1'))
    }
    Invoke-CheckedCommand cargo (@('build','--release') + $cargoArgs)
    Invoke-CheckedCommand dotnet (@('restore','windows/InkSense.Tests') + $nugetArgs)
    Invoke-CheckedCommand dotnet @('run','-c','Release','--no-restore','--project','windows/InkSense.Tests')

    if (!$SkipAndroid) {
        if (!$TestOnly) { $gradleArgs += ':app:assembleDebug' }
        Invoke-CheckedCommand "$root\android\gradlew.bat" $gradleArgs
    }

    if (!$TestOnly) {
        Invoke-CheckedCommand dotnet (@('publish','windows/InkSense.Host','-c','Release','-r','win-x64',
            '--self-contained','true','-p:DisableTransitiveFrameworkReferenceDownloads=true',
            '-o','dist/InkSense.Host') + $nugetArgs)
        if (!(Test-Path 'dist/InkSense.Host/inksense_core.dll')) { throw 'Missing native engine' }
        if (!$SkipAndroid) {
            Copy-Item -LiteralPath 'android/app/build/outputs/apk/debug/app-debug.apk' -Destination 'dist/InkSense-debug.apk'
        }
        Write-Host "Build ready in $root\dist"
    }
} finally {
    Pop-Location
}
