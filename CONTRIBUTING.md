# 贡献指南

请先搜索已有 Issue。欢迎可复现的错误报告、文档改进和具体功能建议。

## 本地开发

Windows x64、.NET 10 SDK、PowerShell 7、FFmpeg，完整自测还需要 ffprobe。构建与运行步骤见 [README](README.md)。

```powershell
dotnet build .\src\UsbRecorder\UsbRecorder.csproj -c Release
.\test.ps1
```

test.ps1 运行前需让 ffmpeg.exe 和 ffprobe.exe 均可从当前 PATH 找到。自测需要 Windows 交互桌面，不能替代真实摄像头测试。

## Pull Request

- 一次变更尽量解决一个问题，写清触发条件、行为变化和验证结果。
- 保持中文界面与轻量化设计；一般不新增解释性源码注释，版权和许可文本须保留。
- 录制、保存、删除、播放等高影响逻辑需要有对应验证；无法自动测试时说明手工测试方式。
- 不提交真实录像、日志、密钥、个人路径、编译产物和第三方二进制。
- 新增依赖、图片、图标或借鉴外部代码时，注明来源与许可，更新 THIRD-PARTY.md。
- 提交前确认有权贡献代码；贡献的自有代码按仓库 MIT 许可提供，第三方组件仍受原许可约束。

## 问题反馈

提供软件版本、Windows 版本、设备型号、复现步骤和必要的脱敏日志。普通错误使用 Issue 模板；安全问题依照 [安全政策](SECURITY.md)。不要提交完整录像或未脱敏的 session.json/config.json。
