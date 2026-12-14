param([string]$FfmpegPath, [switch]$Zip)
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
if (-not $FfmpegPath) { $engineCommand = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue; if ($engineCommand) { $FfmpegPath = $engineCommand.Source } }
if (-not $FfmpegPath -or -not (Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) { throw '编译需要通过 -FfmpegPath 指定 FFmpeg。最终用户无需安装。' }
$publishDirectory = Join-Path $projectRoot 'artifacts\single-publish'
$releaseDirectory = Join-Path $projectRoot 'release'
New-Item -ItemType Directory -Path $releaseDirectory -Force | Out-Null
dotnet publish (Join-Path $projectRoot 'src\UsbRecorder\UsbRecorder.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o $publishDirectory --nologo
if ($LASTEXITCODE -ne 0) { throw '编译失败。' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$payloadPath = Join-Path $projectRoot 'artifacts\engine-payload.zip'
if (Test-Path -LiteralPath $payloadPath) { Remove-Item -LiteralPath $payloadPath -Force }
$payload = [System.IO.Compression.ZipFile]::Open($payloadPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($payload, $FfmpegPath, 'ffmpeg.exe', [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    $engineLicense = Join-Path (Split-Path (Split-Path $FfmpegPath -Parent) -Parent) 'LICENSE'
    if (-not (Test-Path -LiteralPath $engineLicense)) { throw '所选 FFmpeg 旁缺少 LICENSE，请保留构建原始许可。' }
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($payload, $engineLicense, 'FFmpeg-LICENSE.txt') | Out-Null
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($payload, (Join-Path $projectRoot 'THIRD-PARTY.md'), 'THIRD-PARTY.md') | Out-Null
    $runtimeRoot = Split-Path (Get-Command dotnet.exe).Source -Parent
    foreach ($notice in @('LICENSE.txt', 'ThirdPartyNotices.txt')) {
        $noticePath = Join-Path $runtimeRoot $notice
        if (Test-Path -LiteralPath $noticePath) { [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($payload, $noticePath, ('dotnet-' + $notice)) | Out-Null }
    }
} finally { $payload.Dispose() }
$destination = Join-Path $releaseDirectory 'USB录像助手.exe'
$temporary = $destination + '.building'
Copy-Item -LiteralPath (Join-Path $publishDirectory 'USB录像助手.exe') -Destination $temporary -Force
$outputStream = [System.IO.File]::Open($temporary, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write)
try {
    $payloadStream = [System.IO.File]::OpenRead($payloadPath)
    try { $payloadStream.CopyTo($outputStream) } finally { $payloadStream.Dispose() }
    $magic = [System.Text.Encoding]::ASCII.GetBytes('USBR_ENGINE_V1__')
    $outputStream.Write($magic, 0, $magic.Length)
    $lengthBytes = [System.BitConverter]::GetBytes([long](Get-Item -LiteralPath $payloadPath).Length)
    $outputStream.Write($lengthBytes, 0, $lengthBytes.Length)
    $engineHash = (Get-FileHash -LiteralPath $FfmpegPath -Algorithm SHA256).Hash
    $hashBytes = [byte[]](0..31 | ForEach-Object { [Convert]::ToByte($engineHash.Substring($_ * 2, 2), 16) })
    $outputStream.Write($hashBytes, 0, $hashBytes.Length)
    $outputStream.Flush($true)
} finally { $outputStream.Dispose() }
Move-Item -LiteralPath $temporary -Destination $destination -Force
if ($Zip) { Compress-Archive -LiteralPath $destination -DestinationPath (Join-Path $releaseDirectory 'USB录像助手-win-x64.zip') -Force }
Write-Host "单文件程序：$destination"
