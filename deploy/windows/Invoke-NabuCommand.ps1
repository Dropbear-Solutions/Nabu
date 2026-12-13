#Requires -Version 5.1
#Requires -PSEdition Desktop
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Runs one of Nabu's operator commands on a Windows Server install, with the site's own settings (DEP-02, ADR 0052).

.DESCRIPTION
    Nabu's operator commands (backup, restore, workspace export and import, user export and erase, storage migrate,
    user reset-2fa, user sign-out, jobs list and retry) read the same settings as the site. On Windows those are
    appsettings.Production.json in the application folder, where the command runs, and the environment variables of
    the site's application pool (the secrets), which this script reads and passes on. Commands that need a SQL Server
    administrator (backup, restore, db provision) sign in as you, with Windows authentication, or as the SQL login
    -SqlAdminCredential gives (Azure SQL's server admin, for example), or with Microsoft Entra (-SqlAdminAuthentication).
    A restore stops the site first and starts it again after.

.EXAMPLE
    .\Invoke-NabuCommand.ps1 backup

.EXAMPLE
    .\Invoke-NabuCommand.ps1 restore nabu-20261207-120000 --yes

.EXAMPLE
    .\Invoke-NabuCommand.ps1 workspace export acme C:\Nabu\data\backups\acme.nabu-workspace.zip

.EXAMPLE
    .\Invoke-NabuCommand.ps1 jobs retry --failed --yes

.EXAMPLE
    # Azure SQL Database: backups hold the files and the time to restore the databases to (docs/backup.md).
    .\Invoke-NabuCommand.ps1 -SqlAdminCredential (Get-Credential -Message 'Azure SQL server admin') backup
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9 _.-]{1,60}$')]
    [string] $SiteName = 'Nabu',

    # ADR 0086: the SQL login to sign in to SQL Server as for the commands that need an administrator, such as Azure SQL's
    # server admin. Without it, you, with Windows authentication.
    [PSCredential] $SqlAdminCredential,

    # Or sign in as you with Microsoft Entra ID: ActiveDirectoryInteractive (a sign-in window) or ActiveDirectoryDefault
    # (Azure CLI's sign-in, or this computer's managed identity). Needed to add Entra users with db provision.
    [ValidateSet('Windows', 'ActiveDirectoryInteractive', 'ActiveDirectoryDefault')]
    [string] $SqlAdminAuthentication = 'Windows',

    # The command and its arguments, as they follow "dotnet Nabu.Web.dll".
    [Parameter(Mandatory = $true, ValueFromRemainingArguments = $true)]
    [string[]] $Arguments
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

Add-Type -Path (Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll')
$manager = New-Object Microsoft.Web.Administration.ServerManager
$pool = $manager.ApplicationPools[$SiteName]
$site = $manager.Sites[$SiteName]
if ($null -eq $pool -or $null -eq $site) { throw "There is no IIS site and application pool called $SiteName. Install Nabu with Install-Nabu.ps1 first." }
$appPath = [Environment]::ExpandEnvironmentVariables($site.Applications['/'].VirtualDirectories['/'].PhysicalPath)
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { throw 'The .NET runtime is not installed: install the ASP.NET Core 10 Hosting Bundle.' }

# The site's settings, as the site has them: the application pool's environment variables (the secrets) here, and
# appsettings.Production.json in the application folder, which Nabu reads itself as it runs there (ADR 0052, amended).
$settings = @{}
foreach ($variable in @($pool.GetCollection('environmentVariables'))) { $settings[[string] $variable['name']] = [string] $variable['value'] }
$connection = $settings['ConnectionStrings__Default']
$settingsFile = Join-Path $appPath 'appsettings.Production.json'
if (-not $connection -and (Test-Path $settingsFile -PathType Leaf)) {
    $json = [System.IO.File]::ReadAllText($settingsFile) | ConvertFrom-Json
    $strings = $json.PSObject.Properties['ConnectionStrings']
    if ($null -ne $strings -and $null -ne $strings.Value.PSObject.Properties['Default']) { $connection = [string] $strings.Value.Default }
}
if (-not $connection) { throw "The $SiteName site has no ConnectionStrings:Default in $settingsFile or its application pool: run Install-Nabu.ps1 again." }

# An administrator's connection to the same server, for backup, restore and db provision (ADR 0023: the site never has
# one). Made afresh, not from the site's, which may hold its own password or an Entra setting .NET Framework cannot read.
function Get-SiteConnectionValue([string] $Pattern) {
    if ($connection -match "(?i)(^|;)\s*($Pattern)\s*=\s*([^;]*)") { return $Matches[3].Trim().Trim('"') }
    return $null
}
$server = Get-SiteConnectionValue 'data source|server|address|addr|network address'
if (-not $server) { throw "The $SiteName site's ConnectionStrings:Default names no server." }
$trust = Get-SiteConnectionValue 'trustservercertificate|trust server certificate'
$admin = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$admin['Data Source'] = $server
$admin['Initial Catalog'] = 'master'
$admin['Encrypt'] = $true
$admin['TrustServerCertificate'] = $trust -match '^(true|yes)$'
$admin['Connect Timeout'] = 60
if ($SqlAdminCredential) {
    $admin['User ID'] = $SqlAdminCredential.UserName
    $admin['Password'] = $SqlAdminCredential.GetNetworkCredential().Password
}
elseif ($SqlAdminAuthentication -eq 'Windows') {
    $admin['Integrated Security'] = $true
}
$adminConnection = $admin.ConnectionString
switch ($SqlAdminAuthentication) {
    'ActiveDirectoryInteractive' { if (-not $SqlAdminCredential) { $adminConnection += ';Authentication=Active Directory Interactive' } }
    'ActiveDirectoryDefault' { if (-not $SqlAdminCredential) { $adminConnection += ';Authentication=Active Directory Default' } }
}
$settings['ConnectionStrings__Admin'] = $adminConnection

$restore = $Arguments.Count -gt 0 -and $Arguments[0] -eq 'restore' -and $Arguments -contains '--yes'
if ($restore -and $pool.State -ne [Microsoft.Web.Administration.ObjectState]::Stopped) {
    Write-Host "Stopping $SiteName for the restore."
    [void] $pool.Stop()
    $deadline = (Get-Date).AddSeconds(60)
    while ($pool.State -ne [Microsoft.Web.Administration.ObjectState]::Stopped -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 1 }
}

foreach ($name in $settings.Keys) { [Environment]::SetEnvironmentVariable($name, $settings[$name], 'Process') }
Push-Location $appPath
try {
    & $dotnet (Join-Path $appPath 'Nabu.Web.dll') @Arguments
    $exitCode = $LASTEXITCODE
}
finally {
    Pop-Location
    foreach ($name in $settings.Keys) { [Environment]::SetEnvironmentVariable($name, $null, 'Process') }
    if ($restore) {
        Write-Host "Starting $SiteName again."
        [void] $pool.Start()
    }
}
exit $exitCode
