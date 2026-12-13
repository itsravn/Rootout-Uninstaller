$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $repoRoot

$csprojPath = Join-Path $repoRoot "Rootout.csproj"
$testsProjPath = Join-Path $repoRoot "Core.Tests\Rootout.Core.Tests.csproj"

if (-not (Test-Path $csprojPath)) {
    Write-Error "Proje dosyasi bulunamadi: $csprojPath"
    exit 1
}

[xml]$csproj = Get-Content $csprojPath
$version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if ([string]::IsNullOrWhiteSpace($version)) {
    Write-Error "Rootout.csproj icinde <Version> degeri bulunamadi."
    exit 1
}

Write-Host "=== Rootout v$version yayin sureci basliyor ===" -ForegroundColor Green

Write-Host "[1/5] dotnet restore & clean..." -ForegroundColor Cyan
dotnet restore $csprojPath -r win-x64
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet restore basarisiz oldu (kod: $LASTEXITCODE)."
    exit $LASTEXITCODE
}
dotnet clean $csprojPath -c Release
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet clean basarisiz oldu (kod: $LASTEXITCODE)."
    exit $LASTEXITCODE
}

Write-Host "[2/5] dotnet test..." -ForegroundColor Cyan
dotnet test $testsProjPath
if ($LASTEXITCODE -ne 0) {
    Write-Error "Birim testleri basarisiz oldu! Yayin durduruldu."
    exit $LASTEXITCODE
}

Write-Host "[3/5] dotnet publish (Release, win-x64, PublishSingleFile)..." -ForegroundColor Cyan
$publishTempDir = Join-Path $repoRoot "bin\Release\publish-win-x64"
if (Test-Path $publishTempDir) {
    Remove-Item $publishTempDir -Recurse -Force
}

dotnet publish $csprojPath -c Release -r win-x64 -o $publishTempDir
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet publish basarisiz oldu (kod: $LASTEXITCODE)."
    exit $LASTEXITCODE
}

$exeSource = Join-Path $publishTempDir "Rootout.exe"
if (-not (Test-Path $exeSource)) {
    Write-Error "Beklenen EXE dosyasi olusmadi: $exeSource"
    exit 1
}

Write-Host "[4/5] dist klasoru, KURULUM.txt ve SHA256 hazirlaniyor..." -ForegroundColor Cyan
$distRoot = Join-Path $repoRoot "dist"
$releaseFolderName = "Rootout-v$version"
$releaseDir = Join-Path $distRoot $releaseFolderName
$zipPath = Join-Path $distRoot "$releaseFolderName-win-x64.zip"

if (Test-Path $releaseDir) {
    Remove-Item $releaseDir -Recurse -Force
}
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}

New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$exeDest = Join-Path $releaseDir "Rootout.exe"
Copy-Item -Path $exeSource -Destination $exeDest -Force

$kurulumText = @"
Rootout v$version — Kurulum ve Kullanim Notlari
=====================================================

- Zip'i bir klasore cikar, Rootout.exe'ye cift tikla. Kurulum gerekmez.

- Program imzasiz oldugu icin Windows SmartScreen "Windows PC'nizi korudu"
  penceresini gosterebilir. Bu, uygulamada zararli bir sey bulundugu anlamina
  gelmez, imzasiz uygulamalar icin cikan standart bir uyaridir. "Daha fazla
  bilgi" baglantisina, sonra "Yine de calistir" dugmesine bas (Ingilizce
  Windows'ta: More info, Run anyway). Bu yalnizca ilk calistirmada gerekir.

- Uygulama yonetici yetkisi istemez. Kaldirdigin programin kendi kaldiricisi
  kendi izin penceresini gosterebilir. Yalnizca "Yonetici izniyle sil"
  dugmesine basarsan Windows izin (UAC) penceresi acilir.

- Onceki surumun (cbaUninstaller) ayar ve yedekleri ilk acilista otomatik
  olarak yeni klasore tasinir.

- Ayarlar, gunlukler ve yedekler %LOCALAPPDATA%\Rootout altinda tutulur.

- Uygulamayi kaldirmak icin EXE'yi ve bu klasoru silmen yeterli. Istersen
  yukaridaki klasoru de silerek ayarlari ve yedekleri temizleyebilirsin.
  Silmeden once Geri alma sayfasindaki yedeklerin sana gerekmediginden emin ol.

- SHA256 dosyasiyla indirdigin dosyanin bozulmadigini dogrulayabilirsin:
  PowerShell: Get-FileHash .\Rootout.exe -Algorithm SHA256
"@

$kurulumPath = Join-Path $releaseDir "KURULUM.txt"
Set-Content -Path $kurulumPath -Value $kurulumText -Encoding UTF8

$hash = (Get-FileHash -Path $exeDest -Algorithm SHA256).Hash.ToLowerInvariant()
$shaPath = Join-Path $releaseDir "Rootout.exe.sha256"
Set-Content -Path $shaPath -Value "$hash  Rootout.exe" -Encoding ASCII

Write-Host "[5/5] Zip arşivi olusturuluyor..." -ForegroundColor Cyan
Compress-Archive -Path "$releaseDir\*" -DestinationPath $zipPath -Force

$exeSizeMb = [Math]::Round((Get-Item $exeDest).Length / 1MB, 2)
$zipSizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 2)

Write-Host ""
Write-Host "=== YAYIN TAMAMLANDI ===" -ForegroundColor Green
Write-Host "Klasor : $releaseDir"
Write-Host "EXE    : $exeDest ($exeSizeMb MB)"
Write-Host "SHA256 : $hash"
Write-Host "ZIP    : $zipPath ($zipSizeMb MB)"
