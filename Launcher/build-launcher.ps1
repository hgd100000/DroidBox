$ErrorActionPreference = 'Stop'

$launcherDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot    = Split-Path -Parent $launcherDir
$src         = Join-Path $launcherDir 'DroidBoxLauncher.cs'
$ico         = Join-Path $repoRoot 'DroidBox\app.ico'
$out         = Join-Path $launcherDir 'DroidBox.exe'
$csc         = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) { throw "未找到 .NET Framework 4.x 编译器: $csc" }
if (-not (Test-Path $ico)) { throw "未找到图标文件: $ico" }

& $csc /nologo /target:winexe /platform:x64 /optimize+ "/win32icon:$ico" "/out:$out" $src
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "已生成启动器: $out ($((Get-Item $out).Length) bytes)"
