param([string]$ResultDirectory)
$ErrorActionPreference = 'Stop'
if (-not $ResultDirectory) { $ResultDirectory = Join-Path $PSScriptRoot ('test-results\engine-' + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
if (-not (Get-Command ffmpeg.exe -ErrorAction SilentlyContinue) -or -not (Get-Command ffprobe.exe -ErrorAction SilentlyContinue)) { throw '自测需要 PATH 中的 ffmpeg.exe 和 ffprobe.exe。' }
dotnet build (Join-Path $PSScriptRoot 'src\UsbRecorder\UsbRecorder.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw '编译失败。请先退出正在运行的助手，再试。' }
New-Item -ItemType Directory -Path $ResultDirectory -Force | Out-Null
$exe = Join-Path $PSScriptRoot 'src\UsbRecorder\bin\Release\net10.0-windows\USB录像助手.exe'
$testProcess = Start-Process -FilePath $exe -ArgumentList @('--self-test', ('"' + $ResultDirectory + '"')) -PassThru -WindowStyle Hidden
$testProcess.WaitForExit()
$summary = Join-Path $ResultDirectory 'summary.json'
if (Test-Path -LiteralPath $summary) { Get-Content -LiteralPath $summary }
Write-Host "详细报告：$(Join-Path $ResultDirectory 'report.json')"
if ($testProcess.ExitCode -ne 0) { throw '自测存在失败项目，请查看 report.json。' }
