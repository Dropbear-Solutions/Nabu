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
      3. checks SQL Server, with Full-Text Search, or Azure SQL Database (ADR 0086);
      4. copies the application from the package into -AppPath, with the site stopped;
      5. creates Nabu's databases and gives the site's own Windows identity (IIS APPPOOL\<SiteName>) its login, with
         no password anywhere (ADR 0023: the site may only add to the audit log, never change it); with
         -SqlAuthentication SqlPassword, as on Azure SQL Database, the site has a SQL login of its own instead, whose
         password is kept only as the pool's environment variable;
      6. creates the application pool and the HTTPS site, writes Nabu's settings to appsettings.Production.json in
         -AppPath and keeps the secrets (the SMTP password, the encryption key) only as the pool's environment
         variables; IIS answers Nabu's name only on -BindingAddress, this computer (127.0.0.1) unless you give another;
      7. installs Playwright's Chromium for PDF export when the server has no Microsoft Edge and no -ChromiumPath is
         given (or with -InstallChromium), from the Playwright driver in the package, into -BrowsersPath;
      8. applies the database changes (--migrate-only), then starts the site and waits until /health/ready answers.

    People reach Nabu through cloudflared on this computer or through a reverse proxy, as with Docker (-ProxyMode).
    Your data (screenshots, backups) is kept in -DataPath, which an upgrade never touches. The package and the Hosting
    Bundle installer are files you give it; the only download is Playwright's Chromium (step 7), so on a server without
    internet access (DEP-12) install Edge or give -ChromiumPath. See docs/install-windows.md.

.EXAMPLE
    .\Install-Nabu.ps1 -PackagePath .\nabu-0.5.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A... -ProxyMode Cloudflare `
        -SmtpHost smtp.example.com -EmailFrom nabu@example.com -SmtpUsername nabu -SmtpPassword (Read-Host -AsSecureString)

.EXAMPLE
    .\Install-Nabu.ps1 -PackagePath .\nabu-0.5.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A... `
        -SqlServer 'localhost\SQLEXPRESS' -HostingBundlePath .\dotnet-hosting-10.0.0-win.exe -EncryptFiles `
        -BindingAddress 10.0.0.5 -ProxyMode Nginx -ProxyNetworks 10.0.0.10/32 `
        -EntraTenantId 72f9... -EntraClientId 0b3c... -EntraCertificateThumbprint 9D1E... -EmailFrom nabu@example.com

.EXAMPLE
    # Azure SQL Database (ADR 0086): make the server and both databases first (docs/install.md, "Azure SQL Database").
    .\Install-Nabu.ps1 -PackagePath .\nabu-0.5.0-win-x64.zip -HostName nabu.example.com -CertificateThumbprint 3F2A... `
        -SqlServer nabu-sql.database.windows.net -SqlAdminCredential (Get-Credential -Message 'Azure SQL server admin') `
        -SmtpHost smtp.example.com -EmailFrom nabu@example.com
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

    # The SQL Server instance, for example localhost, localhost\SQLEXPRESS or sql01.example.com,1433, or an Azure SQL
    # server, for example nabu-sql.database.windows.net.
    [string] $SqlServer = 'localhost',

    # ADR 0086: the SQL login this script signs in to SQL Server as, to check it and to create Nabu's databases and login:
    # Azure SQL's server admin, for example. Without it, Windows authentication as you. Never stored.
    [PSCredential] $SqlAdminCredential,

    # How the site signs in to SQL Server: Windows (the site's own Windows identity, no password anywhere) or
    # SqlPassword (a SQL login of its own, which SQL Server must allow: always so on Azure SQL Database, where Windows
    # authentication does not exist). The default is Windows, SqlPassword on Azure SQL Database; an upgrade keeps how
    # the site signs in unless you give this.
    [ValidateSet('Windows', 'SqlPassword')]
    [string] $SqlAuthentication,

    [ValidatePattern('^[A-Za-z0-9_]{1,100}$')]
    [string] $Database = 'Nabu',

    [ValidatePattern('^[A-Za-z0-9_]{1,100}$')]
    [string] $AuditDatabase = 'NabuAudit',

    # The Windows login the site signs in to SQL Server with. The default, the site's own identity, works when SQL
    # Server runs on this computer; for another computer use this computer's account (DOMAIN\NAME$) or a gMSA.
    # With -SqlAuthentication SqlPassword, the name of the site's SQL login: nabu_app unless you give another.
    [string] $SqlLogin = '',

    # With -SqlAuthentication SqlPassword, the SQL login's password. A new one is made on the first install when not
    # given, and an upgrade keeps the one the site has; giving one changes the login's password. A SecureString:
    # -SqlPassword (Read-Host -AsSecureString).
    [SecureString] $SqlPassword,

    # Trust SQL Server's certificate without checking it: right for SQL Server on this computer, which makes its own.
    # Not trusted unchecked by default for Azure SQL (*.database.windows.net), whose certificates are publicly trusted.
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

    # A Chromium-based browser for PDF export (EXP-01). Without it, Microsoft Edge is used when it is installed, and
    # Playwright's Chromium is installed when it is not (DEP-02, ADR 0052).
    [string] $ChromiumPath = '',

    # Install Playwright's Chromium for PDF export even when Microsoft Edge is installed. An install that has it keeps it.
    [switch] $InstallChromium,

    # Where Playwright's Chromium goes: a folder beside -AppPath (C:\Nabu\playwright by default), which an upgrade keeps.
    [string] $BrowsersPath = '',

    # How long to wait for the site to answer /health/ready after it starts.
    [ValidateRange(10, 3600)]
    [int] $ReadyTimeoutSeconds = 300
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

function Test-AzureSqlName([string] $Server) {
    # Azure SQL Database and Managed Instance names, in Azure's public, US Government and China clouds.
    $name = ($Server -replace '^tcp:', '' -split ',')[0]
    return $name -match '\.database\.(windows\.net|usgovcloudapi\.net|chinacloudapi\.cn)$'
}
$ProgressPreference = 'SilentlyContinue'
# Read by Get-ConnectionString.
$script:TrustSqlCertificate = $TrustServerCertificate
if (-not $PSBoundParameters.ContainsKey('TrustServerCertificate') -and (Test-AzureSqlName $SqlServer)) { $script:TrustSqlCertificate = $false }
# How the site signs in, and with what (decided below, after the site's settings are read); read by Get-ConnectionString.
$script:SiteSqlAuthentication = 'Windows'
$script:SiteSqlLogin = ''
$script:SiteSqlPassword = ''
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

function Get-ConnectionString([string] $Catalog, [switch] $Admin) {
    # The site's connection (-Admin: this script's, as you or -SqlAdminCredential), to $Catalog.
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = $SqlServer
    $builder['Initial Catalog'] = $Catalog
    if ($Admin -and $SqlAdminCredential) {
        $builder['User ID'] = $SqlAdminCredential.UserName
        $builder['Password'] = $SqlAdminCredential.GetNetworkCredential().Password
    }
    elseif (-not $Admin -and $script:SiteSqlAuthentication -eq 'SqlPassword') {
        $builder['User ID'] = $script:SiteSqlLogin
        $builder['Password'] = $script:SiteSqlPassword
    }
    else {
        $builder['Integrated Security'] = $true
    }
    $builder['Encrypt'] = $true
    $builder['TrustServerCertificate'] = $script:TrustSqlCertificate
    # Azure SQL can take a while to wake a serverless database, and moves databases between machines (ADR 0086).
    if (Test-AzureSqlName $SqlServer) { $builder['Connect Timeout'] = 60 }
    return $builder.ConnectionString
}

function New-SqlPassword {
    # 32 random characters of letters, digits, "-" and "_", none of which a connection string has to quote, with
    # upper and lower case letters and digits always among them (SQL Server's and Azure SQL's password policy).
    $bytes = New-Object byte[] 24
    $random = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) } finally { $random.Dispose() }
    return 'Nb7' + ([Convert]::ToBase64String($bytes) -replace '\+', '-' -replace '/', '_')
}

function Invoke-Sql([string] $Query) {
    $connection = New-Object System.Data.SqlClient.SqlConnection (Get-ConnectionString 'master' -Admin)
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

# DEP-02 (ADR 0052, amended): the settings this script manages. Those that are not secret go to
# appsettings.Production.json; earlier versions of the script kept them as the pool's environment variables, from where
# an upgrade moves them. Variables you added to the pool yourself stay there.
$script:ManagedSettings = @(
    'ConnectionStrings__Default', 'ConnectionStrings__Audit', 'PublicBaseUrl', 'Storage__LocalDisk__RootPath', 'Backup__Path',
    'Authentication__Microsoft__Enabled', 'Authentication__Microsoft__TenantId', 'Authentication__Microsoft__ClientId',
    'Authentication__Microsoft__Certificate__Thumbprint', 'Authentication__Microsoft__Certificate__StoreLocation',
    'Email__Provider', 'Email__FromAddress', 'Email__Smtp__Host', 'Email__Smtp__Port', 'Email__Smtp__Security',
    'Email__Smtp__Username', 'Email__Graph__SenderUserIdOrUpn', 'Storage__Encryption__Enabled', 'Redaction__Ocr__Command',
    'Export__ChromiumExecutablePath', 'Proxy__Mode', 'Proxy__AutoDetectNetworks')

function Test-ManagedSetting([string] $Name) {
    return ($script:ManagedSettings -contains $Name) -or ($Name -like 'Proxy__KnownNetworks__*')
}

function Test-PoolOnlySetting([string] $Name, [string] $Value) {
    # Secrets never go in the file: a setting named like one (the rule of eng/check-config-secrets.py), or a connection
    # string with a password. Neither do the variables .NET and Playwright read from the environment itself.
    if ($Name -match '^(ASPNETCORE|DOTNET|PLAYWRIGHT|OTEL)_') { return $true }
    if (($Name -split '__')[-1] -match '(secret|password|passwd|pwd|token|apikey|api_key|privatekey|private_key|credential|^key$|connectionstring)') { return $true }
    return ($Name -like 'ConnectionStrings__*' -and $Value -match '(password|pwd)\s*=\s*[^;\s]')
}

function Add-FlatSetting($Settings, [string] $Name, $Node) {
    if ($Node -is [System.Management.Automation.PSCustomObject]) {
        foreach ($property in $Node.PSObject.Properties) {
            $child = if ($Name) { "${Name}__$($property.Name)" } else { $property.Name }
            Add-FlatSetting $Settings $child $property.Value
        }
    }
    elseif ($Node -is [System.Array]) {
        for ($i = 0; $i -lt $Node.Count; $i++) { Add-FlatSetting $Settings "${Name}__$i" $Node[$i] }
    }
    elseif ($Node -is [bool]) { $Settings[$Name] = $Node.ToString().ToLowerInvariant() }
    elseif ($null -ne $Node) { $Settings[$Name] = [string] $Node }
}

function Read-SettingsFile([string] $Path) {
    # appsettings.Production.json as environment-variable names (Section__Key), in the file's order.
    $settings = [ordered] @{}
    if (Test-Path $Path -PathType Leaf) {
        try { $json = [System.IO.File]::ReadAllText($Path) | ConvertFrom-Json }
        catch { throw "$Path is not plain JSON (comments are not allowed in it): $($_.Exception.Message)" }
        Add-FlatSetting $settings '' $json
    }
    return $settings
}

function Convert-ListSection($Node) {
    # Sections whose keys are 0, 1, 2... become JSON arrays, as people write lists in appsettings files. Changed in place,
    # and built with List.ToArray(): Windows PowerShell writes an array returned from a function as {"value", "Count"}.
    foreach ($key in @($Node.Keys)) {
        $child = $Node[$key]
        if ($child -isnot [System.Collections.Specialized.OrderedDictionary]) { continue }
        Convert-ListSection $child
        $keys = @($child.Keys)
        $isList = $keys.Count -gt 0
        for ($i = 0; $i -lt $keys.Count -and $isList; $i++) { $isList = [string] $keys[$i] -eq [string] $i }
        if ($isList) {
            $list = New-Object 'System.Collections.Generic.List[object]'
            foreach ($item in $keys) { $list.Add($child[$item]) }
            $Node[$key] = $list.ToArray()
        }
    }
}

function ConvertTo-SettingsJson($Settings) {
    $root = [ordered] @{}
    foreach ($name in $Settings.Keys) {
        $parts = $name -split '__'
        $node = $root
        for ($i = 0; $i -lt $parts.Count - 1; $i++) {
            if (-not $node.Contains($parts[$i])) { $node[$parts[$i]] = [ordered] @{} }
            $node = $node[$parts[$i]]
            if ($node -isnot [System.Collections.Specialized.OrderedDictionary]) { throw "The setting $name cannot be written: $($parts[0..$i] -join '__') has a value of its own." }
        }
        $node[$parts[-1]] = $Settings[$name]
    }
    Convert-ListSection $root
    return ConvertTo-Json -InputObject $root -Depth 32
}

function Install-PlaywrightChromium([string] $Application, [string] $Folder) {
    # EXP-01: the headless Chromium that Nabu prints PDFs with, installed by the Playwright driver published with the app
    # (the program playwright.ps1 runs; that script needs PowerShell 7). It downloads from Playwright's servers.
    $node = Join-Path $Application '.playwright\node\win32_x64\node.exe'
    $cli = Join-Path $Application '.playwright\package\cli.js'
    if (-not (Test-Path $node -PathType Leaf) -or -not (Test-Path $cli -PathType Leaf)) {
        Write-Warning "The package has no Playwright driver for Windows ($node), so Playwright's Chromium cannot be installed."
        return $false
    }
    New-Item -ItemType Directory -Path $Folder -Force | Out-Null
    $previous = $env:PLAYWRIGHT_BROWSERS_PATH
    $env:PLAYWRIGHT_BROWSERS_PATH = $Folder
    try {
        & $node $cli install --only-shell chromium
        $installed = $LASTEXITCODE -eq 0
    }
    finally {
        $env:PLAYWRIGHT_BROWSERS_PATH = $previous
    }
    if (-not $installed) {
        Write-Warning "Playwright's Chromium could not be installed (exit code $LASTEXITCODE; the messages are above). On a server without internet access, install Microsoft Edge or give -ChromiumPath."
    }
    return $installed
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
    # ADR 0086: 5 is Azure SQL Database and 8 Azure SQL Managed Instance, always the newest engine, with Full-Text Search.
    $engineEdition = [int] (Invoke-Sql "SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)")
    $version = [string] (Invoke-Sql "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS nvarchar(10))")
    $fullText = if ($engineEdition -in 5, 8) { 1 } else { [int] (Invoke-Sql "SELECT CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS int)") }
}
catch {
    $who = if ($SqlAdminCredential) { "the SQL login $($SqlAdminCredential.UserName)" } else { "$env:USERDOMAIN\$env:USERNAME with Windows authentication" }
    throw "SQL Server $SqlServer cannot be reached as ${who}: $($_.Exception.Message). Run this script as a SQL Server administrator, or give an administrator's SQL login with -SqlAdminCredential."
}
$azureSqlDatabase = $engineEdition -eq 5
if ($engineEdition -notin 5, 8 -and [int] $version -lt 15) { throw "Nabu needs SQL Server 2019 or later; $SqlServer is version $version." }
if ($fullText -ne 1) { throw "Full-Text Search is not installed on $SqlServer. Add the 'Full-Text and Semantic Extractions for Search' feature (SQL Server Express: the 'Express with Advanced Services' edition)." }
if ($azureSqlDatabase) {
    # Nabu does not create the databases on Azure SQL Database: their service tier sets their price (ADR 0086).
    foreach ($name in $Database, $AuditDatabase) {
        if ([int] (Invoke-Sql "SELECT COUNT(*) FROM sys.databases WHERE name = N'$name'") -eq 0) {
            throw "The database $name does not exist on the Azure SQL server $SqlServer. Create $Database and $AuditDatabase first, with the service tier you choose (docs/install.md, 'Azure SQL Database'), and run this script again."
        }
    }
}

Add-Type -Path (Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll')
$manager = New-Object Microsoft.Web.Administration.ServerManager
$pool = $manager.ApplicationPools[$SiteName]
$upgrade = $null -ne $pool

# The settings the site has: its appsettings.Production.json (read now, as copying the new version replaces the
# folder), then what earlier versions of this script kept as the pool's environment variables, which win over the file.
$settingsFile = Join-Path $AppPath 'appsettings.Production.json'
$fileSettings = Read-SettingsFile $settingsFile
$existing = [ordered] @{}
foreach ($name in $fileSettings.Keys) { $existing[$name] = $fileSettings[$name] }
if ($upgrade) {
    foreach ($variable in @($pool.GetCollection('environmentVariables'))) { $existing[[string] $variable['name']] = [string] $variable['value'] }
}

# ADR 0086: how the site signs in to SQL Server. An upgrade keeps how it signs in, its SQL login and the login's password,
# unless told otherwise; Azure SQL Database has no Windows authentication.
$siteConnection = $null
# A site set up by hand to sign in with Microsoft Entra (a managed identity, install-windows.md) keeps its connection
# strings: this script does not sign in with Entra, so its database users are made with db provision, not here.
$keptEntra = [string] $existing['ConnectionStrings__Default'] -match '(?i)(^|;)\s*Authentication\s*=\s*"?Active\s*Directory'
if ($existing['ConnectionStrings__Default'] -and -not $keptEntra) {
    try { $siteConnection = New-Object System.Data.SqlClient.SqlConnectionStringBuilder ([string] $existing['ConnectionStrings__Default']) }
    catch { $siteConnection = $null }
}
$keptSqlLogin = $null -ne $siteConnection -and -not $siteConnection.IntegratedSecurity -and $siteConnection.UserID -and $siteConnection.Password
if ($SqlAuthentication) { $script:SiteSqlAuthentication = $SqlAuthentication }
elseif ($keptEntra) { $script:SiteSqlAuthentication = 'Entra' }
elseif ($keptSqlLogin -or $azureSqlDatabase) { $script:SiteSqlAuthentication = 'SqlPassword' }
if ($azureSqlDatabase -and $script:SiteSqlAuthentication -eq 'Windows') {
    throw 'Azure SQL Database has no Windows authentication: use -SqlAuthentication SqlPassword (the default there).'
}
if ($script:SiteSqlAuthentication -eq 'SqlPassword') {
    $script:SiteSqlLogin = if ($PSBoundParameters['SqlLogin']) { $SqlLogin } elseif ($keptSqlLogin) { $siteConnection.UserID } else { 'nabu_app' }
    if ($script:SiteSqlLogin -notmatch '^[A-Za-z_][A-Za-z0-9_]{0,127}$') { throw "-SqlLogin '$($script:SiteSqlLogin)' is not a SQL login name Nabu can use (letters, digits and _)." }
    if ($SqlAdminCredential -and $SqlAdminCredential.UserName -eq $script:SiteSqlLogin) { throw "The site must not sign in as SQL Server's administrator ($($script:SiteSqlLogin)): give -SqlLogin another name (ADR 0023)." }
    $script:SiteSqlPassword = if ($SqlPassword) { [Net.NetworkCredential]::new('', $SqlPassword).Password }
        elseif ($keptSqlLogin -and $siteConnection.UserID -eq $script:SiteSqlLogin) { $siteConnection.Password }
        else { New-SqlPassword }
    if ($script:SiteSqlPassword -match "[;'`"]") { throw '-SqlPassword must not contain ";" or quotes.' }
}

# Nabu checks its email settings when it starts, and does not start without a way to send email; say so now rather
# than after waiting for a site that cannot start. An upgrade keeps the settings the site has.
$keepsEmail = $upgrade -and ($existing['Email__Provider'] -or $existing['Authentication__Microsoft__ClientId'])
if (-not $SmtpHost -and -not $EntraClientId -and -not $keepsEmail) {
    throw 'Nabu sends email (invitations, password resets, notifications) and does not start without a way to: give your mail server (-SmtpHost, with -EmailFrom and, if it needs them, -SmtpUsername and -SmtpPassword), or sign-in with Microsoft (-EntraTenantId, -EntraClientId, -EntraCertificateThumbprint) with -EmailFrom naming the mailbox that sends through Microsoft Graph.'
}
if (-not $EmailFrom -and -not ($upgrade -and $existing['Email__FromAddress'])) {
    throw 'Give -EmailFrom, the address Nabu sends email from: Nabu does not start without it.'
}
if (-not $SmtpHost -and $EntraClientId -and -not $EmailFrom -and -not ($upgrade -and $existing['Email__Graph__SenderUserIdOrUpn'])) {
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
    # The settings file is not in the package; it is written again below, with what it held.
    & robocopy.exe $staging $AppPath /MIR /XF appsettings.Production.json /NFL /NDL /NJH /NJS /NP /R:5 /W:2 | Out-Null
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
    'ConnectionStrings__Default'      = if ($script:SiteSqlAuthentication -eq 'Entra') { [string] $existing['ConnectionStrings__Default'] } else { Get-ConnectionString $Database }
    'ConnectionStrings__Audit'        = if ($script:SiteSqlAuthentication -eq 'Entra') { [string] $existing['ConnectionStrings__Audit'] } else { Get-ConnectionString $AuditDatabase }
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
# v1 renamed Storage:RootPath; an upgraded server keeps its files where they are under the new name.
$removed = @('Storage__RootPath')

# EXP-01, DEP-02: PDFs are printed by a Chromium. -ChromiumPath if given; else Playwright's Chromium when asked for
# (-InstallChromium) or installed by this script before; else Microsoft Edge; else Playwright's Chromium, downloaded now.
if (-not $BrowsersPath) {
    $BrowsersPath = if ($existing['PLAYWRIGHT_BROWSERS_PATH']) { $existing['PLAYWRIGHT_BROWSERS_PATH'] } else { Join-Path (Split-Path $AppPath -Parent) 'playwright' }
}
$edge = $null
foreach ($candidate in (Join-Path ${env:ProgramFiles(x86)} 'Microsoft\Edge\Application\msedge.exe'), (Join-Path $env:ProgramFiles 'Microsoft\Edge\Application\msedge.exe')) {
    if (Test-Path $candidate) { $edge = $candidate; break }
}
$playwrightChromium = $false
if (-not $ChromiumPath -and ($InstallChromium -or $existing['PLAYWRIGHT_BROWSERS_PATH'] -or -not $edge)) {
    Write-Step "Installing Playwright's Chromium for PDF export in $BrowsersPath"
    $playwrightChromium = Install-PlaywrightChromium $AppPath $BrowsersPath
}
if ($playwrightChromium) {
    $settings['PLAYWRIGHT_BROWSERS_PATH'] = $BrowsersPath
    $removed += 'Export__ChromiumExecutablePath'
}
else {
    $removed += 'PLAYWRIGHT_BROWSERS_PATH'
    if (-not $ChromiumPath) { $ChromiumPath = $edge }
    if ($ChromiumPath) { $settings['Export__ChromiumExecutablePath'] = $ChromiumPath }
    else { Write-Warning 'There is no Chromium for PDF export, so PDF export will say it is not available; Word, HTML and Markdown exports work. Install Microsoft Edge or give -ChromiumPath, and run this script again.' }
}
if ($PSBoundParameters.ContainsKey('ProxyMode')) {
    # DEP-02 (DEP-18): the client's address is taken from the proxy's header only when the proxy's own networks send
    # it; never from every network of this computer, which is what Proxy:AutoDetectNetworks (made for Docker) does.
    foreach ($name in @($existing.Keys)) {
        if ($name -like 'Proxy__KnownNetworks__*') { $removed += $name }
    }
    $settings['Proxy__Mode'] = $ProxyMode
    $settings['Proxy__AutoDetectNetworks'] = 'false'
    if ($ProxyMode -ne 'None') {
        for ($i = 0; $i -lt $ProxyNetworks.Count; $i++) { $settings["Proxy__KnownNetworks__$i"] = $ProxyNetworks[$i] }
    }
}

# DEP-02 (ADR 0052, amended): Nabu's settings go to appsettings.Production.json, beside the app, which the site's
# identity can read; secrets, and what .NET and Playwright read from the environment, stay the pool's environment
# variables only (applicationHost.config, which only administrators can read). Settings an earlier version of this
# script kept in the pool move to the file; a secret found in the file moves to the pool.
foreach ($name in $removed) {
    $fileSettings.Remove($name)
    Remove-PoolVariable $pool $name
}
foreach ($variable in @($pool.GetCollection('environmentVariables'))) {
    $name = [string] $variable['name']
    $value = [string] $variable['value']
    if ((Test-ManagedSetting $name) -and -not (Test-PoolOnlySetting $name $value)) {
        $fileSettings[$name] = $value
        Remove-PoolVariable $pool $name
    }
}
foreach ($name in @($fileSettings.Keys)) {
    if (Test-PoolOnlySetting $name $fileSettings[$name]) {
        Write-Warning "$name is a secret: it was moved from appsettings.Production.json to the application pool's environment variables."
        Save-PoolVariable $pool $name $fileSettings[$name]
        $fileSettings.Remove($name)
    }
}
foreach ($name in $settings.Keys) {
    if (Test-PoolOnlySetting $name $settings[$name]) {
        Save-PoolVariable $pool $name $settings[$name]
        # Such as the connection strings, from the file to the pool, when the site moves to a SQL login of its own.
        $fileSettings.Remove($name)
    }
    else {
        $fileSettings[$name] = $settings[$name]
        Remove-PoolVariable $pool $name
    }
}
[System.IO.File]::WriteAllText($settingsFile, (ConvertTo-SettingsJson $fileSettings), (New-Object System.Text.UTF8Encoding $false))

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
if ($playwrightChromium) {
    & icacls.exe $BrowsersPath /grant "${identity}:(OI)(CI)RX" /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls could not give $identity access to $BrowsersPath." }
}
if ($entraCertificate) { Grant-PrivateKey $entraCertificate $identity }

# DEP-09: SQL Server writes its own part of a backup, so its service needs the backup folder when it runs here.
# (Azure SQL keeps its own backups: Nabu's backup records the time to restore them to, docs/backup.md.)
$sqlHost = ($SqlServer -split '[\\,]')[0]
if ($engineEdition -notin 5, 8 -and @('localhost', '.', '(local)', '127.0.0.1', $env:COMPUTERNAME) -contains $sqlHost) {
    $sqlService = [string] (Invoke-Sql "SELECT TOP (1) service_account FROM sys.dm_server_services WHERE filename LIKE '%sqlservr.exe%'")
    if ($sqlService) {
        & icacls.exe (Join-Path $DataPath 'backups') /grant "${sqlService}:(OI)(CI)M" /Q | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "SQL Server's service account ($sqlService) could not be given access to $(Join-Path $DataPath 'backups'); backups need it (docs/install-windows.md)." }
    }
}

if ($script:SiteSqlAuthentication -eq 'Entra') {
    Write-Step "The site signs in to SQL with Microsoft Entra: its connection strings are kept, and its database users were made with db provision (docs/install-windows.md)"
}
else {
Write-Step "Creating Nabu's databases and the site's database login"
$provision = @{
    'ConnectionStrings__Admin'   = Get-ConnectionString 'master' -Admin
    'ConnectionStrings__Default' = $settings['ConnectionStrings__Default']
    'ConnectionStrings__Audit'   = $settings['ConnectionStrings__Audit']
}
# With Windows authentication, the Windows login the site signs in as; a SQL login's name is in its connection string.
if ($script:SiteSqlAuthentication -eq 'Windows') { $provision['Database__AppLogin'] = $SqlLogin }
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
}

Write-Step 'Applying the database changes (--migrate-only)'
# DEP-02, DEP-05: with the site's own settings (appsettings.Production.json, read from the application folder, and the
# pool's variables), as you. A long upgrade then shows its progress and any error here, rather than holding up the
# site's first start; the site finds nothing left to do when it starts.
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
elseif (-not $fileSettings['Proxy__Mode']) {
    Write-Host "People reach it through cloudflared on this computer or a reverse proxy: set that up, and run this script again with -ProxyMode so that Nabu sees their addresses (docs/install-windows.md)."
}
if ($playwrightChromium) { Write-Host "PDFs are printed by Playwright's Chromium in $BrowsersPath." }
elseif ($ChromiumPath) { Write-Host "PDFs are printed by $ChromiumPath." }
Write-Host "Nabu's settings are in $settingsFile; its secrets are the '$SiteName' application pool's environment variables."
$code = Get-SetupCode $started
if ($code) {
    Write-Host "To create the first account (the workspace owner), open $publicUrl/Setup and enter the one-time setup code $code"
    Write-Host 'The code is also in the Application event log, and a new one is made each time Nabu starts until the account exists.'
}
if ($encryptionKey -and $EncryptFiles) {
    Write-Host ''
    Write-Warning "Stored files are encrypted. Keep a copy of the key somewhere safe, apart from the backups: nothing opens the files without it. It is the Storage__Encryption__Key variable of the '$SiteName' application pool (IIS Manager, Application Pools, $SiteName, Advanced Settings, Environment Variables... or applicationHost.config)."
}
