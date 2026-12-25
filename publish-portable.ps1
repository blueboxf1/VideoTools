param(
    [ValidateSet("Portable", "Lite")]
    [string]$Mode = "Portable",

    [switch]$Zip
)

$ErrorActionPreference = "Stop"

$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $projectRoot "VideoTools.csproj"

if ($Mode -eq "Portable") {
    $profileName = "Portable-win-x64"
    $outputDir = Join-Path $projectRoot "publish\VideoTools-Portable-win-x64"
} else {
    $profileName = "FrameworkDependent-win-x64"
    $outputDir = Join-Path $projectRoot "publish\VideoTools-Lite-win-x64"
}

Write-Host "VideoTools Studio Release derleniyor ($Mode / $profileName)..." -ForegroundColor Cyan

if (Test-Path $outputDir) {
    Remove-Item -Path $outputDir -Recurse -Force
}

& dotnet publish $csproj -c Release -p:PublishProfile=$profileName
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish basarisiz oldu (ExitCode=$LASTEXITCODE)."
}

$requiredFiles = @(
    "VideoTools.exe",
    "bin_tools\ffmpeg.exe",
    "bin_tools\ffprobe.exe",
    "bin_tools\libmpv-2.dll"
)

$missing = @()
foreach ($rel in $requiredFiles) {
    $full = Join-Path $outputDir $rel
    if (-not (Test-Path $full)) {
        $missing += $rel
    }
}

if ($missing.Count -gt 0) {
    throw ("Eksik zorunlu dosyalar: " + ($missing -join ", "))
}

Write-Host "Tum zorunlu dosyalar dogrulandi (VideoTools.exe + bin_tools)." -ForegroundColor Green

$files = Get-ChildItem -Path $outputDir -Recurse -File
$totalMb = [math]::Round((($files | Measure-Object -Property Length -Sum).Sum / 1MB), 1)
Write-Host ("Cikti klasoru: {0}" -f $outputDir) -ForegroundColor Gray
Write-Host ("Dosya sayisi: {0} | Toplam boyut: {1} MB" -f $files.Count, $totalMb) -ForegroundColor Gray

if ($Zip) {
    $zipPath = "$outputDir.zip"
    if (Test-Path $zipPath) {
        Remove-Item -Path $zipPath -Force
    }
    Compress-Archive -Path (Join-Path $outputDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    $zipMb = [math]::Round(((Get-Item $zipPath).Length / 1MB), 1)
    Write-Host ("ZIP arsivi olusturuldu: {0} ({1} MB)" -f $zipPath, $zipMb) -ForegroundColor Green
}
