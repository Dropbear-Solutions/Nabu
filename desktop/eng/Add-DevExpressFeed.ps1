<#
.SYNOPSIS
    DSK-14 (ADR 0068): adds an organisation's private DevExpress NuGet feed to desktop/nuget.config, for DevExpress.*
    packages only, in the CI runner's copy. Without it the DevExpress packages come from nuget.org.

.NOTES
    The feed address holds a key: CI passes it from the DEVEXPRESS_NUGET_FEED secret in the DEVEXPRESS_NUGET_FEED
    environment variable. This script never prints it, and the changed nuget.config must never be committed.
#>
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$feed = $env:DEVEXPRESS_NUGET_FEED
if (-not $feed) {
    Write-Host 'DEVEXPRESS_NUGET_FEED is not set: DevExpress packages come from nuget.org.'
    return
}

if (-not $feed.StartsWith('https://')) {
    throw 'The DevExpress feed must be an https address.'
}

$path = Join-Path $PSScriptRoot '..\nuget.config'
[xml] $config = Get-Content $path -Raw

$source = $config.CreateElement('add')
$source.SetAttribute('key', 'DevExpress')
$source.SetAttribute('value', $feed)
$config.configuration.packageSources.AppendChild($source) | Out-Null

$mapping = $config.CreateElement('packageSource')
$mapping.SetAttribute('key', 'DevExpress')
$pattern = $config.CreateElement('package')
$pattern.SetAttribute('pattern', 'DevExpress.*')
$mapping.AppendChild($pattern) | Out-Null
$config.configuration.packageSourceMapping.AppendChild($mapping) | Out-Null

$config.Save((Resolve-Path $path))
Write-Host 'Added the DevExpress feed for DevExpress.* packages.'
