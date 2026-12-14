param(
    [Parameter(Mandatory)][string]$Serial,
    [Parameter(Mandatory)][System.Net.IPAddress]$WindowsAddress,
    [System.Net.IPAddress]$DiscoveryHost,
    [System.Net.IPAddress]$ListenAddress = [System.Net.IPAddress]::Any,
    [switch]$FileTransfer,
    [switch]$TransferHistory,
    [switch]$VerificationCode,
    [switch]$Companion,
    [switch]$SystemIntegration,
    [switch]$UseInstalledPackages,
    [ValidatePattern('^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$')]
    [string]$ApplicationId = 'com.localbridge.app'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $env:LOCALAPPDATA 'LocalBridge\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
$adb = Join-Path $env:ANDROID_HOME 'platform-tools\adb.exe'
if ((& $adb -s $Serial get-state) -ne 'device') { throw 'The selected Android device is unavailable.' }

Push-Location (Join-Path $repo 'apps\windows')
try {
    & $dotnet build (Join-Path $PSScriptRoot 'Interop.Windows\Interop.Windows.csproj') --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Windows interoperability build failed.' }
} finally { Pop-Location }

if ($UseInstalledPackages) {
    foreach ($packageName in @($ApplicationId, "$ApplicationId.test")) {
        if ((& $adb -s $Serial shell pm path $packageName) -notmatch '^package:') {
            throw "Expected $packageName on the selected device."
        }
    }
} else {
    if ($ApplicationId -ne 'com.localbridge.app') { throw 'A different application ID requires -UseInstalledPackages.' }
    Push-Location (Join-Path $repo 'apps\android')
    try {
        .\gradlew.bat --no-daemon --console=plain :app:assembleDebug :app:assembleDebugAndroidTest
        if ($LASTEXITCODE -ne 0) { throw 'Android interoperability build failed.' }
        & $adb -s $Serial install -r 'app/build/outputs/apk/debug/app-debug.apk'
        if ($LASTEXITCODE -ne 0) { throw 'Android app install failed.' }
        & $adb -s $Serial install -r 'app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk'
        if ($LASTEXITCODE -ne 0) { throw 'Android test install failed.' }
    } finally { Pop-Location }
}

$fixture = Join-Path $PSScriptRoot 'Interop.Windows\bin\Debug\net10.0-windows\Interop.Windows.dll'
$options = New-Object System.Diagnostics.ProcessStartInfo
$options.FileName = $dotnet
$options.Arguments = '"{0}" {1}' -f $fixture, $ListenAddress
$scenario = if ($Companion) { 'companion' } elseif ($VerificationCode) { 'codes' } elseif ($SystemIntegration) { 'system' } elseif ($TransferHistory) { 'history' } elseif ($FileTransfer) { 'files' }
if ($scenario) { $options.Arguments += " $scenario" }
$options.UseShellExecute = $false
$options.CreateNoWindow = $true
$options.RedirectStandardInput = $true
$options.RedirectStandardOutput = $true
$options.RedirectStandardError = $true
$server = [System.Diagnostics.Process]::Start($options)
try {
    $errors = $server.StandardError.ReadToEndAsync()
    $ready = $server.StandardOutput.ReadLineAsync()
    $pattern = if ($VerificationCode) { '^READY (\d+) (\d+) ([a-f0-9]{64}) (\d+) ([a-f0-9]{64})$' } else { '^READY (\d+) (\d+) ([a-f0-9]{64})$' }
    if (-not $ready.Wait(15000) -or $ready.Result -notmatch $pattern) {
        if ($server.HasExited) { Write-Host $errors.Result }
        throw 'Windows interoperability server did not start.'
    }
    $testArguments = @('shell', 'am', 'instrument', '-w', '-e', 'host', "$WindowsAddress", '-e', 'port', $Matches[1],
        '-e', 'discovery', $Matches[2], '-e', 'windows', $Matches[3])
    if ($VerificationCode) { $testArguments += @('-e', 'portB', $Matches[4], '-e', 'windowsB', $Matches[5]) }
    if ($null -ne $DiscoveryHost) { $testArguments += @('-e', 'discoveryHost', "$DiscoveryHost") }
    if ($scenario) { $testArguments += @('-e', 'scenario', $scenario) }
    $testArguments += "$ApplicationId.test/com.localbridge.app.connection.InteropInstrumentation"
    $windowsResult = $server.StandardOutput.ReadToEndAsync()
    $androidResult = & $adb -s $Serial @testArguments | Out-String
    Write-Host $androidResult.Trim()
    if ($LASTEXITCODE -ne 0 -or $androidResult -notmatch 'ANDROID PASS') {
        if (-not $server.HasExited) { $server.StandardInput.WriteLine('STOP') }
        if ($server.WaitForExit(8000)) {
            Write-Host $windowsResult.Result.Trim()
            Write-Host $errors.Result
        }
        throw 'Android interoperability checks failed.'
    }
    if (-not $server.WaitForExit(15000)) { throw 'Windows interoperability checks timed out.' }
    Write-Host $windowsResult.Result.Trim()
    if ($server.ExitCode -ne 0 -or $windowsResult.Result -notmatch '(?m)^WINDOWS PASS\r?$') {
        Write-Host $errors.Result
        throw 'Windows interoperability checks failed.'
    }
} finally {
    if (-not $server.HasExited) {
        $server.StandardInput.WriteLine('STOP')
        $server.StandardInput.Flush()
        if (-not $server.WaitForExit(8000)) { $server.Kill() }
    }
    $server.Dispose()
}
