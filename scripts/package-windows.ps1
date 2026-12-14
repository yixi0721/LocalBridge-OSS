param(
    [string]$InnoCompiler = 'ISCC.exe',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/release'),
    [switch]$KeepPublishedFiles
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../apps/windows/LocalBridge.Windows.csproj'
$installer = Join-Path $PSScriptRoot 'windows-installer.iss'
$compiler = (Get-Command -Name $InnoCompiler -CommandType Application).Source
$dotnet = Join-Path $env:LOCALAPPDATA 'LocalBridge/dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) {
    $dotnet = (Get-Command dotnet.exe -CommandType Application).Source
}

$version = & $dotnet msbuild $project -nologo -getProperty:Version
if ($LASTEXITCODE -ne 0 -or $version -notmatch '^\d+\.\d+\.\d+$') {
    throw 'Could not read the Windows app version.'
}

$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$baseName = "LocalBridge-$version-windows-x64"
$publishedOutput = Join-Path $output $baseName
if ($KeepPublishedFiles -and (Test-Path -LiteralPath $publishedOutput)) {
    throw "The publish output already exists: $publishedOutput"
}
$stage = (New-Item -ItemType Directory -Path (Join-Path $output ('.windows-' + [guid]::NewGuid().ToString('N')))).FullName
$publish = Join-Path $stage 'publish'
$build = Join-Path $stage 'build'
$runtimeLicense = Join-Path $stage 'windows-runtime-license.txt'
$name = "$baseName-setup.exe"
try {
    & (Join-Path $PSScriptRoot 'write-windows-runtime-license.ps1') -OutputPath $runtimeLicense

    & $dotnet publish $project -c Release -r win-x64 --self-contained true --artifacts-path $build -o $publish -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw 'Windows Release publish failed.' }

    & $compiler /Qp "/DAppVersion=$version" "/DPublishDirectory=$publish" "/DRuntimeLicenseFile=$runtimeLicense" "/O$stage" $installer
    if ($LASTEXITCODE -ne 0) { throw 'Windows installer compilation failed.' }

    if ($KeepPublishedFiles) {
        $files = Get-Item -LiteralPath $publish -Force
        if ($files.Parent.FullName -ne $stage -or ($files.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Could not verify the temporary publish directory.'
        }
        Move-Item -LiteralPath $files.FullName -Destination $publishedOutput
    }
    $package = Move-Item -LiteralPath (Join-Path $stage $name) -Destination (Join-Path $output $name) -Force -PassThru
    Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256
} finally {
    $temporary = Get-Item -LiteralPath $stage -Force
    if ($temporary.Parent.FullName -eq $output -and -not ($temporary.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $temporary.FullName -Recurse -Force
    }
}
