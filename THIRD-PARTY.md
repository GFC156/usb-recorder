# 第三方组件

本项目自己的 C# 源码使用 MIT 许可。第三方程序和运行时分别适用各自许可。本源码仓库不分发 FFmpeg 和 .NET 运行时二进制；下面单 EXE 的组件信息描述本地构建产物，不能视为 GitHub Release 已提供这些程序。

## FFmpeg

单 EXE 内嵌本机现有的 `ffmpeg 6.1.1-full_build-www.gyan.dev`，由独立子进程调用，不需要联网。

- FFmpeg 项目：https://ffmpeg.org/
- 版本源码：https://ffmpeg.org/releases/ffmpeg-6.1.1.tar.xz
- 本机 Windows 构建来源：https://www.gyan.dev/ffmpeg/builds/
- 构建配置：引擎首次运行自动解压到用户缓存。可运行 `%LOCALAPPDATA%/UsbRecorder/engine/<hash>/ffmpeg.exe -version` 可查看完整配置；该构建启用 `--enable-gpl --enable-version3` 和 libx264。
- 原构建附带的许可文件作为 FFmpeg-LICENSE.txt 内嵌，在关于菜单中展示。原路径 `ffmpeg/LICENSE.txt`。
- 文档依据：FFmpeg 随安装包附带的 `ffmpeg-devices.html`（dshow）与 `ffmpeg-formats.html`（segment、mpegts、tee），以及 `ffmpeg -h muxer=segment` / `ffmpeg -h muxer=tee`。

若以后将带 FFmpeg 的便携包公开分发，请另行核对所选构建及其全部依赖的许可与相应源码提供安排。也可以只分发助手源码及程序，由使用者自行放入其 FFmpeg 构建。

## .NET

界面使用 .NET 10 Windows Forms。单 EXE 包含 Windows x64 .NET 运行时，其许可和第三方说明内嵌并在关于菜单展示。

应用图标 app.ico 使用 Windows Forms 默认窗口图标资源 System.Windows.Forms.wfc，适用 MIT 许可。版权声明与完整许可如下，与本文一同内嵌到程序中：

The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

- 项目与源码：https://github.com/dotnet/runtime
- Windows Forms：https://github.com/dotnet/winforms
