param(
    [Parameter(Mandatory)][ValidatePattern('^emulator-\d+$')][string]$Serial,
    [Parameter(Mandatory)][string]$AvdName,
    [int]$AdbPort = 5037,
    [string]$Adb = (Join-Path $env:ANDROID_HOME 'platform-tools/adb.exe'),
    [int[]]$LockMinutes = @(5, 15, 30),
    [string]$OutputDirectory = (Join-Path $PSScriptRoot ('../artifacts/background-reconnect/run-' + [guid]::NewGuid().ToString('N')))
)

$ErrorActionPreference = 'Stop'
$device = @('-P', "$AdbPort", '-s', $Serial)
$app = 'com.localbridge.app'
$runner = "$app.test/$app.connection.InteropInstrumentation"
$listener = "$app/$app.connection.VerificationCodeListener"
$label = '后台测试电脑'
$dotnet = Join-Path $env:LOCALAPPDATA 'LocalBridge/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }

function Invoke-Device {
    & $Adb @device @args
    if ($LASTEXITCODE -ne 0) { throw 'ADB command failed on the dedicated test emulator.' }
}

if (((Invoke-Device shell getprop ro.boot.qemu.avd_name) -join '').Trim() -ne $AvdName -or
    [int]((Invoke-Device shell getprop ro.build.version.sdk) -join '').Trim() -lt 35) {
    throw 'Select the dedicated API 35 or newer emulator.'
}
foreach ($package in $app, "$app.test") {
    if ((Invoke-Device shell pm path $package) -notmatch '^package:') {
        throw 'Install the matching APKs on the disposable emulator before running the test.'
    }
}

$out = (New-Item -Path $OutputDirectory -ItemType Directory -Force).FullName
$statusLog = Join-Path $out 'status.log'
function Report([string]$Message) {
    $line = "$([DateTimeOffset]::Now.ToString('O')) $Message"
    Add-Content -LiteralPath $statusLog -Value $line -Encoding utf8
    Write-Host $line
}

function Read-Peer {
    $line = $peer.StandardOutput.ReadLineAsync()
    if (!$line.Wait(10000) -or !$line.Result) { throw 'Windows loopback fixture stopped responding.' }
    $line.Result
}

function Send-Peer([string]$Command) {
    $peer.StandardInput.WriteLine($Command)
    $peer.StandardInput.Flush()
    Read-Peer
}

function Wait-Peer([string]$Pattern, [int]$Seconds = 30) {
    $end = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $status = Send-Peer 'STATUS'
        if ($status -match $Pattern) { return $status }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $end)
    throw "Expected Windows state $Pattern. Last status $status."
}

function Press-Control([string]$Id) {
    $end = [DateTime]::UtcNow.AddSeconds(12)
    do {
        Invoke-Device shell uiautomator dump /data/local/tmp/localbridge-reconnect.xml | Out-Null
        [xml]$ui = ((Invoke-Device exec-out cat /data/local/tmp/localbridge-reconnect.xml) -join '')
        $node = $ui.SelectSingleNode("//node[@resource-id='$Id']")
        if ($node) {
            $xy = [regex]::Matches($node.bounds, '\d+').Value
            Invoke-Device shell input tap ([int](([int]$xy[0] + [int]$xy[2]) / 2)) ([int](([int]$xy[1] + [int]$xy[3]) / 2))
            return
        }
    } while ([DateTime]::UtcNow -lt $end)
    throw "Could not find $Id on the test emulator."
}

function Get-Notice {
    $key = Invoke-Device shell cmd notification list |
        Where-Object { $_ -match '^0\|com\.localbridge\.app\|201\|' } | Select-Object -First 1
    if (!$key) { return 'absent' }
    $details = (Invoke-Device shell "cmd notification get '$key'") -join ' '
    if ($details -match "已连接到「$label」") { return 'connected' }
    if ($details -match '等待设备连接') { return 'waiting' }
    return 'unexpected'
}

function Wait-Notice([string]$Expected, [int]$Seconds = 4) {
    $end = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $notice = Get-Notice
        if ($notice -eq $Expected) { return }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $end)
    throw "Expected Android notification $Expected. Last status $notice."
}

function Assert-Locked {
    $power = (Invoke-Device shell dumpsys power) -join "`n"
    $policy = (Invoke-Device shell dumpsys window policy) -join "`n"
    if ($power -notmatch 'mWakefulness=(?:Asleep|Dozing)' -or $policy -notmatch '(?m)^\s+(?:showing|mShowing)=true\s*$') {
        throw 'The test emulator is no longer locked.'
    }
    if ($power -notmatch 'PARTIAL_WAKE_LOCK.*LocalBridge:LanSession') { throw 'The live session has no scoped wake lock.' }
}

function Test-Payloads([string]$Stage) {
    $prior = Wait-Peer 'online=True text=True'
    $priorCodes = [int]([regex]::Match($prior, '\bcodes=(\d+)').Groups[1].Value)
    $queued = Send-Peer 'SEND'
    if ($queued -notmatch '^QUEUED (background-[a-f0-9]+\.bin) ([A-F0-9]{64})$') { throw 'Windows could not queue synthetic payloads.' }
    $file = $Matches[1]
    $digest = $Matches[2]
    Wait-Peer 'filePhase=Completed textPhase=Completed' | Out-Null
    $androidDigest = ((Invoke-Device shell sha256sum "/sdcard/Download/LocalBridge/$file") -split '\s+')[0]
    if ($androidDigest -ne $digest) { throw 'The saved synthetic file checksum differs.' }
    # Keep one SMS conversation so the default SMS app posts an updated child notification.
    $sender = '+12025550123' # NANPA reserved fictional number (555-0100 to 555-0199)
    $synthetic = 'LocalBridge QA 验证码：' + (Get-Random -Minimum 100000 -Maximum 999999)
    $injection = (Invoke-Device emu sms send $sender $synthetic) -join ' '
    if ($injection -notmatch '\bOK\b') { throw 'Synthetic SMS injection failed on the dedicated emulator.' }
    Wait-Peer "\bcodes=$($priorCodes + 1)\b" 25 | Out-Null
    Report "$Stage text_ack=True file_sha256_match=True windows_code_received=True"
}

$start = New-Object System.Diagnostics.ProcessStartInfo
$start.FileName = $dotnet
$start.Arguments = '"{0}" background-online "{1}"' -f (Join-Path $PSScriptRoot 'Interop.Windows/bin/Debug/net10.0-windows/Interop.Windows.dll'), (Join-Path $out 'windows')
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$peer = [System.Diagnostics.Process]::Start($start)
$errors = $peer.StandardError.ReadToEndAsync()
$wifiDisabled = $false
try {
    if ((Read-Peer) -notmatch '^READY (\d+) ([a-f0-9]{64})$') { throw 'Invalid Windows loopback fixture response.' }
    $port = $Matches[1]
    $identity = $Matches[2]
    Invoke-Device shell setprop log.tag.LocalBridgeConnection DEBUG
    $pair = Invoke-Device shell am instrument -w -e scenario background-pair -e host 10.0.2.2 -e port $port -e windows $identity -e discovery 5057 $runner
    if (($pair -join ' ') -notmatch 'BACKGROUND_TEST_PAIR_AND_PERMISSIONS PASS') {
        throw 'Could not pair the test emulator. Use an emulator with fresh app data.'
    }
    Invoke-Device shell cmd notification allow_listener $listener 0 | Out-Null
    Invoke-Device shell pm grant $app android.permission.POST_NOTIFICATIONS
    Invoke-Device shell input keyevent KEYCODE_WAKEUP
    Invoke-Device shell wm dismiss-keyguard
    Invoke-Device shell am start -W -n "$app/.MainActivity" | Out-Null
    Wait-Peer 'online=True text=True' | Out-Null
    if ((Send-Peer ALLOW_CODES) -ne 'CODES_ALLOWED') { throw 'Windows did not authorize synthetic codes.' }
    Press-Control 'nav-Settings'
    Press-Control 'background-online'
    Wait-Notice connected
    $session = [regex]::Match((Send-Peer STATUS), 'sessions=\d+').Value

    Invoke-Device shell am start -W -a android.settings.SETTINGS | Out-Null
    Start-Sleep -Seconds 14
    if ((Send-Peer STATUS) -notmatch "online=True text=True $session\b") { throw 'Switching apps lost the current session.' }
    Test-Payloads 'OTHER_APP'

    Invoke-Device shell svc power stayon false
    Invoke-Device shell dumpsys battery unplug
    Invoke-Device shell locksettings set-disabled false | Out-Null
    Invoke-Device shell input keyevent KEYCODE_SLEEP
    Start-Sleep -Seconds 5
    Assert-Locked
    Test-Payloads 'LOCK_INITIAL'

    if ((Send-Peer SILENCE_PHONE) -ne 'PHONE_TRAFFIC_DROPPED') { throw 'Could not simulate one-way loss.' }
    $cut = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Seconds 7
    if ((Send-Peer SEND_TEXT) -ne 'TEXT_QUEUED') { throw 'Could not send late downstream traffic.' }
    Wait-Peer 'online=False' 9 | Out-Null
    $offline = [math]::Round($cut.Elapsed.TotalSeconds, 2)
    Wait-Notice waiting 3
    Report "ONE_WAY phone_to_windows_stopped=True windows_offline_s=$offline notice_waiting_s=$([math]::Round($cut.Elapsed.TotalSeconds, 2))"
    Start-Sleep -Seconds 22
    $outageTrace = Invoke-Device logcat -d -v threadtime -s 'LocalBridgeConnection:V' '*:S'
    $outageTrace | Set-Content -Encoding utf8 -LiteralPath (Join-Path $out 'android-outage.log')
    $outageText = $outageTrace -join ' '
    $expiration = $outageText.LastIndexOf('session_ended reason=pong_timeout was_online=true')
    if ($expiration -lt 0 -or $outageText.Substring($expiration) -notmatch
        'retry_window_ms=3000\b.*retry_window_ms=6000\b.*retry_window_ms=12000\b.*retry_window_ms=24000\b') {
        throw 'Could not verify the increasing retry schedule.'
    }
    $power = (Invoke-Device shell dumpsys power) -join "`n"
    if ($power -match 'PARTIAL_WAKE_LOCK.*LocalBridge:LanSession') { throw 'A disconnected session retained the wake lock.' }
    if ((Send-Peer RESUME) -ne 'RESUMED') { throw 'Could not restore the test path.' }
    Wait-Peer 'online=True text=True' 36 | Out-Null
    Wait-Notice connected
    Report 'PEER_RESTORED reconnected=True backoff_3_6_12_24=True'
    Test-Payloads 'LOCK_AFTER_PEER_RESTORED'

    $wifiDisabled = $true
    Invoke-Device shell svc wifi disable
    Wait-Peer 'online=False' 16 | Out-Null
    Wait-Notice waiting
    $wifi = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Device shell svc wifi enable
    $wifiDisabled = $false
    # Enabling the radio alone can leave the locked emulator disconnected from its virtual AP.
    Invoke-Device shell cmd wifi connect-network AndroidWifi open | Out-Null
    $online = Wait-Peer 'online=True text=True' 20
    Wait-Notice connected
    Report "WIFI_RESTORED reconnect_s=$([math]::Round($wifi.Elapsed.TotalSeconds, 2))"
    Assert-Locked
    $stableSession = [regex]::Match($online, 'sessions=\d+').Value
    $locked = [Diagnostics.Stopwatch]::StartNew()
    foreach ($minute in @($LockMinutes | Sort-Object -Unique)) {
        while ($locked.Elapsed.TotalSeconds -lt ($minute * 60)) {
            if ((Send-Peer STATUS) -notmatch "online=True text=True $stableSession\b") {
                throw "A sustained lock check lost the authenticated session."
            }
            $remaining = $minute * 60 - $locked.Elapsed.TotalSeconds
            if ($remaining -gt 0) { Start-Sleep -Milliseconds ([int]([math]::Min(10, $remaining) * 1000)) }
        }
        Assert-Locked
        Test-Payloads "LOCK_${minute}MIN"
    }

    Invoke-Device shell input keyevent KEYCODE_WAKEUP
    Invoke-Device shell wm dismiss-keyguard
    if ((Send-Peer ALLOW_INCOMING) -ne 'INCOMING_ALLOWED') { throw 'Windows did not authorize synthetic incoming files.' }
    $outbound = Invoke-Device shell am instrument -w -e scenario background-outbound $runner
    if (($outbound -join ' ') -notmatch 'BACKGROUND_OUTBOUND_TEXT_AND_FILE PASS' -or
        (Send-Peer VERIFY_INCOMING) -ne 'INCOMING text=True file=True') { throw 'Windows did not receive both Android synthetic payloads.' }
    Report 'LOCK_OUTBOUND_WINDOWS_RECEIVED text=True file_bytes_match=True'
    Report 'BACKGROUND_RECONNECT PASS'
} finally {
    try {
        if ($wifiDisabled) { Invoke-Device shell svc wifi enable }
        Invoke-Device logcat -d -v threadtime -s 'LocalBridgeConnection:V' '*:S' |
            Set-Content -Encoding utf8 -LiteralPath (Join-Path $out 'android-connection.log')
        Invoke-Device shell setprop log.tag.LocalBridgeConnection INFO
        Invoke-Device shell dumpsys battery reset
        Invoke-Device shell input keyevent KEYCODE_WAKEUP
    } finally {
        if (!$peer.HasExited) {
            $peer.StandardInput.WriteLine('STOP')
            $peer.StandardInput.Flush()
            if (!$peer.WaitForExit(5000)) { $peer.Kill(); $peer.WaitForExit() }
        }
        if ($errors.IsCompleted -and $peer.ExitCode -ne 0) { $errors.Result | Write-Warning }
        $peer.Dispose()
    }
}
