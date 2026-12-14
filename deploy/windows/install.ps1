<#
.SYNOPSIS
  Turnike Edge/Cloud servisini Windows Service olarak kurar, günceller, geri alır veya kaldırır. Docker gerekmez.

.EXAMPLE
  # Yönetici PowerShell:
  .\install.ps1 -Role edge -Package C:\indirilen\turnike-edge-0.2.0-win-x64
  .\install.ps1 -Role edge -Action rollback
  .\install.ps1 -Role edge -Action uninstall      # veri ve yapılandırma silinmez

.NOTES
  - Servis, sanal hesap "NT SERVICE\TurnikeEdge" ile çalışır (parola yok, yalnız kendi dizinlerine yazar).
  - Yapılandırma: %ProgramData%\Turnike\<rol>\config.json (TURNIKE_CONFIG ortam değişkeni ile servise verilir).
  - Veri:        %ProgramData%\Turnike\<rol>\data
  - Uygulama:    %ProgramFiles%\Turnike\<rol>  (önceki sürüm <rol>.prev olarak saklanır)
  - Çökme halinde servis 5 sn, 10 sn, 30 sn sonra yeniden başlatılır; sayaç 1 günde sıfırlanır.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)][ValidateSet('edge', 'cloud')][string]$Role,
  [ValidateSet('install', 'rollback', 'uninstall')][string]$Action = 'install',
  [string]$Package,
  [switch]$NoStart
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Info([string]$m) { Write-Host "==> $m" }
function Die([string]$m) { Write-Error "HATA: $m"; exit 1 }

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Die 'Yönetici olarak çalıştırın.' }

$Title = if ($Role -eq 'edge') { 'Edge' } else { 'Cloud' }
$ServiceName = "Turnike$Title"
$Account = "NT SERVICE\$ServiceName"
$Exe = "Turnike.$Title.exe"
$Port = if ($Role -eq 'edge') { 5080 } else { 5090 }
$AppDir = Join-Path $env:ProgramFiles "Turnike\$Role"
$PrevDir = "$AppDir.prev"
$Root = Join-Path $env:ProgramData "Turnike\$Role"
$DataDir = Join-Path $Root 'data'
$Config = Join-Path $Root 'config.json'

function Get-TurnikeService { Get-Service -Name $ServiceName -ErrorAction SilentlyContinue }

function Stop-TurnikeService {
  $svc = Get-TurnikeService
  if ($svc -and $svc.Status -ne 'Stopped') {
    Info "$ServiceName durduruluyor"
    Stop-Service -Name $ServiceName -Force
    $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
  }
}

function Invoke-Sc([string[]]$scArgs) {
  & sc.exe @scArgs | Out-Null
  if ($LASTEXITCODE -ne 0) { Die "sc.exe $($scArgs -join ' ') başarısız (çıkış $LASTEXITCODE)" }
}

function Set-Acl-For([string]$path, [string]$rights) {
  # Kalıtımı kes; yalnız SYSTEM, Administrators ve servis hesabı.
  & icacls.exe $path /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "${Account}:(OI)(CI)$rights" | Out-Null
  if ($LASTEXITCODE -ne 0) { Die "icacls $path başarısız" }
}

function Snapshot-Data {
  # Servis durmuşken tüm SQLite dosyaları (db, -wal, -shm) birlikte kopyalanır.
  $dbs = @(Get-ChildItem -Path $DataDir -Filter '*.db*' -File -ErrorAction SilentlyContinue)
  if ($dbs.Count -gt 0) {
    $dest = Join-Path $Root ("pre-upgrade-" + (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ'))
    Info "veritabanı kopyası: $dest"
    New-Item -ItemType Directory -Path $dest | Out-Null
    $dbs | Copy-Item -Destination $dest
  }
}

function Test-Health {
  $url = "http://127.0.0.1:$Port/health/live"
  for ($i = 0; $i -lt 30; $i++) {
    try {
      $r = Invoke-RestMethod -Uri $url -TimeoutSec 2
      Info "sağlık kontrolü tamam: sürüm $($r.version)"
      return
    } catch { Start-Sleep -Seconds 1 }
  }
  Die "$url 30 sn içinde yanıt vermedi. Olay Görüntüleyicisi > Windows Günlükleri > Uygulama kaydını kontrol edin."
}

function Verify-Package([string]$dir) {
  if (-not (Test-Path (Join-Path $dir $Exe))) { Die "$dir içinde $Exe yok." }
  $sums = Join-Path $dir 'SHA256SUMS'
  if (-not (Test-Path $sums)) { Die "$dir içinde SHA256SUMS yok; paket doğrulanamıyor." }
  foreach ($line in Get-Content $sums) {
    if ($line -notmatch '^([0-9a-f]{64})\s+\*?(.+)$') { continue }
    $expected = $Matches[1]; $rel = $Matches[2]
    $file = Join-Path $dir $rel
    if (-not (Test-Path $file)) { Die "eksik dosya: $rel" }
    $actual = (Get-FileHash -Algorithm SHA256 -Path $file).Hash.ToLowerInvariant()
    if ($actual -ne $expected) { Die "özet uyuşmuyor: $rel" }
  }
  Info 'paket özetleri doğrulandı'
}

function Install-Turnike {
  if (-not $Package) { Die '-Package gerekli.' }
  $Package = (Resolve-Path $Package).Path
  Verify-Package $Package

  foreach ($d in @($Root, $DataDir)) { if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d | Out-Null } }

  if (-not (Test-Path $Config)) {
    Copy-Item (Join-Path $PSScriptRoot "$Role.example.json") $Config
    Info "örnek yapılandırma yazıldı: $Config (anahtarları "turnike-tool new-key" ile üretip yolları DÜZENLEYİN; örnek anahtarlarla Edge başlamaz)"
    $NoStart = $true
  }

  Stop-TurnikeService
  Snapshot-Data

  if (Test-Path $AppDir) {
    if (Test-Path $PrevDir) { Remove-Item -Recurse -Force $PrevDir }
    Move-Item $AppDir $PrevDir
  }
  New-Item -ItemType Directory -Path $AppDir -Force | Out-Null
  Copy-Item -Path (Join-Path $Package '*') -Destination $AppDir -Recurse

  $bin = '"' + (Join-Path $AppDir $Exe) + '"'
  if (-not (Get-TurnikeService)) {
    Info "$ServiceName oluşturuluyor"
    Invoke-Sc @('create', $ServiceName, "binPath=", $bin, 'start=', 'delayed-auto', 'obj=', $Account, 'DisplayName=', "Turnike $Title")
  } else {
    Invoke-Sc @('config', $ServiceName, "binPath=", $bin, 'start=', 'delayed-auto', 'obj=', $Account)
  }
  Invoke-Sc @('description', $ServiceName, "Turnike $Title servisi (https://github.com/HarunAltunok/turnike)")
  Invoke-Sc @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/10000/restart/30000')
  Invoke-Sc @('failureflag', $ServiceName, '1')

  # Servise özel ortam değişkenleri (REG_MULTI_SZ). Gizli bilgiler yalnız config.json'da, ACL ile korunur.
  $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
  New-ItemProperty -Path $key -Name 'Environment' -PropertyType MultiString -Force -Value @(
    "TURNIKE_CONFIG=$Config",
    'DOTNET_ENVIRONMENT=Production'
  ) | Out-Null

  Set-Acl-For $Root 'M'
  & icacls.exe $Config /inheritance:r /grant:r "*S-1-5-18:F" "*S-1-5-32-544:F" "${Account}:R" | Out-Null
  & icacls.exe $AppDir /grant:r "${Account}:(OI)(CI)RX" | Out-Null

  if ($Role -eq 'edge') {
    # Turnike okuyucuları ve panel bu bilgisayara LAN'dan bağlanır.
    $rule = "Turnike Edge $Port"
    if (-not (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue)) {
      New-NetFirewallRule -DisplayName $rule -Direction Inbound -Protocol TCP -LocalPort $Port -Profile Private, Domain -Action Allow | Out-Null
      Info "güvenlik duvarı kuralı eklendi: $rule (yalnız Özel/Etki alanı ağları)"
    }
  }

  if ($NoStart) { Info "kuruldu, başlatılmadı. Yapılandırmayı düzenleyip: Start-Service $ServiceName"; return }
  Start-Service -Name $ServiceName
  Test-Health
}

function Rollback-Turnike {
  if (-not (Test-Path $PrevDir)) { Die "önceki sürüm yok ($PrevDir)." }
  Stop-TurnikeService
  $failed = "$AppDir.failed"
  if (Test-Path $failed) { Remove-Item -Recurse -Force $failed }
  Move-Item $AppDir $failed
  Move-Item $PrevDir $AppDir
  Info "önceki sürüm geri alındı. Veri şeması değiştiyse $Root\pre-upgrade-* içindeki kopyayı elle geri koyun."
  Start-Service -Name $ServiceName
  Test-Health
}

function Uninstall-Turnike {
  Stop-TurnikeService
  if (Get-TurnikeService) { Invoke-Sc @('delete', $ServiceName) }
  if ($Role -eq 'edge') { Get-NetFirewallRule -DisplayName "Turnike Edge $Port" -ErrorAction SilentlyContinue | Remove-NetFirewallRule }
  foreach ($d in @($AppDir, $PrevDir)) { if (Test-Path $d) { Remove-Item -Recurse -Force $d } }
  Info "servis kaldırıldı. Veri ve yapılandırma yerinde duruyor: $Root"
}

switch ($Action) {
  'install' { Install-Turnike }
  'rollback' { Rollback-Turnike }
  'uninstall' { Uninstall-Turnike }
}
