$ErrorActionPreference = "Stop"

[xml]$proj = Get-Content "SmartClipVault.csproj"
$version = $proj.Project.PropertyGroup.Version | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Could not read <Version> from SmartClipVault.csproj"
}

Write-Host "==> Running SelfTest..." -ForegroundColor Cyan
dotnet run --project SelfTest/SelfTest.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "SelfTest failed." }

Write-Host "==> Publishing SmartClipVault v$version..." -ForegroundColor Cyan
if (Test-Path "publish") { Remove-Item "publish" -Recurse -Force }
dotnet publish SmartClipVault.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

$releaseDir = "release"
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

$zipName = "SmartClipVault-v$version-win-x64.zip"
$zipPath = Join-Path $releaseDir $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Compress-Archive -Path "publish\SmartClipVault.exe" -DestinationPath $zipPath -CompressionLevel Optimal
$hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$shaPath = "$zipPath.sha256"
[System.IO.File]::WriteAllText($shaPath, "$hash  $zipName`n")

Write-Host "==> Release package ready:" -ForegroundColor Green
Write-Host "    ZIP: $zipPath"
Write-Host "    SHA256: $shaPath ($hash)"
