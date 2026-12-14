param(
    [Parameter(Mandatory)]
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$licenses = Join-Path $PSScriptRoot '../licenses'
$dotnetLicense = Get-Content -LiteralPath (Join-Path $licenses 'microsoft-dotnet-library-LICENSE.txt') -Raw -Encoding UTF8
$sdkLicensePath = (Resolve-Path -LiteralPath (Join-Path $licenses 'microsoft-windows-sdk-LICENSE.rtf')).ProviderPath

# Read the visible SDK terms for the wizard and install the original RTF separately.
Add-Type -AssemblyName System.Windows.Forms
$sdkDocument = [System.Windows.Forms.RichTextBox]::new()
try {
    $sdkDocument.LoadFile($sdkLicensePath, [System.Windows.Forms.RichTextBoxStreamType]::RichText)
    $sdkLicense = $sdkDocument.Text
} finally {
    $sdkDocument.Dispose()
}

$intro = @'
Microsoft runtime terms

This installer includes Microsoft runtime components. By accepting, you agree to the terms below for the listed components.

Microsoft .NET Library License applies to coreclr.dll, Microsoft.DiaSymReader.Native.amd64.dll, PresentationNative_cor3.dll, vcruntime140_cor3.dll, and wpfgfx_cor3.dll.
https://github.com/dotnet/core/blob/main/license-information-windows.md

Microsoft Windows SDK terms apply to D3DCompiler_47_cor3.dll, Microsoft.Windows.SDK.NET.dll, and WinRT.Runtime.dll.
https://learn.microsoft.com/en-us/legal/windows-sdk/license

LocalBridge remains licensed under MIT. The installed LICENSE and THIRD_PARTY_NOTICES.md identify the licenses for LocalBridge and its dependencies.

For a silent installation, review these terms before passing /AcceptMicrosoftTerms=yes.
'@

$agreement = @($intro, $dotnetLicense.Trim(), $sdkLicense.Trim()) -join "`r`n`r`n"
$agreement = $agreement -replace '\r?\n', "`r`n"
$resolvedOutput = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
[System.IO.File]::WriteAllText($resolvedOutput, $agreement + "`r`n", [System.Text.UTF8Encoding]::new($true))
