param(
    [string]$OutputDir = '',
    [string]$PlatformToolsDir = '',
    [string]$DotNetSystemRoot = 'C:\Program Files\dotnet'
)
$ErrorActionPreference = 'Stop'

$repoRoot = $PSScriptRoot
$appProj  = Join-Path $repoRoot 'DroidBox\DroidBox.csproj'
$binDir   = Join-Path $repoRoot 'DroidBox\bin\Release\net10.0-windows'

# Read version directly from DroidBox.csproj
[xml]$csproj = Get-Content $appProj -Encoding UTF8
$version = $csproj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($version)) { throw "未能从 $appProj 读取 Version" }

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path (Split-Path (Split-Path $repoRoot -Parent) -Parent) 'local'
}
if ([string]::IsNullOrWhiteSpace($PlatformToolsDir)) {
    $candidates = @(
        $env:DROIDBOX_PLATFORM_TOOLS,
        (Join-Path $repoRoot 'PlatformTools'),
        (Join-Path (Split-Path (Split-Path $repoRoot -Parent) -Parent) 'PlatformTools')
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    $PlatformToolsDir = $candidates | Where-Object { Test-Path (Join-Path $_ 'adb.exe') } | Select-Object -First 1
}
if (-not $PlatformToolsDir -or -not (Test-Path (Join-Path $PlatformToolsDir 'adb.exe'))) {
    throw "未找到内置 PlatformTools 目录，请通过 -PlatformToolsDir 指定"
}

Write-Host "=== 构建 卓盒 (DroidBox) v$version ==="
& (Join-Path $repoRoot 'build-portable.ps1') -SkipDesktopCopy
if ($LASTEXITCODE -ne 0) { throw "build-portable.ps1 失败 ($LASTEXITCODE)" }

Write-Host "=== 构建启动器 (Launcher) ==="
& (Join-Path $repoRoot 'Launcher\build-launcher.ps1')
if ($LASTEXITCODE -ne 0) { throw "build-launcher.ps1 失败 ($LASTEXITCODE)" }
$launcherExe = Join-Path $repoRoot 'Launcher\DroidBox.exe'

$stageRoot       = Join-Path $OutputDir 'release_stage'
$stagePortable   = Join-Path $stageRoot 'portable\DroidBox'
$stageStandalone = Join-Path $stageRoot 'standalone\DroidBox'

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem

# 1. Portable zip (framework-dependent)
if (Test-Path $stagePortable) { Remove-Item $stagePortable -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stagePortable, (Join-Path $stagePortable 'CustomPlatformTools') | Out-Null
Copy-Item (Join-Path $binDir '*') $stagePortable -Recurse -Force
Copy-Item $PlatformToolsDir (Join-Path $stagePortable 'PlatformTools') -Recurse -Force

$zipPortable = Join-Path $OutputDir "DroidBox-v$version-portable.zip"
if (Test-Path $zipPortable) { Remove-Item $zipPortable -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory($stagePortable, $zipPortable, [System.IO.Compression.CompressionLevel]::Optimal, $true)

# 2. Standalone zip (launcher + app + bundled .NET 10 Desktop Runtime)
$verRt = (Get-ChildItem (Join-Path $DotNetSystemRoot 'shared\Microsoft.WindowsDesktop.App') -Directory -Filter '10.*' | Sort-Object Name -Descending | Select-Object -First 1).Name
if (-not $verRt) { throw "未在 $DotNetSystemRoot 找到 .NET 10 Desktop Runtime" }

$appStage = Join-Path $stageStandalone 'app'
$rtStage  = Join-Path $stageStandalone 'runtime'
New-Item -ItemType Directory -Force -Path $stageStandalone, $appStage, (Join-Path $stageStandalone 'CustomPlatformTools') | Out-Null
Remove-Item (Join-Path $appStage '*') -Recurse -Force -ErrorAction SilentlyContinue

Copy-Item $launcherExe (Join-Path $stageStandalone 'DroidBox.exe') -Force
Copy-Item (Join-Path $binDir '*') $appStage -Recurse -Force
if (-not (Test-Path (Join-Path $stageStandalone 'PlatformTools\adb.exe'))) {
    Copy-Item $PlatformToolsDir (Join-Path $stageStandalone 'PlatformTools') -Recurse -Force
}
if (-not (Test-Path (Join-Path $rtStage "shared\Microsoft.WindowsDesktop.App\$verRt"))) {
    New-Item -ItemType Directory -Force -Path (Join-Path $rtStage 'host\fxr'), (Join-Path $rtStage 'shared\Microsoft.NETCore.App'), (Join-Path $rtStage 'shared\Microsoft.WindowsDesktop.App') | Out-Null
    Copy-Item (Join-Path $DotNetSystemRoot "host\fxr\$verRt") (Join-Path $rtStage "host\fxr\$verRt") -Recurse -Force
    Copy-Item (Join-Path $DotNetSystemRoot "shared\Microsoft.NETCore.App\$verRt") (Join-Path $rtStage "shared\Microsoft.NETCore.App\$verRt") -Recurse -Force
    Copy-Item (Join-Path $DotNetSystemRoot "shared\Microsoft.WindowsDesktop.App\$verRt") (Join-Path $rtStage "shared\Microsoft.WindowsDesktop.App\$verRt") -Recurse -Force
}

$zipStandalone = Join-Path $OutputDir "DroidBox-v$version-win-x64-standalone.zip"
if (Test-Path $zipStandalone) { Remove-Item $zipStandalone -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory($stageStandalone, $zipStandalone, [System.IO.Compression.CompressionLevel]::Optimal, $true)

Write-Host "`n=== 打包完成 (运行时 $verRt) ==="
foreach ($z in @($zipPortable, $zipStandalone)) {
    $hash = (Get-FileHash $z -Algorithm SHA256).Hash.ToLower()
    $mb = [math]::Round(((Get-Item $z).Length / 1MB), 2)
    Write-Host "  $(Split-Path -Leaf $z)  |  $mb MB  |  SHA256: $hash"
}
