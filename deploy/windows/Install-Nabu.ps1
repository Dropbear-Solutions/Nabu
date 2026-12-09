#Requires -Version 5.1
#Requires -PSEdition Desktop
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs Nabu on Windows Server with IIS, or upgrades an existing install (DEP-02, ADR 0052).

.DESCRIPTION
    One command does everything, and can be run again with a newer package to upgrade:

      1. turns on the IIS features Nabu needs (WebSockets for live updates, Application Initialization);
      2. checks the ASP.NET Core 10 Hosting Bundle (and installs it from -HostingBundlePath when it is missing);
      3. checks SQL Server, with Full-Text Search;
      4. copies the application from the package into -AppPath, with the site stopped;
      5. creates Nabu's databases and gives the site's own Windows identity (IIS APPPOOL\<SiteName>) its login, with
         no password anywhere (ADR 0023: the site may only add to the audit log, never change it);
      6. creates the application pool and the HTTPS site, with Nabu's settings as the pool's environment variables;
         IIS answers Nabu's name only on -BindingAddress, this computer (127.0.0.1) unless you give another;
      7. applies the database changes (--migrate-only), then starts the site and waits until /health/ready answers.

    People reach Nabu through cloudflared on this computer or through a reverse proxy, as with Docker (-ProxyMode).
    Your data (screenshots, backups) is kept in -DataPath, which an upgrade never touches. Nothing is downloaded: the
    package and the Hosting Bundle installer are files you give it, so it works on a server without internet access
    (DEP-12). See docs/install-windows.md.

.EXAMPLE
    .\Install-Nabu.ps1 -PackagePath .\nabu-0.5.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A... -ProxyMode Cloudflare `
        -SmtpHost smtp.example.com -EmailFrom nabu@example.com -SmtpUsername nabu -SmtpPassword (Read-Host -AsSecureString)

.EXAMPLE
    .\Install-Nabu.ps1 -PackagePath .\nabu-0.5.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A... `
        -SqlServer 'localhost\SQLEXPRESS' -HostingBundlePath .\dotnet-hosting-10.0.0-win.exe -EncryptFiles `
        -BindingAddress 10.0.0.5 -ProxyMode Nginx -ProxyNetworks 10.0.0.10/32 `
        -EntraTenantId 72f9... -EntraClientId 0b3c... -EntraCertificateThumbprint 9D1E... -EmailFrom nabu@example.com
#>
[CmdletBinding()]
param(
    # The zip of the published application (nabu-<version>-win-x64.zip from the release).
    [Parameter(Mandatory = $true)]
    [string] $PackagePath,

    # The name people type in their browser, without https://. It must match the certificate.
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$')]
    [string] $HostName,

    # The thumbprint of the site's TLS certificate, in the computer's Personal store (Cert:\LocalMachine\My).
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9A-Fa-f ]{40,64}$')]
    [string] $CertificateThumbprint,

    [ValidateRange(1, 65535)]
    [int] $Port = 443,

    # DEP-02: the IPv4 address IIS answers Nabu's name on. 127.0.0.1 (this computer only) for cloudflared on this
    # computer; an internal address of this computer for a reverse proxy on another one; * for every address. An
    # upgrade keeps the address the site has unless you give this.
    [ValidatePattern('^(\*|((25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9]))$')]
    [string] $BindingAddress = '127.0.0.1',

    # DEP-02: what people come through: Cloudflare (cloudflared, which sends CF-Connecting-IP), Nginx (any reverse
    # proxy that sends X-Forwarded-For) or None. Nabu takes the client's address from that header, and only from
    # -ProxyNetworks. An upgrade keeps the setting the site has unless you give this.
    [ValidateSet('None', 'Cloudflare', 'Nginx')]
    [string] $ProxyMode,

    # The networks the proxy connects from, in CIDR notation: this computer by default, as for cloudflared here.
    [ValidatePattern('^[0-9A-Fa-f:.]+/[0-9]{1,3}$')]
    [string[]] $ProxyNetworks = @('127.0.0.1/32', '::1/128'),

    [ValidatePattern('^[A-Za-z0-9 _.-]{1,60}$')]
    [string] $SiteName = 'Nabu',

    [string] $AppPath = 'C:\Nabu\app',

    [string] $DataPath = 'C:\Nabu\data',

    # The SQL Server instance, for example localhost, localhost\SQLEXPRESS or sql01.example.com,1433.
    [string] $SqlServer = 'localhost',

    [ValidatePattern('^[A-Za-z0-9_]{1,100}$')]
    [string] $Database = 'Nabu',

    [ValidatePattern('^[A-Za-z0-9_]{1,100}$')]
    [string] $AuditDatabase = 'NabuAudit',

    # The Windows login the site signs in to SQL Server with. The default, the site's own identity, works when SQL
    # Server runs on this computer; for another computer use this computer's account (DOMAIN\NAME$) or a gMSA.
    [string] $SqlLogin = '',

    # Trust SQL Server's certificate without checking it: right for SQL Server on this computer, which makes its own.
    [bool] $TrustServerCertificate = $true,

    # The ASP.NET Core 10 Hosting Bundle installer (dotnet-hosting-10.x.x-win.exe), used when it is not installed yet.
    [string] $HostingBundlePath = '',

    # Encrypt stored files at rest (SEC-10) with a key made on the first install. Back the key up (see the docs).
    [switch] $EncryptFiles,

    # Sign-in with Microsoft Entra ID (optional): the app registration, and its certificate in Cert:\LocalMachine\My.
    [string] $EntraTenantId = '',
    [string] $EntraClientId = '',
    [string] $EntraCertificateThumbprint = '',

    # Email (invitations, password resets, notifications). Nabu does not start without a way to send it: give your
    # mail server with -SmtpHost, or sign-in with Microsoft above, which sends through Microsoft Graph. -EmailFrom is
    # the address mail comes from (with Graph, the mailbox that sends). An upgrade keeps the site's email settings
    # unless you give these. -SmtpPassword is a SecureString: -SmtpPassword (Read-Host -AsSecureString).
    [string] $EmailFrom = '',
    [string] $SmtpHost = '',
    [ValidateRange(1, 65535)]
    [int] $SmtpPort = 587,
    [ValidateSet('StartTls', 'SslOnConnect', 'Auto', 'None')]
    [string] $SmtpSecurity = 'StartTls',
    [string] $SmtpUsername = '',
    [SecureString] $SmtpPassword,

    # Tesseract, to find sensitive text in screenshots (PRV-10); found in its usual folder when not given.
    [string] $TesseractPath = '',

    # A Chromium-based browser for PDF export (EXP-01); Microsoft Edge is used when it is installed. Nothing is
    # downloaded, so the script does not install Playwright's Chromium (DEP-12, ADR 0052).
    [string] $ChromiumPath = '',

    # How long to wait for the site to answer /health/ready after it starts.
    [ValidateRange(10, 3600)]
    [int] $ReadyTimeoutSeconds = 300
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# Read by Get-ConnectionString.
$script:TrustSqlCertificate = $TrustServerCertificate
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

function Write-Step([string] $Message) {
    Write-Host ''
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Get-DotNet {
    $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (Test-Path $dotnet) { return $dotnet }
    return $null
}

function Test-HostingBundle {
    $module = Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
    $dotnet = Get-DotNet
    if (-not (Test-Path $module) -or -not $dotnet) { return $false }
    $runtimes = & $dotnet --list-runtimes 2>$null
    return [bool]($runtimes | Where-Object { $_ -match '^Microsoft\.AspNetCore\.App 10\.' })
}

function Get-ConnectionString([string] $Catalog) {
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = $SqlServer
    $builder['Initial Catalog'] = $Catalog
    $builder['Integrated Security'] = $true
    $builder['Encrypt'] = $true
    $builder['TrustServerCertificate'] = $script:TrustSqlCertificate
    return $builder.ConnectionString
}

function Invoke-Sql([string] $Query) {
    $connection = New-Object System.Data.SqlClient.SqlConnection (Get-ConnectionString 'master')
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = $Query
        return $command.ExecuteScalar()
    }
    finally {
        $connection.Dispose()
    }
}

function Save-PoolVariable($Pool, [string] $Name, [string] $Value) {
    $variables = $Pool.GetCollection('environmentVariables')
    foreach ($existing in @($variables)) {
        if ($existing['name'] -eq $Name) { $variables.Remove($existing) }
    }
    $variable = $variables.CreateElement('add')
    $variable['name'] = $Name
    $variable['value'] = $Value
    [void] $variables.Add($variable)
}

function Remove-PoolVariable {
    [CmdletBinding(SupportsShouldProcess)]
    param($Pool, [string] $Name)
    $variables = $Pool.GetCollection('environmentVariables')
    foreach ($existing in @($variables)) {
        if ($existing['name'] -eq $Name -and $PSCmdlet.ShouldProcess($Name, 'Remove the application pool variable')) {
            $variables.Remove($existing)
        }
    }
}

function Get-PoolVariable($Pool, [string] $Name) {
    foreach ($existing in @($Pool.GetCollection('environmentVariables'))) {
        if ($existing['name'] -eq $Name) { return [string] $existing['value'] }
    }
    return $null
}

function Grant-PrivateKey([System.Security.Cryptography.X509Certificates.X509Certificate2] $Certificate, [string] $Identity) {
    # The site reads the Entra certificate's private key to sign in to Entra ID (SEC-19).
    $rsa = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Certificate)
    if ($null -eq $rsa) { throw "The certificate $($Certificate.Thumbprint) has no RSA private key." }
    if ($rsa -is [System.Security.Cryptography.RSACng]) {
        $name = $rsa.Key.UniqueName
        $file = Get-ChildItem -Path (Join-Path $env:ProgramData 'Microsoft\Crypto\Keys'), (Join-Path $env:ProgramData 'Microsoft\Crypto\RSA\MachineKeys') -Filter $name -ErrorAction SilentlyContinue | Select-Object -First 1
    }
    else {
        $name = $rsa.CspKeyContainerInfo.UniqueKeyContainerName
        $file = Get-ChildItem -Path (Join-Path $env:ProgramData 'Microsoft\Crypto\RSA\MachineKeys') -Filter $name -ErrorAction SilentlyContinue | Select-Object -First 1
    }
    if ($null -eq $file) { throw "The private key of certificate $($Certificate.Thumbprint) was not found; give $Identity read access to it by hand (certlm.msc, Manage Private Keys)." }
    & icacls.exe $file.FullName /grant "${Identity}:R" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls could not give $Identity access to the private key." }
}

function Get-SetupCode([datetime] $Since) {
    # The first account needs the one-time code Nabu logs as a warning, which IIS sends to the Application event log.
    $events = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $Since } -ErrorAction SilentlyContinue
    foreach ($entry in @($events)) {
        if ($entry.Message -match 'one-time setup code: ([0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4})') { return $Matches[1] }
    }
    return $null
}

function Find-Certificate([string] $Thumbprint) {
    $clean = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    $certificate = Get-Item -Path "Cert:\LocalMachine\My\$clean" -ErrorAction SilentlyContinue
    if ($null -eq $certificate) { throw "There is no certificate $clean in Cert:\LocalMachine\My. Import it there first (with its private key)." }
    if (-not $certificate.HasPrivateKey) { throw "The certificate $clean has no private key." }
    return $certificate
}

# ------------------------------------------------------------------------------------------------------------------
Write-Step 'Checking the package, the certificate and Windows'
$PackagePath = (Resolve-Path $PackagePath).Path
if (-not (Test-Path $PackagePath -PathType Leaf)) { throw "There is no package at $PackagePath." }
$siteCertificate = Find-Certificate $CertificateThumbprint
if ($siteCertificate.NotAfter -lt (Get-Date)) { throw "The certificate $($siteCertificate.Thumbprint) expired on $($siteCertificate.NotAfter)." }
$entraCertificate = $null
if ($EntraClientId) {
    if (-not $EntraTenantId -or -not $EntraCertificateThumbprint) { throw 'Sign-in with Microsoft needs -EntraTenantId, -EntraClientId and -EntraCertificateThumbprint together.' }
    $entraCertificate = Find-Certificate $EntraCertificateThumbprint
}
if ($EmailFrom -and $EmailFrom -notmatch '^[^@\s]+@[^@\s]+$') { throw "-EmailFrom must be an email address; '$EmailFrom' is not." }
$identity = "IIS APPPOOL\$SiteName"
if (-not $SqlLogin) { $SqlLogin = $identity }

Write-Step 'Turning on IIS and the features Nabu needs'
$features = 'Web-Server', 'Web-WebSockets', 'Web-AppInit'
if (Get-Command Install-WindowsFeature -ErrorAction SilentlyContinue) {
    $result = Install-WindowsFeature -Name $features
    if (-not $result.Success) { throw 'IIS could not be installed.' }
}
else {
    # Windows 10 or 11, for trying Nabu out: the same features under their client names.
    foreach ($feature in 'IIS-WebServerRole', 'IIS-WebServer', 'IIS-WebSockets', 'IIS-ApplicationInit') {
        Enable-WindowsOptionalFeature -Online -FeatureName $feature -All -NoRestart | Out-Null
    }
}

Write-Step 'Checking the ASP.NET Core 10 Hosting Bundle'
if (-not (Test-HostingBundle)) {
    if (-not $HostingBundlePath) {
        throw 'The ASP.NET Core 10 Hosting Bundle is not installed. Download dotnet-hosting-10.x.x-win.exe from https://dotnet.microsoft.com/download/dotnet/10.0 and run this script again with -HostingBundlePath, or install it first.'
    }
    $bundle = Start-Process -FilePath (Resolve-Path $HostingBundlePath).Path -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
    if ($bundle.ExitCode -notin 0, 3010) { throw "The Hosting Bundle installer failed with exit code $($bundle.ExitCode)." }
    # IIS reads the new module and PATH only once restarted.
    & net.exe stop was /y | Out-Null
    & net.exe start w3svc | Out-Null
    if (-not (Test-HostingBundle)) { throw 'The Hosting Bundle was installed, but the ASP.NET Core 10 runtime is still missing.' }
}
$dotnet = Get-DotNet

Write-Step "Checking SQL Server ($SqlServer)"
try {
    $version = [string] (Invoke-Sql "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS nvarchar(10))")
    $fullText = [int] (Invoke-Sql "SELECT CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS int)")
}
catch {
    throw "SQL Server $SqlServer cannot be reached as $env:USERDOMAIN\$env:USERNAME with Windows authentication: $($_.Exception.Message). Run this script as a SQL Server administrator."
}
if ([int] $version -lt 15) { throw "Nabu needs SQL Server 2019 or later; $SqlServer is version $version." }
if ($fullText -ne 1) { throw "Full-Text Search is not installed on $SqlServer. Add the 'Full-Text and Semantic Extractions for Search' feature (SQL Server Express: the 'Express with Advanced Services' edition)." }

Add-Type -Path (Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll')
$manager = New-Object Microsoft.Web.Administration.ServerManager
$pool = $manager.ApplicationPools[$SiteName]
$upgrade = $null -ne $pool

# Nabu checks its email settings when it starts, and does not start without a way to send email; say so now rather
# than after waiting for a site that cannot start. An upgrade keeps the settings the site has.
$keepsEmail = $upgrade -and ((Get-PoolVariable $pool 'Email__Provider') -or (Get-PoolVariable $pool 'Authentication__Microsoft__ClientId'))
if (-not $SmtpHost -and -not $EntraClientId -and -not $keepsEmail) {
    throw 'Nabu sends email (invitations, password resets, notifications) and does not start without a way to: give your mail server (-SmtpHost, with -EmailFrom and, if it needs them, -SmtpUsername and -SmtpPassword), or sign-in with Microsoft (-EntraTenantId, -EntraClientId, -EntraCertificateThumbprint) with -EmailFrom naming the mailbox that sends through Microsoft Graph.'
}
if (-not $EmailFrom -and -not ($upgrade -and (Get-PoolVariable $pool 'Email__FromAddress'))) {
    throw 'Give -EmailFrom, the address Nabu sends email from: Nabu does not start without it.'
}
if (-not $SmtpHost -and $EntraClientId -and -not $EmailFrom -and -not ($upgrade -and (Get-PoolVariable $pool 'Email__Graph__SenderUserIdOrUpn'))) {
    throw 'With sign-in with Microsoft and no -SmtpHost, Nabu sends email through Microsoft Graph: give -EmailFrom, the mailbox that sends (see docs/microsoft-setup.md).'
}

if ($upgrade) {
    Write-Step "Stopping the site to upgrade it"
    if ($pool.State -ne [Microsoft.Web.Administration.ObjectState]::Stopped) {
        [void] $pool.Stop()
        $deadline = (Get-Date).AddSeconds(60)
        while ($pool.State -ne [Microsoft.Web.Administration.ObjectState]::Stopped -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 1 }
    }
}

Write-Step "Copying the application to $AppPath"
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ("nabu-" + [Guid]::NewGuid().ToString('N'))
try {
    Expand-Archive -Path $PackagePath -DestinationPath $staging
    if (-not (Test-Path (Join-Path $staging 'Nabu.Web.dll'))) { throw "$PackagePath is not a Nabu package: it has no Nabu.Web.dll." }
    New-Item -ItemType Directory -Path $AppPath -Force | Out-Null
    & robocopy.exe $staging $AppPath /MIR /NFL /NDL /NJH /NJS /NP /R:5 /W:2 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying the application failed (robocopy exit code $LASTEXITCODE). Is a file in $AppPath open?" }
}
finally {
    Remove-Item -Path $staging -Recurse -Force -ErrorAction SilentlyContinue
}
foreach ($folder in 'blobs', 'backups', 'logs') {
    New-Item -ItemType Directory -Path (Join-Path $DataPath $folder) -Force | Out-Null
}

Write-Step 'Creating the application pool'
if (-not $upgrade) {
    # Created stopped: the site starts once its databases exist, at the end.
    $pool = $manager.ApplicationPools.Add($SiteName)
    $pool.AutoStart = $false
}
$pool.ManagedRuntimeVersion = ''
$pool.ProcessModel.IdentityType = [Microsoft.Web.Administration.ProcessModelIdentityType]::ApplicationPoolIdentity
$pool.ProcessModel.LoadUserProfile = $true
$pool.ProcessModel.IdleTimeout = [TimeSpan]::Zero

$encryptionKey = Get-PoolVariable $pool 'Storage__Encryption__Key'
if ($EncryptFiles -and -not $encryptionKey) {
    $bytes = New-Object byte[] 32
    $random = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) } finally { $random.Dispose() }
    $encryptionKey = [Convert]::ToBase64String($bytes)
}

$publicUrl = if ($Port -eq 443) { "https://$HostName" } else { "https://${HostName}:$Port" }
$settings = [ordered] @{
    'ASPNETCORE_ENVIRONMENT'          = 'Production'
    'ConnectionStrings__Default'      = Get-ConnectionString $Database
    'ConnectionStrings__Audit'        = Get-ConnectionString $AuditDatabase
    'PublicBaseUrl'                   = $publicUrl
    'Storage__LocalDisk__RootPath'    = Join-Path $DataPath 'blobs'
    'Backup__Path'                    = Join-Path $DataPath 'backups'
    'Authentication__Microsoft__Enabled' = if ($EntraClientId) { 'true' } else { 'false' }
}
if ($EntraClientId) {
    $settings['Authentication__Microsoft__TenantId'] = $EntraTenantId
    $settings['Authentication__Microsoft__ClientId'] = $EntraClientId
    $settings['Authentication__Microsoft__Certificate__Thumbprint'] = $entraCertificate.Thumbprint
    $settings['Authentication__Microsoft__Certificate__StoreLocation'] = 'LocalMachine'
}
# Email: SMTP when -SmtpHost is given, else Microsoft Graph through the app registration of sign-in with Microsoft.
if ($SmtpHost) {
    $settings['Email__Provider'] = 'Smtp'
    $settings['Email__Smtp__Host'] = $SmtpHost
    $settings['Email__Smtp__Port'] = [string] $SmtpPort
    $settings['Email__Smtp__Security'] = $SmtpSecurity
    if ($SmtpUsername) { $settings['Email__Smtp__Username'] = $SmtpUsername }
    if ($SmtpPassword) { $settings['Email__Smtp__Password'] = [Net.NetworkCredential]::new('', $SmtpPassword).Password }
}
elseif ($EntraClientId) {
    $settings['Email__Provider'] = 'Graph'
    if ($EmailFrom) { $settings['Email__Graph__SenderUserIdOrUpn'] = $EmailFrom }
}
if ($EmailFrom) { $settings['Email__FromAddress'] = $EmailFrom }
if ($encryptionKey) {
    $settings['Storage__Encryption__Enabled'] = 'true'
    $settings['Storage__Encryption__Key'] = $encryptionKey
}
if (-not $TesseractPath) {
    $candidate = Join-Path $env:ProgramFiles 'Tesseract-OCR\tesseract.exe'
    if (Test-Path $candidate) { $TesseractPath = $candidate }
}
if ($TesseractPath) { $settings['Redaction__Ocr__Command'] = $TesseractPath }
if (-not $ChromiumPath) {
    foreach ($candidate in (Join-Path ${env:ProgramFiles(x86)} 'Microsoft\Edge\Application\msedge.exe'), (Join-Path $env:ProgramFiles 'Microsoft\Edge\Application\msedge.exe')) {
        if (Test-Path $candidate) { $ChromiumPath = $candidate; break }
    }
}
if ($ChromiumPath) { $settings['Export__ChromiumExecutablePath'] = $ChromiumPath }
if ($PSBoundParameters.ContainsKey('ProxyMode')) {
    # DEP-02 (DEP-18): the client's address is taken from the proxy's header only when the proxy's own networks send
    # it; never from every network of this computer, which is what Proxy:AutoDetectNetworks (made for Docker) does.
    foreach ($existing in @($pool.GetCollection('environmentVariables'))) {
        $existingName = [string] $existing['name']
        if ($existingName -like 'Proxy__KnownNetworks__*') { Remove-PoolVariable $pool $existingName }
    }
    $settings['Proxy__Mode'] = $ProxyMode
    $settings['Proxy__AutoDetectNetworks'] = 'false'
    if ($ProxyMode -ne 'None') {
        for ($i = 0; $i -lt $ProxyNetworks.Count; $i++) { $settings["Proxy__KnownNetworks__$i"] = $ProxyNetworks[$i] }
    }
}
foreach ($name in $settings.Keys) { Save-PoolVariable $pool $name $settings[$name] }
# v1 renamed Storage:RootPath; an upgraded server keeps its files where they are under the new name.
Remove-PoolVariable $pool 'Storage__RootPath'

Write-Step 'Creating the HTTPS site'
$site = $manager.Sites[$SiteName]
$https = $null
if ($null -ne $site) { $https = $site.Bindings | Where-Object { $_.Protocol -eq 'https' } | Select-Object -First 1 }
# DEP-02: IIS answers Nabu's name only on this address. An upgrade keeps the address the site has, so it never cuts
# people off, unless -BindingAddress is given.
$address = $BindingAddress
if ($null -ne $https -and -not $PSBoundParameters.ContainsKey('BindingAddress') -and $https.BindingInformation -match '^(\*|\[[^\]]+\]|[^:]+):') {
    $address = $Matches[1]
}
$binding = "${address}:${Port}:$HostName"
if ($null -eq $site) {
    $site = $manager.Sites.Add($SiteName, $binding, $AppPath, $siteCertificate.GetCertHash(), 'My', [Microsoft.Web.Administration.SslFlags]::Sni)
    $site.ServerAutoStart = $false
}
else {
    $site.Applications['/'].VirtualDirectories['/'].PhysicalPath = $AppPath
    if ($null -eq $https) {
        [void] $site.Bindings.Add($binding, $siteCertificate.GetCertHash(), 'My', [Microsoft.Web.Administration.SslFlags]::Sni)
    }
    else {
        $https.BindingInformation = $binding
        $https.CertificateHash = $siteCertificate.GetCertHash()
        $https.CertificateStoreName = 'My'
    }
}
$site.Applications['/'].ApplicationPoolName = $SiteName
$site.Applications['/'].SetAttributeValue('preloadEnabled', $true)
$manager.CommitChanges()

Write-Step 'Giving the site access to its folders'
& icacls.exe $AppPath /grant "${identity}:(OI)(CI)RX" /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls could not give $identity access to $AppPath." }
& icacls.exe $DataPath /grant "${identity}:(OI)(CI)M" /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls could not give $identity access to $DataPath." }
if ($entraCertificate) { Grant-PrivateKey $entraCertificate $identity }

# DEP-09: SQL Server writes its own part of a backup, so its service needs the backup folder when it runs here.
$sqlHost = ($SqlServer -split '[\\,]')[0]
if (@('localhost', '.', '(local)', '127.0.0.1', $env:COMPUTERNAME) -contains $sqlHost) {
    $sqlService = [string] (Invoke-Sql "SELECT TOP (1) service_account FROM sys.dm_server_services WHERE filename LIKE '%sqlservr.exe%'")
    if ($sqlService) {
        & icacls.exe (Join-Path $DataPath 'backups') /grant "${sqlService}:(OI)(CI)M" /Q | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "SQL Server's service account ($sqlService) could not be given access to $(Join-Path $DataPath 'backups'); backups need it (docs/install-windows.md)." }
    }
}

Write-Step "Creating Nabu's databases and the site's database login"
$provision = @{
    'ConnectionStrings__Admin'   = Get-ConnectionString 'master'
    'ConnectionStrings__Default' = $settings['ConnectionStrings__Default']
    'ConnectionStrings__Audit'   = $settings['ConnectionStrings__Audit']
    'Database__AppLogin'         = $SqlLogin
}
foreach ($name in $provision.Keys) { [Environment]::SetEnvironmentVariable($name, $provision[$name], 'Process') }
Push-Location $AppPath
try {
    & $dotnet (Join-Path $AppPath 'Nabu.Web.dll') db provision
    if ($LASTEXITCODE -ne 0) { throw "Provisioning the databases failed (exit code $LASTEXITCODE); its messages are above." }
}
finally {
    Pop-Location
    foreach ($name in $provision.Keys) { [Environment]::SetEnvironmentVariable($name, $null, 'Process') }
}

Write-Step 'Applying the database changes (--migrate-only)'
# DEP-02, DEP-05: with the site's own settings, as you. A long upgrade then shows its progress and any error here,
# rather than holding up the site's first start; the site finds nothing left to do when it starts.
$siteSettings = @{}
foreach ($variable in @($pool.GetCollection('environmentVariables'))) { $siteSettings[[string] $variable['name']] = [string] $variable['value'] }
foreach ($name in $siteSettings.Keys) { [Environment]::SetEnvironmentVariable($name, $siteSettings[$name], 'Process') }
Push-Location $AppPath
try {
    & $dotnet (Join-Path $AppPath 'Nabu.Web.dll') --migrate-only
    if ($LASTEXITCODE -ne 0) { throw "Applying the database changes failed (exit code $LASTEXITCODE); its messages are above. The site was not started." }
}
finally {
    Pop-Location
    foreach ($name in $siteSettings.Keys) { [Environment]::SetEnvironmentVariable($name, $null, 'Process') }
}

Write-Step 'Starting the site'
$started = Get-Date
$manager = New-Object Microsoft.Web.Administration.ServerManager
$pool = $manager.ApplicationPools[$SiteName]
$site = $manager.Sites[$SiteName]
$pool.AutoStart = $true
# Background jobs (guide generation, email, clean-up) run in the site: it starts with IIS and never idles out.
$pool.StartMode = [Microsoft.Web.Administration.StartMode]::AlwaysRunning
$site.ServerAutoStart = $true
$manager.CommitChanges()
if ($pool.State -ne [Microsoft.Web.Administration.ObjectState]::Started) { [void] $pool.Start() }
if ($site.State -ne [Microsoft.Web.Administration.ObjectState]::Started) { [void] $site.Start() }

# DEP-02: Nabu is asked by its name on the address IIS answers on, so this works before cloudflared or the proxy is
# set up, wherever the name leads, and with a certificate only cloudflared or the proxy trusts (such as a Cloudflare
# origin certificate): this checks that Nabu answers on this computer, not who signed its certificate, which was
# checked above. curl.exe comes with Windows Server 2019 and later; without it, the name is used.
$ready = "$publicUrl/health/ready"
$probeAddress = if ($address -eq '*') { '127.0.0.1' } else { $address -replace '^\[|\]$', '' }
$curl = Join-Path $env:windir 'System32\curl.exe'
$hasCurl = Test-Path $curl -PathType Leaf
$deadline = (Get-Date).AddSeconds($ReadyTimeoutSeconds)
$isReady = $false
while (-not $isReady -and (Get-Date) -lt $deadline) {
    if ($hasCurl) {
        $status = & $curl --silent --insecure --max-time 15 --output NUL --write-out '%{http_code}' --resolve "${HostName}:${Port}:$probeAddress" $ready
        $isReady = $LASTEXITCODE -eq 0 -and "$status" -eq '200'
    }
    else {
        try { $isReady = (Invoke-WebRequest -Uri $ready -UseBasicParsing -TimeoutSec 15).StatusCode -eq 200 }
        catch { $isReady = $false }
    }
    if (-not $isReady) { Start-Sleep -Seconds 3 }
}
if (-not $isReady) {
    Write-Warning "Nabu did not answer $ready on $probeAddress within $ReadyTimeoutSeconds seconds. Look in the Application event log (source 'IIS AspNetCore Module V2' and '.NET Runtime'), and see docs/install-windows.md, 'When it does not start'."
    exit 1
}

Write-Host ''
Write-Host "Nabu is running at $publicUrl, and IIS answers it on $address." -ForegroundColor Green
if ($address -eq '*') {
    Write-Warning "IIS answers Nabu on every address of this computer. To let people in only through cloudflared or a reverse proxy, run this script again with -BindingAddress 127.0.0.1 or an internal address (docs/install-windows.md)."
}
elseif (-not (Get-PoolVariable $pool 'Proxy__Mode')) {
    Write-Host "People reach it through cloudflared on this computer or a reverse proxy: set that up, and run this script again with -ProxyMode so that Nabu sees their addresses (docs/install-windows.md)."
}
$code = Get-SetupCode $started
if ($code) {
    Write-Host "To create the first account (the workspace owner), open $publicUrl/Setup and enter the one-time setup code $code"
    Write-Host 'The code is also in the Application event log, and a new one is made each time Nabu starts until the account exists.'
}
if ($encryptionKey -and $EncryptFiles) {
    Write-Host ''
    Write-Warning "Stored files are encrypted. Keep a copy of the key somewhere safe, apart from the backups: nothing opens the files without it. It is the Storage__Encryption__Key variable of the '$SiteName' application pool (IIS Manager, Application Pools, $SiteName, Advanced Settings, Environment Variables... or applicationHost.config)."
}
