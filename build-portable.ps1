param(
    [switch]$SkipDesktopCopy,
    [string]$DotNetExe = ''
)
$ErrorActionPreference = 'Stop'

$repoRoot = $PSScriptRoot
$portableRoot = Split-Path (Split-Path $repoRoot -Parent) -Parent
$projectToolsDir = Join-Path (Split-Path $portableRoot -Parent) 'ProjectTools'

# Resolve dotnet CLI: explicit param > env var > sibling ProjectTools portable SDK > system PATH
if ([string]::IsNullOrWhiteSpace($DotNetExe)) {
    $candidates = @(
        $env:DROIDBOX_DOTNET_EXE,
        (Join-Path $projectToolsDir 'dotnet\dotnet.exe'),
        (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1)
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    $DotNetExe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $DotNetExe -or -not (Test-Path $DotNetExe)) {
    throw "未找到 .NET SDK（请安装 .NET 10 SDK 或通过 -DotNetExe / DROIDBOX_DOTNET_EXE 指定路径）"
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

$portableHome = Join-Path $projectToolsDir 'dotnet-home'
$portableNuget = Join-Path $projectToolsDir 'dotnet-nuget'
if (Test-Path $portableNuget) {
    $env:DOTNET_CLI_HOME = $portableHome
    $env:NUGET_PACKAGES = $portableNuget
    $env:APPDATA = Join-Path $portableHome 'appdata'
    $env:LOCALAPPDATA = Join-Path $portableHome 'local'
    New-Item -ItemType Directory -Force -Path $env:DOTNET_CLI_HOME, $env:NUGET_PACKAGES, $env:APPDATA, $env:LOCALAPPDATA | Out-Null
}

$appProj = Join-Path $repoRoot 'DroidBox\DroidBox.csproj'
if (Test-Path $portableNuget) {
    & $DotNetExe restore $appProj --configfile (Join-Path $repoRoot 'NuGet.Config') -v minimal --source $portableNuget
    if ($LASTEXITCODE -ne 0) {
        & $DotNetExe restore $appProj --configfile (Join-Path $repoRoot 'NuGet.Config') -v minimal
    }
} else {
    & $DotNetExe restore $appProj --configfile (Join-Path $repoRoot 'NuGet.Config') -v minimal
}
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed ($LASTEXITCODE)" }

& $DotNetExe build $appProj -c Release --no-restore -m:1
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }

if (-not $SkipDesktopCopy) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $dest = Join-Path $desktop 'DroidBox'
    $binDir = Join-Path $repoRoot 'DroidBox\bin\Release\net10.0-windows'
    New-Item -ItemType Directory -Force -Path $dest, "$dest\data", "$dest\image", "$dest\CustomPlatformTools" | Out-Null
    Copy-Item -Path (Join-Path $binDir '*') -Destination $dest -Recurse -Force

    $srcPt = Join-Path $portableRoot 'PlatformTools'
    $dstPt = Join-Path $dest 'PlatformTools'
    if ((Test-Path $srcPt) -and -not (Test-Path (Join-Path $dstPt 'adb.exe'))) {
        Copy-Item -Path $srcPt -Destination $dest -Recurse -Force
    }
    Write-Output "[Desktop] 已复制便携输出至：$dest"
}
