#Requires -Version 5.1
<#
.SYNOPSIS
    Installs the Nabu desktop recorder silently and sets the organisation's policy for it (DSK-11, ADR 0069, ADR 0085).

.DESCRIPTION
    For Intune (as a Win32 app), Configuration Manager, Group Policy start-up scripts or a script of your own. In one
    run it:

      1. writes the policy values given (ServerUrl, LockServerUrl, StrictMode) under
         HKEY_LOCAL_MACHINE\Software\Policies\Nabu\Recorder, which the recorder reads when it starts (the values
         docs/desktop-recorder.md lists; a value not given is left as it is);
      2. installs the MSIX package: for every person who signs in to this computer (-Scope AllUsers, the default,
         with Add-AppxProvisionedPackage), or for the person running the script (-Scope CurrentUser, with
         Add-AppxPackage).

    Writing policy and installing for every person need administrator rights; installing for yourself without policy
    values does not. Nothing is downloaded. Run it again with a newer package to update the recorder, or with other
    values to change the policy. -WhatIf shows what it would do and changes nothing.

    The values can also be given as MSI properties are (SERVERURL=https://nabu.example.com STRICTMODE=1), for
    deployment tools set up for an MSI; parameter names are not case-sensitive, so -SERVERURL works too.

    The script is plain PowerShell with no dynamic code, so it can be signed for computers whose execution policy is
    AllSigned (Set-AuthenticodeSignature with your organisation's code-signing certificate).

.EXAMPLE
    .\Install-NabuRecorder.ps1 -ServerUrl https://nabu.example.com -LockServerUrl 1 -StrictMode 1

.EXAMPLE
    # Intune Win32 app: the script and the .msix in one folder, run in 64-bit PowerShell.
    %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File Install-NabuRecorder.ps1 SERVERURL=https://nabu.example.com LOCKSERVERURL=1

.EXAMPLE
    .\Install-NabuRecorder.ps1 -PackagePath .\Nabu.Recorder_1.2.0.0_x64.msix -Scope CurrentUser
#>
[CmdletBinding(SupportsShouldProcess = $true, PositionalBinding = $false)]
param(
    # The signed MSIX package. Without it, the one Nabu.Recorder_*.msix beside this script.
    [string] $PackagePath,

    # The Nabu server, such as https://nabu.example.com. It must start with https://.
    [string] $ServerUrl,

    # 1 (people cannot change the server) or 0 (the policy's server is only where the recorder starts).
    [ValidateRange(0, 1)]
    [int] $LockServerUrl,

    # 1: every recording is in strict mode. 0 leaves strict mode to people and their workspaces.
    [ValidateRange(0, 1)]
    [int] $StrictMode,

    # AllUsers: every person who signs in to this computer, now or later. CurrentUser: the person running the script.
    [ValidateSet('AllUsers', 'CurrentUser')]
    [string] $Scope = 'AllUsers',

    # MSI-style values (SERVERURL=..., LOCKSERVERURL=..., STRICTMODE=...).
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $Properties = @()
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$PolicyKey = 'HKLM:\Software\Policies\Nabu\Recorder'

# The values, from the parameters or MSI-style properties (a parameter wins over a property of the same name).
$values = @{}
foreach ($property in $Properties) {
    if ($property -notmatch '^(?<name>[A-Za-z]+)=(?<value>.*)$') {
        throw "Unknown argument '$property'. Use -ServerUrl, -LockServerUrl and -StrictMode, or SERVERURL=, LOCKSERVERURL= and STRICTMODE=."
    }

    $name = $Matches['name'].ToUpperInvariant()
    if ($name -notin @('SERVERURL', 'LOCKSERVERURL', 'STRICTMODE')) {
        throw "Unknown property '$($Matches['name'])'. The recorder's properties are SERVERURL, LOCKSERVERURL and STRICTMODE."
    }

    $values[$name] = $Matches['value'].Trim().Trim('"')
}

foreach ($name in @('ServerUrl', 'LockServerUrl', 'StrictMode')) {
    if ($PSBoundParameters.ContainsKey($name)) {
        $values[$name.ToUpperInvariant()] = [string] $PSBoundParameters[$name]
    }
}

if ($values.ContainsKey('SERVERURL')) {
    $uri = $null
    if (-not [Uri]::TryCreate($values['SERVERURL'], [UriKind]::Absolute, [ref] $uri) -or $uri.Scheme -ne 'https' -or $uri.Host -eq '') {
        throw "The server address must be a full address that starts with https://, such as https://nabu.example.com: '$($values['SERVERURL'])'."
    }
}

foreach ($name in @('LOCKSERVERURL', 'STRICTMODE')) {
    if ($values.ContainsKey($name) -and $values[$name] -notin @('0', '1')) {
        throw "$name must be 0 or 1: '$($values[$name])'."
    }
}

if (-not $PackagePath) {
    $found = @(Get-ChildItem -Path $PSScriptRoot -Filter 'Nabu.Recorder_*.msix' -File)
    if ($found.Count -ne 1) {
        throw "Give -PackagePath: there must be exactly one Nabu.Recorder_*.msix beside this script, and there are $($found.Count)."
    }

    $PackagePath = $found[0].FullName
}

if (-not (Test-Path -LiteralPath $PackagePath -PathType Leaf)) {
    throw "The package '$PackagePath' does not exist."
}

$PackagePath = (Resolve-Path -LiteralPath $PackagePath).ProviderPath

# Checked after the values, so a mistake in them is reported first wherever the script runs.
if ($PSVersionTable.PSEdition -eq 'Core' -and -not $IsWindows) {
    throw 'The recorder installs on Windows 10 version 2004 or later, or Windows 11.'
}

if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
    throw 'Run this script in 64-bit PowerShell: Windows installs packages for every person only from it. In Intune, start it with %windir%\sysnative\WindowsPowerShell\v1.0\powershell.exe.'
}

$administrator = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $administrator -and ($Scope -eq 'AllUsers' -or $values.Count -gt 0)) {
    throw 'Run this script as an administrator: policy values and installing for every person need it. To install only for yourself, without policy values, use -Scope CurrentUser.'
}

# 1. The policy, before the package, so the recorder's first start reads it.
if ($values.Count -gt 0 -and $PSCmdlet.ShouldProcess($PolicyKey, 'Write the recorder policy')) {
    if (-not (Test-Path -Path $PolicyKey)) {
        New-Item -Path $PolicyKey -Force | Out-Null
    }

    if ($values.ContainsKey('SERVERURL')) {
        New-ItemProperty -Path $PolicyKey -Name 'ServerUrl' -PropertyType String -Value $values['SERVERURL'] -Force | Out-Null
    }

    if ($values.ContainsKey('LOCKSERVERURL')) {
        New-ItemProperty -Path $PolicyKey -Name 'LockServerUrl' -PropertyType DWord -Value ([int] $values['LOCKSERVERURL']) -Force | Out-Null
    }

    if ($values.ContainsKey('STRICTMODE')) {
        New-ItemProperty -Path $PolicyKey -Name 'StrictMode' -PropertyType DWord -Value ([int] $values['STRICTMODE']) -Force | Out-Null
    }

    Write-Verbose "Wrote $($values.Keys -join ', ') under $PolicyKey."
}

# 2. The package.
try {
    if ($Scope -eq 'AllUsers') {
        if ($PSCmdlet.ShouldProcess($PackagePath, 'Install for every person who signs in to this computer')) {
            Add-AppxProvisionedPackage -Online -PackagePath $PackagePath -SkipLicense | Out-Null
            Write-Verbose 'The recorder is installed for every person, at their next sign-in.'
        }
    }
    elseif ($PSCmdlet.ShouldProcess($PackagePath, 'Install for the current person')) {
        Add-AppxPackage -Path $PackagePath
        Write-Verbose 'The recorder is installed for you.'
    }
}
catch {
    # 0x800B0109 and 0x800B010A: the signing certificate is not trusted on this computer.
    $code = $_.Exception.HResult
    if ($code -eq -2146762487 -or $code -eq -2146762486 -or $_.Exception.Message -match '0x800B0109|0x800B010A') {
        throw "Windows does not trust the package's signature. Put the certificate it was signed with in the computer's Trusted People store first (docs/ci-secrets.md). $($_.Exception.Message)"
    }

    throw "The package could not be installed: $($_.Exception.Message)"
}
