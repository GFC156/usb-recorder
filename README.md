# USB录像助手

FC出品。免费、离线、不限录制时长的 Windows USB 摄像头录像工具，使用 FFmpeg 分段保存，界面与录制进程独立。

当前源码版本为 **1.2.0**。本仓库提供源码与构建脚本，不包含 FFmpeg、个人录像、测试输出或预编译 EXE。是否有已审核的单文件下载，请查看仓库 Releases；没有附件时请从源码构建。

## 功能

- 默认优先匹配最高 1080p / 30 fps，并选择可用录音设备。
- 16:9 预览，点击预览区域即可开启；支持水平镜像及 0 / 90 / 180 / 270 度旋转。
- 开始、暂停、继续、停止录像，暂停不计入录制时长，停止完成后主计时归零。
- 默认每分钟保存一个 TS 分段，可选 5 / 10 分钟；停止后可无重编码合并导出 MP4。
- 自动发现本助手的录像目录；同一播放窗口切换录像，支持进度和音量控制。
- 从列表删除整次录像到回收站，显示保存位置的磁盘空间。
- 支持构建包含 .NET 与 FFmpeg 的 Windows x64 单 EXE，用户无需另外安装 FFmpeg。

## 运行条件与限制

目标系统为 Windows 10/11 x64。当前构建使用 .NET 10；实际可用范围还取决于 .NET 10 支持的 Windows 版本、驱动和摄像头格式，发布者应标明实测系统版本，不能承诺所有 Windows 10 版本均受支持。

软件使用 DirectShow 访问摄像头和麦克风。播放使用 Windows 自带 Windows Media Player 媒体组件；Windows N 或移除该组件的系统可能需要补齐媒体组件。

分段保存降低异常中断时整场录像不可用的风险，但不能保证零丢帧、断电零损失或最后一段完整。开始录像或调整方向时需要切换采集进程，保留最后一帧期间可能短暂停帧。普通 MP4 不能作为本助手分段录像目录导入。

## 从源码构建

准备 Windows x64、.NET 10 SDK、PowerShell 7，以及包含 `libx264`、AAC、DirectShow 和所需滤镜的静态 FFmpeg。完整自测还需要 `ffprobe.exe`。

仅编译源码：

```powershell
dotnet build .\src\UsbRecorder\UsbRecorder.csproj -c Release
```

开发版运行前，将 FFmpeg 所在目录加入当前终端 PATH，或放到生成程序旁的 `ffmpeg/ffmpeg.exe`。上面的编译步骤不会生成内置 FFmpeg 的便携 EXE。

构建单 EXE：

```powershell
.\build.ps1 -FfmpegPath 'C:\FFmpeg\bin\ffmpeg.exe' -Zip
```

示例路径需替换为开发者本机路径。当前脚本要求该 FFmpeg 包中的 `LICENSE` 位于 `C:\FFmpeg\LICENSE` 这一相对位置；需保留所选构建的原始许可。输出为 `release/USB录像助手.exe`，可选 ZIP 在同一目录。脚本不会自动下载第三方程序，也不会代替发布者完成 FFmpeg 对应源码与依赖的分发准备。

```powershell
$engineDirectory = 'C:\FFmpeg\bin'
$env:PATH = "$engineDirectory;$env:PATH"
.\test.ps1
```

自测在独立验证目录使用合成音视频，包含异常中断、暂停继续、导出、播放和布局检查。需在可交互的 Windows 桌面运行；可能生成临时窗口和测试声音，不应在有重要录制任务时运行。真实设备兼容性需另行验证。

## 数据与隐私

默认录像保存到系统“视频/USB录像”；设置、引擎缓存和播放临时文件保存在 `%LOCALAPPDATA%/UsbRecorder`。不向云端上传录像。诊断日志和会话配置可能包含本地路径与设备标识，提交 Issue 前请脱敏。详见 [使用说明](使用说明.md)。

## 协作与许可证

[贡献指南](CONTRIBUTING.md) · 问题反馈请使用本仓库 Issues · [安全政策](SECURITY.md) · [更新记录](CHANGELOG.md) · [行为准则](CODE_OF_CONDUCT.md)

本项目自有 C# 源码使用 [MIT](LICENSE)。FFmpeg、.NET、默认窗口图标分别适用其许可证，见 [第三方说明](THIRD-PARTY.md)。MIT 不等于将内置 FFmpeg 及其所有依赖重新授权为 MIT。发布内置 FFmpeg 的 EXE 前，请完成 [二进制发布清单](docs/二进制发布清单.md)。
