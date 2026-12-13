<#
.SYNOPSIS
    DSK-10 (ADR 0069): packs the published recorder as an MSIX with MakeAppx, signs it with SignTool when a
    certificate is given, and writes the .appinstaller file when an update address is given.

.EXAMPLE
    dotnet publish desktop/src/Nabu.Recorder.App -c Release -o out/publish
    ./desktop/packaging/build-msix.ps1 -PublishDir out/publish -OutputDir out/msix -Version 1.0.0.42

.EXAMPLE
    # DSK-10 (ADR 0082): as the release workflow does, with the .appinstaller always at the latest release's address
    # and each package at its own release's.
    ./desktop/packaging/build-msix.ps1 -PublishDir out/publish -OutputDir out/msix -Version 1.0.0.0 `
        -UpdateBaseUrl https://github.com/example/nabu/releases/latest/download/ `
        -PackageBaseUrl https://github.com/example/nabu/releases/download/v1.0.0/

.NOTES
    Without -CertificatePath the package is not signed: Windows installs it only with developer mode on, or after
    signing it with your organisation's certificate. The certificate's subject must equal -Publisher.
    The certificate password is read from the NABU_SIGNING_PASSWORD environment variable, never from the command line
    of this script.
    -UpdateBaseUrl is where the .appinstaller file is published, the address Windows checks for updates. -PackageBaseUrl
    is where this version's .msix is published; it defaults to -UpdateBaseUrl (both files in one folder).
#>
param(
    [Parameter(Mandatory)] [string] $PublishDir,
    [Parameter(Mandatory)] [string] $OutputDir,
    [string] $Version = '1.0.0.0',
    [string] $Publisher = 'CN=Nabu Development',
    [string] $UpdateBaseUrl,
    [string] $PackageBaseUrl,
    [string] $CertificatePath,
    [string] $TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($Version -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "The version must have four parts, such as 1.0.0.42: $Version"
}

if ($UpdateBaseUrl -and -not $UpdateBaseUrl.StartsWith('https://')) {
    throw 'The update address must start with https://.'
}

if ($PackageBaseUrl -and -not $UpdateBaseUrl) {
    throw 'A package address needs an update address (-UpdateBaseUrl) too.'
}

if (-not $PackageBaseUrl) {
    $PackageBaseUrl = $UpdateBaseUrl
}

if ($PackageBaseUrl -and -not $PackageBaseUrl.StartsWith('https://')) {
    throw 'The package address must start with https://.'
}

function Find-SdkTool([string] $name) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $tool = Get-ChildItem $kits -Directory -ErrorAction SilentlyContinue |
        Where-Object Name -Match '^10\.' |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName "x64\$name" } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1
    if (-not $tool) {
        throw "$name was not found: install the Windows SDK."
    }

    return $tool
}

# The publisher is passed in rather than read from the script's parameters, so PSScriptAnalyzer sees -Publisher used.
function Expand-Template([string] $path, [string] $publisherName) {
    $text = Get-Content $path -Raw
    $text = $text.Replace('$(Publisher)', [Security.SecurityElement]::Escape($publisherName))
    $text = $text.Replace('$(Version)', $Version)
    if ($UpdateBaseUrl) {
        $text = $text.Replace('$(UpdateBaseUrl)', [Security.SecurityElement]::Escape($UpdateBaseUrl.TrimEnd('/') + '/'))
        $text = $text.Replace('$(PackageBaseUrl)', [Security.SecurityElement]::Escape($PackageBaseUrl.TrimEnd('/') + '/'))
    }

    return $text
}

$makeAppx = Find-SdkTool 'makeappx.exe'
New-Item -ItemType Directory -Force $OutputDir | Out-Null
$layout = Join-Path $OutputDir 'layout'
if (Test-Path $layout) {
    Remove-Item $layout -Recurse -Force
}

Copy-Item $PublishDir $layout -Recurse
Copy-Item (Join-Path $PSScriptRoot 'Assets') (Join-Path $layout 'Assets') -Recurse -Force
Set-Content (Join-Path $layout 'AppxManifest.xml') (Expand-Template (Join-Path $PSScriptRoot 'Package.appxmanifest') $Publisher) -Encoding utf8

$package = Join-Path $OutputDir "Nabu.Recorder_$($Version)_x64.msix"
& $makeAppx pack /o /h SHA256 /d $layout /p $package
if ($LASTEXITCODE -ne 0) {
    throw "MakeAppx failed ($LASTEXITCODE)."
}

if ($CertificatePath) {
    if (-not $env:NABU_SIGNING_PASSWORD) {
        throw 'Set NABU_SIGNING_PASSWORD to the certificate password.'
    }

    $signTool = Find-SdkTool 'signtool.exe'
    & $signTool sign /fd SHA256 /f $CertificatePath /p $env:NABU_SIGNING_PASSWORD /tr $TimestampUrl /td SHA256 $package
    if ($LASTEXITCODE -ne 0) {
        throw "SignTool failed ($LASTEXITCODE)."
    }
}
else {
    Write-Warning 'No certificate: the package is not signed.'
}

if ($UpdateBaseUrl) {
    Set-Content (Join-Path $OutputDir 'Nabu.Recorder.appinstaller') (Expand-Template (Join-Path $PSScriptRoot 'Nabu.Recorder.appinstaller') $Publisher) -Encoding utf8
}

Remove-Item $layout -Recurse -Force
Write-Host "Packed $package"
