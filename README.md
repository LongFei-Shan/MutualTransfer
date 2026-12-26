# 互传 · Huchuan

Windows 和安卓手机之间的局域网文件传输工具。电脑显示二维码，手机用浏览器打开，核对配对码后就能双向收发文件和文字。无需手机 App、账号或互联网连接。

![互传桌面端示例，左侧选择设备，右侧收发文件和文字](docs/desktop.png)

截图中的设备、消息和文件均为 [演示代码](tests/Checks.cs) 生成的示例。

## 快速开始

1. 在 GitHub Releases 中选择适合电脑的文件。Intel、AMD 电脑通常选 **x64**，骁龙等 Windows on ARM 电脑选 **ARM64**。无需单独安装 .NET。
2. 电脑和手机连接到同一个可信局域网。电脑可以插网线，也可以连接手机热点。
3. 打开互传，用安卓手机扫描电脑上的二维码，在手机浏览器中点「请求连接」。确认两端六位配对码一致，再在电脑上点「允许连接」。
4. 从电脑拖入文件，或在手机页面点「照片视频」「文件」。大文件传输时请保持手机页面在前台。

手机提示「无法访问此页面」时，在电脑扫码页点 **连接诊断**。可查看 Windows 是否阻止了当前程序，以及手机请求有没有到达电脑。程序只读取规则，不会修改系统权限。详见[扫码打不开时](docs/usage.md#扫码打不开时)。

| 适用场景 | 安装版 · Setup.msi | 便携版 · Portable.exe |
| --- | --- | --- |
| 日常使用 | 可选桌面、开始菜单、登录自启和右键发送 | 放到可写目录，双击运行 |
| 聊天记录和设置 | 当前 Windows 用户目录，兼容旧版 | EXE 旁的 Huchuan.Data，整目录可迁移 |
| 支持架构 | x64、ARM64 | x64、ARM64 |

安装和卸载默认保留本机聊天记录。检测到旧数据时可选「全新安装」，清除前需要再次确认。收到的文件、截图和 ZIP 都会保留。

## 常用功能

- 按设备查看聊天记录，搜索文字、图片和文件，批量保存、转发或删除。
- 在资源管理器右键发送，拖入文件夹自动打包，粘贴剪贴板截图。
- 手机端预览图片、播放视频。上传超过 4 MiB 的文件支持分块续传，下载续传取决于浏览器。
- 没有可用局域网时，可从电脑端打开 Windows 蓝牙文件传输向导。

**严格局域网模式默认开启。** 自动选择物理 Wi-Fi 或以太网。同网段且由所选网卡直达的设备才能请求配对。电脑移动热点需要手动选择对应接口。传输使用明文 HTTP，只适合可信网络，不能强制绕过手机上的代理或 VPN。

[使用与排障](docs/usage.md) · [网络与隐私](SECURITY.md) · [更新记录](CHANGELOG.md) · [MIT 许可证](LICENSE)

## 从源码构建

构建环境为 Windows x64、PowerShell 7、支持 net10.0-windows 的 .NET SDK（已用 SDK 11 验证）。首次构建通过 NuGet 还原运行组件和 QRCoder。release.ps1 还会在项目内准备 WiX 5.0.2 和 UI 扩展，生成安装版、便携版和校验清单。已完成还原时可用 ./release.ps1 -Offline。

~~~powershell
./release.ps1
./installer/verify.ps1 -ValidateMSI
./installer/verify-options.ps1
~~~

仅生成开发用 x64 标准 EXE 可使用 ./build.ps1。正式发行文件在带版本号的子目录内。

自动测试另外需要 Node.js 22+ 及测试依赖 ZXing.Net。在项目目录运行，测试使用本机回环地址、独立测试目录和模拟的浏览器 DOM。渲染结果保存在 .build 目录。测试不替代手机实机和跨设备网络测试。

~~~powershell
$env:DOTNET_CLI_HOME = "$PWD\.build"
$env:NUGET_PACKAGES = "$PWD\.build\packages"
dotnet build Huchuan.csproj -c Release
dotnet run --project tests/Checks.csproj -c Release
~~~

如只需检查网卡筛选与系统路由判定，可在测试命令末尾增加 `-- --network-only`。完整测试还需要 Windows 桌面环境和当前用户的命名管道权限。

## 许可证与依赖

项目源码采用 [MIT](LICENSE) 许可证。二维码由 [QRCoder](https://github.com/codebude/QRCoder) 生成，桌面和 HTTP 服务基于 .NET、WPF 与 ASP.NET Core。发行程序的「设置 → 关于互传」包含随附组件的许可说明。构建使用 WiX Toolset，二维码解码测试使用 ZXing.Net。
