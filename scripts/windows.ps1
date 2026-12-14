param(
    [ValidateSet('build', 'run')]
    [string]$Action = 'build',
    [switch]$Preview
)

$ErrorActionPreference = 'Stop'
$projectDirectory = Join-Path $PSScriptRoot '../apps/windows'
$localDotnet = Join-Path $env:LOCALAPPDATA 'LocalBridge/dotnet/dotnet.exe'
$dotnet = 'dotnet'
if (Test-Path -LiteralPath $localDotnet -PathType Leaf) {
    $dotnet = $localDotnet
}

Push-Location -LiteralPath $projectDirectory
try {
    if ($Action -eq 'run') {
        $appArguments = @()
        if ($Preview) {
            $appArguments = @('--', '--preview')
        }
        & $dotnet run --project LocalBridge.Windows.csproj @appArguments
    }
    else {
        & $dotnet build LocalBridge.Windows.csproj
    }
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
