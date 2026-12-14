<#
.SYNOPSIS
Builds the MSI of the Windows agent (09c) for one brand: one MSI per culture (fr-FR, en-US).

.DESCRIPTION
Runs on Windows only (WiX needs msi.dll). Steps:
  1. publishes the agent and the tray client (win-x64, self-contained single file) stamped with the brand;
  2. downloads restic and rclone at the versions pinned in deploy/agent/tools.json and verifies their SHA-256
     (or takes the archives from -ToolsDirectory, verified all the same);
  3. signs the agent, the tray and the custom actions (Authenticode) when -CertificateThumbprint is given;
  4. builds installer/windows/Package/Agent.wixproj;
  5. signs the MSIs.
Without a certificate nothing is signed and Windows SmartScreen warns at installation.

The signing certificate is taken from the store of the current user (Cert:\CurrentUser\My) by its thumbprint: no
password ever appears on a command line. Import a PFX first, for example:
  Import-PfxCertificate -FilePath brand.pfx -CertStoreLocation Cert:\CurrentUser\My -Password $securePassword

.EXAMPLE
.\installer\windows\build-msi.ps1 -Version 0.9.0 -OutputDir artifacts\msi
.\installer\windows\build-msi.ps1 -BrandFile branding\acme\agent-brand.json -Version 0.9.0 -OutputDir out -CertificateThumbprint <sha1> -TimestampUrl <url>
#>
[CmdletBinding()]
param(
    [string]$BrandFile,
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$OutputDir,
    [string]$ToolsDirectory,
    [string]$CertificateThumbprint,
    [string]$TimestampUrl,
    # Reuses the payload of a previous run (same brand): only the MSI is rebuilt, for example with another version.
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$ProgressPreference = 'SilentlyContinue'

$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $BrandFile) { $BrandFile = Join-Path $Root 'branding\default\agent-brand.json' }
$BrandFile = (Resolve-Path $BrandFile).Path

if ($Version -notmatch '^([0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5})(-[0-9A-Za-z.-]+)?$') {
    throw '-Version must be SemVer x.y.z or x.y.z-pre (Windows Installer keeps x.y.z).'
}
$MsiVersion = $Matches[1]
if ($CertificateThumbprint -and $CertificateThumbprint -notmatch '^[0-9A-Fa-f]{40}$') { throw '-CertificateThumbprint must be a SHA-1 thumbprint.' }
if ($TimestampUrl -and $TimestampUrl -notmatch '^https?://[A-Za-z0-9.-]+(:[0-9]+)?(/[A-Za-z0-9._/-]*)?$') { throw '-TimestampUrl must be an http(s) address.' }

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path
$Payload = Join-Path $OutputDir 'payload'

function Invoke-Native([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File failed with exit code $LASTEXITCODE." }
}

# The brand file validated by the build itself (AgentBrandTask), then its binary name.
$distribution = Join-Path $Root 'deploy\agent\Agent.Distribution.proj'
$binary = (& dotnet msbuild $distribution -nologo "-getProperty:AgentBinaryName" "-p:AgentBrandFile=$BrandFile").Trim()
if ($LASTEXITCODE -ne 0 -or $binary -notmatch '^[a-z][a-z0-9-]{1,40}$') { throw "Invalid brand file $BrandFile." }
$productName = (& dotnet msbuild $distribution -nologo "-getProperty:AgentProductName" "-p:AgentBrandFile=$BrandFile").Trim()

$signtool = $null
if ($CertificateThumbprint) {
    if (-not (Test-Path "Cert:\CurrentUser\My\$CertificateThumbprint")) { throw "No certificate $CertificateThumbprint in Cert:\CurrentUser\My." }
    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName | Select-Object -Last 1
    if (-not $signtool) { throw 'signtool.exe not found (Windows SDK).' }
}

function Set-Signature([string[]]$Files) {
    if (-not $signtool) { return }
    $arguments = @('sign', '/fd', 'SHA256', '/s', 'My', '/sha1', $CertificateThumbprint, '/d', $productName)
    if ($TimestampUrl) { $arguments += @('/tr', $TimestampUrl, '/td', 'SHA256') }
    Invoke-Native $signtool.FullName ($arguments + $Files)
}

if (-not $SkipPublish) {
    if (Test-Path $Payload) { Remove-Item -Recurse -Force $Payload }
    New-Item -ItemType Directory -Path $Payload | Out-Null
    $publish = @('--configuration', 'Release', '--runtime', 'win-x64', '--self-contained',
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', '-p:DebugType=none',
        "-p:AgentBrandFile=$BrandFile", "-p:Version=$Version")
    Invoke-Native dotnet (@('publish', (Join-Path $Root 'src\BackupHub.Agent\BackupHub.Agent.csproj')) + $publish + @('--output', (Join-Path $OutputDir 'publish-agent')))
    Invoke-Native dotnet (@('publish', (Join-Path $Root 'src\BackupHub.Tray\BackupHub.Tray.csproj')) + $publish + @('-p:IncludeNativeLibrariesForSelfExtract=true', '--output', (Join-Path $OutputDir 'publish-tray')))
    Copy-Item (Join-Path $OutputDir "publish-agent\$binary.exe") $Payload
    Copy-Item (Join-Path $OutputDir "publish-tray\$binary-tray.exe") $Payload

    # restic and rclone at the pinned versions, SHA-256 verified before anything is packaged (SECURITY.md S8).
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $tools = Get-Content (Join-Path $Root 'deploy\agent\tools.json') -Raw | ConvertFrom-Json
    foreach ($name in @('restic', 'rclone')) {
        $asset = $tools.$name.assets.'win-x64'
        $archiveName = $asset.url.Substring($asset.url.LastIndexOf('/') + 1)
        $archive = Join-Path $OutputDir $archiveName
        if ($ToolsDirectory) {
            Copy-Item (Join-Path $ToolsDirectory $archiveName) $archive
        } else {
            Invoke-WebRequest -Uri $asset.url -OutFile $archive -UseBasicParsing
        }
        $actual = (Get-FileHash -Algorithm SHA256 $archive).Hash.ToLowerInvariant()
        if ($actual -ne $asset.sha256) { throw "SHA-256 mismatch for ${archiveName}: expected $($asset.sha256), got $actual." }
        $zip = [System.IO.Compression.ZipFile]::OpenRead($archive)
        try {
            $entry = $zip.GetEntry($asset.entry)
            if (-not $entry) { throw "$archiveName does not contain $($asset.entry)." }
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $Payload "$name.exe"), $true)
        } finally { $zip.Dispose() }
    }

    Set-Signature @((Join-Path $Payload "$binary.exe"), (Join-Path $Payload "$binary-tray.exe"))
}

# The custom actions first, so that they are signed before WiX embeds them.
$customActions = Join-Path $PSScriptRoot 'CustomActions\BackupHub.Installer.CustomActions.csproj'
Invoke-Native dotnet @('build', $customActions, '--configuration', 'Release', '-nologo')
Set-Signature @((Join-Path $PSScriptRoot 'CustomActions\bin\Release\net472\BackupHub.Installer.CustomActions.CA.dll'))

$package = Join-Path $PSScriptRoot 'Package\Agent.wixproj'
$wixOut = Join-Path $OutputDir 'wix'
Invoke-Native dotnet @('build', $package, '--configuration', 'Release', '-nologo', '-p:BuildProjectReferences=false',
    "-p:AgentBrandFile=$BrandFile", "-p:MsiVersion=$MsiVersion", "-p:PayloadDir=$Payload", "-p:OutputPath=$wixOut\")

$msis = @()
foreach ($culture in @('fr-FR', 'en-US')) {
    $built = Get-ChildItem $wixOut -Recurse -Filter "$binary-$MsiVersion-win-x64.msi" |
        Where-Object { $_.Directory.Name -eq $culture } | Select-Object -First 1
    if (-not $built) { throw "No $culture MSI was produced in $wixOut." }
    $target = Join-Path $OutputDir "$binary-$Version-win-x64-$culture.msi"
    Copy-Item $built.FullName $target -Force
    $msis += $target
}
Set-Signature $msis
$msis | ForEach-Object { Write-Host "Built $_" }
