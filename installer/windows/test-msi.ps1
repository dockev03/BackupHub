<#
.SYNOPSIS
Installs, upgrades and removes the MSIs built by build-msi.ps1 for real (CI, Windows, elevated): checks of 09c.

.DESCRIPTION
  1. A failed enrollment (unreachable server) rolls the whole installation back, and the token is not in the
     verbose MSI log (/l*v).
  2. A silent installation without token: files, service (LocalSystem, delayed automatic start, recovery), ACL of the
     data folder, agent.json, Run key of the tray; the service is not started (agent not enrolled).
  3. An upgrade to the next version, with an identity present and a token given: no enrollment attempted, agent.json
     and identity kept, one product left.
  4. Uninstallation keeps the configuration by default; REMOVE_DATA=1 deletes it.
The names come from the brand file: the same script checks the default brand and a test brand.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BrandFile,
    [Parameter(Mandatory = $true)][string]$FirstMsi,
    [Parameter(Mandatory = $true)][string]$SecondMsi,
    [Parameter(Mandatory = $true)][string]$LogDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$brand = Get-Content $BrandFile -Raw | ConvertFrom-Json
$serviceName = $brand.serviceName
$binary = $brand.binaryName
$installDir = Join-Path $env:ProgramFiles $brand.windowsProductName
$dataRoot = Join-Path $env:ProgramData $brand.windowsCompany
$trayName = if ($brand.PSObject.Properties['trayName']) { $brand.trayName } else { $brand.windowsProductName }
$fingerprint = 'ab' * 32
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null

function Invoke-Msi([string[]]$Arguments, [string]$Log) {
    $all = $Arguments + @('/qn', '/norestart', '/l*v', (Join-Path $LogDir $Log))
    $process = Start-Process -FilePath msiexec.exe -ArgumentList $all -Wait -PassThru
    return $process.ExitCode
}

function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Get-Products {
    @(Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' |
        ForEach-Object { Get-ItemProperty $_.PSPath } |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq $brand.windowsProductName })
}

# ---- 1. Failed enrollment: rollback, token never logged ----
$token = 'ci' + [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
$code = Invoke-Msi @('/i', "`"$FirstMsi`"", 'SERVER_URL=https://127.0.0.1:9', "CA_FINGERPRINT=$fingerprint", "ENROLL_TOKEN=$token") 'failed-enroll.log'
Assert ($code -eq 1603) "A failed enrollment must fail the installation (1603), got $code."
Assert (-not (Get-Service -Name $serviceName -ErrorAction SilentlyContinue)) 'The service is left after a rollback.'
Assert (-not (Test-Path (Join-Path $dataRoot 'agent.json'))) 'agent.json is left after a failed enrollment.'
Assert (@(Get-Products).Count -eq 0) 'The product is registered after a rollback.'
function Assert-NoTokenInLogs {
    foreach ($log in Get-ChildItem $LogDir -Filter *.log) {
        # Verbose MSI logs are UTF-16 or ANSI depending on the options: both readings are searched.
        $text = [System.IO.File]::ReadAllText($log.FullName, [System.Text.Encoding]::Unicode) + [System.IO.File]::ReadAllText($log.FullName)
        Assert (-not $text.Contains($token)) "The enrollment token is written in $($log.Name)."
    }
}
Assert-NoTokenInLogs
Write-Host 'OK: failed enrollment rolled back, token absent from the verbose log.'

# ---- 2. Silent installation without token ----
$code = Invoke-Msi @('/i', "`"$FirstMsi`"", 'SERVER_URL=https://127.0.0.1:9443', "CA_FINGERPRINT=$fingerprint", 'ALLOWED_ROOTS="D:\Data|C:\Users"') 'install.log'
Assert ($code -eq 0) "Installation failed with exit code $code."
foreach ($file in @("$binary.exe", "$binary-tray.exe", 'restic.exe', 'rclone.exe')) {
    Assert (Test-Path (Join-Path $installDir $file)) "$file is not installed in $installDir."
}
& (Join-Path $installDir 'restic.exe') version
& (Join-Path $installDir 'rclone.exe') version
$service = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
Assert ($null -ne $service) 'The service is not registered.'
Assert ($service.StartName -eq 'LocalSystem') "Account: $($service.StartName)"
Assert ($service.StartMode -eq 'Auto' -and $service.DelayedAutoStart) 'The service must start automatically (delayed).'
$expected = '"' + (Join-Path $installDir "$binary.exe") + '" run --config "' + (Join-Path $dataRoot 'agent.json') + '"'
Assert ($service.PathName -eq $expected) "Command line: $($service.PathName)"
Assert ($service.State -eq 'Stopped') 'An agent that is not enrolled must not be started.'
Assert ((sc.exe qfailure $serviceName | Out-String) -match 'RESTART') 'No recovery action.'
$acl = (& icacls.exe $dataRoot | Out-String)
Assert ($acl -notmatch 'Users|Everyone|Authenticated|Utilisateurs') "The data folder is readable by others: $acl"
$config = Get-Content (Join-Path $dataRoot 'agent.json') -Raw | ConvertFrom-Json
Assert ($config.serverUrl -eq 'https://127.0.0.1:9443') "serverUrl: $($config.serverUrl)"
Assert ((@($config.allowedRoots) -join '|') -eq 'D:\Data|C:\Users') "allowedRoots: $($config.allowedRoots)"
Assert ($config.dataDirectory -eq (Join-Path $dataRoot 'data')) "dataDirectory: $($config.dataDirectory)"
Assert (-not $config.PSObject.Properties['enrollToken']) 'agent.json must not hold a token.'
$run = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name $trayName -ErrorAction SilentlyContinue
Assert ($null -ne $run) "No Run value $trayName for the tray."
Assert ($run.$trayName -eq ('"' + (Join-Path $installDir "$binary-tray.exe") + '"')) "Run value: $($run.$trayName)"
Write-Host 'OK: silent installation.'

# ---- 3. Upgrade: identity kept, no new enrollment ----
$identity = Join-Path $dataRoot 'data\identity'
New-Item -ItemType Directory -Force -Path $identity | Out-Null
Set-Content -Path (Join-Path $identity 'agent.crt') -Value 'stands for an enrolled agent'
$before = (Get-FileHash (Join-Path $dataRoot 'agent.json')).Hash
# A token and an unreachable server: an enrollment attempt would fail the upgrade.
$code = Invoke-Msi @('/i', "`"$SecondMsi`"", "ENROLL_TOKEN=$token", 'SERVER_URL=https://other:9443') 'upgrade.log'
Assert ($code -eq 0) "Upgrade failed with exit code $code."
Assert ((Get-FileHash (Join-Path $dataRoot 'agent.json')).Hash -eq $before) 'agent.json was rewritten by the upgrade.'
Assert (Test-Path (Join-Path $identity 'agent.crt')) 'The identity was lost by the upgrade.'
$products = @(Get-Products)
Assert ($products.Count -eq 1) "$($products.Count) products installed after the upgrade."
Assert-NoTokenInLogs
Write-Host "OK: upgrade to $($products[0].DisplayVersion), configuration and identity kept."

# ---- 4. Uninstallation: data kept, then deleted on request ----
$code = Invoke-Msi @('/x', "`"$SecondMsi`"") 'uninstall.log'
Assert ($code -eq 0) "Uninstallation failed with exit code $code."
Assert (-not (Get-Service -Name $serviceName -ErrorAction SilentlyContinue)) 'The service is still registered.'
Assert (-not (Test-Path $installDir)) 'Program files are left behind.'
Assert ($null -eq (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name $trayName -ErrorAction SilentlyContinue)) 'The Run value is left.'
Assert (Test-Path (Join-Path $dataRoot 'agent.json')) 'The configuration must be kept by default.'
Assert (Test-Path (Join-Path $identity 'agent.crt')) 'The identity must be kept by default.'

$code = Invoke-Msi @('/i', "`"$SecondMsi`"") 'reinstall.log'
Assert ($code -eq 0) "Reinstallation on the kept configuration failed with exit code $code."
$code = Invoke-Msi @('/x', "`"$SecondMsi`"", 'REMOVE_DATA=1') 'purge.log'
Assert ($code -eq 0) "Uninstallation with REMOVE_DATA=1 failed with exit code $code."
Assert (-not (Test-Path $dataRoot)) 'REMOVE_DATA=1 must delete the configuration and the data.'
Assert (@(Get-Products).Count -eq 0) 'The product is still registered.'
Write-Host 'OK: uninstallation (kept, then purged).'
