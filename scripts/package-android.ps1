param(
    [Parameter(Mandatory)][string]$Keystore,
    [Parameter(Mandatory)][string]$KeyAlias,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/release')
)

$ErrorActionPreference = 'Stop'
$android = Join-Path $PSScriptRoot '../apps/android'
$keyFile = (Resolve-Path -LiteralPath $Keystore).ProviderPath
if (-not (Test-Path -LiteralPath $keyFile -PathType Leaf)) { throw 'An Android signing keystore file is required.' }
if (-not $env:ANDROID_HOME) { throw 'Set ANDROID_HOME to the Android SDK directory.' }
$buildTools = Join-Path $env:ANDROID_HOME 'build-tools/35.0.0'
$zipalign = (Get-Item -LiteralPath (Join-Path $buildTools 'zipalign.exe')).FullName
$apksigner = (Get-Item -LiteralPath (Join-Path $buildTools 'apksigner.bat')).FullName

Push-Location -LiteralPath $android
try {
    .\gradlew.bat --no-daemon --console=plain :app:assembleRelease
    if ($LASTEXITCODE -ne 0) { throw 'Android Release build failed.' }
} finally {
    Pop-Location
}

$apkDirectory = Join-Path $android 'app/build/outputs/apk/release'
$metadata = Get-Content -LiteralPath (Join-Path $apkDirectory 'output-metadata.json') -Raw | ConvertFrom-Json
$apk = @($metadata.elements)
if ($apk.Count -ne 1 -or $apk[0].versionName -notmatch '^\d+\.\d+\.\d+$') {
    throw 'Expected one universal APK with a version number.'
}
$unsigned = Join-Path $apkDirectory $apk[0].outputFile

$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$stage = (New-Item -ItemType Directory -Path (Join-Path $output ('.android-' + [guid]::NewGuid().ToString('N')))).FullName
$aligned = Join-Path $stage 'aligned.apk'
$name = "LocalBridge-$($apk[0].versionName)-android.apk"
$signed = Join-Path $stage $name
try {
    & $zipalign -P 16 -f 4 $unsigned $aligned
    if ($LASTEXITCODE -ne 0) { throw 'Android APK alignment failed.' }

    $signArguments = @('sign', '--ks', $keyFile, '--ks-key-alias', $KeyAlias, '--v4-signing-enabled', 'false', '--out', $signed)
    if ($env:LOCALBRIDGE_ANDROID_STORE_PASS) { $signArguments += @('--ks-pass', 'env:LOCALBRIDGE_ANDROID_STORE_PASS') }
    if ($env:LOCALBRIDGE_ANDROID_KEY_PASS) { $signArguments += @('--key-pass', 'env:LOCALBRIDGE_ANDROID_KEY_PASS') }
    & $apksigner @signArguments $aligned
    if ($LASTEXITCODE -ne 0) { throw 'Android APK signing failed.' }

    & $zipalign -c -P 16 4 $signed
    if ($LASTEXITCODE -ne 0) { throw 'Signed APK is not aligned.' }
    & $apksigner verify --verbose $signed
    if ($LASTEXITCODE -ne 0) { throw 'Android APK signature verification failed.' }

    $package = Move-Item -LiteralPath $signed -Destination (Join-Path $output $name) -Force -PassThru
    Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256
} finally {
    $temporary = Get-Item -LiteralPath $stage -Force
    if ($temporary.Parent.FullName -eq $output -and -not ($temporary.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $temporary.FullName -Recurse -Force
    }
}
