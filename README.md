# JiuZhang-HsAuto

> **公开仓库。** 完整应用源码派生自官方 HsAuto 0.9.75，不对外授予分发许可。
> 根目录 MIT 只覆盖 [ORIGINAL-WORK.md](ORIGINAL-WORK.md) 列出的原创工具、文档和
> 品牌资源；其余源码与第三方组件不在 MIT 范围内。公开的原创材料仓库为
> `wuc2765/JiuZhang-HsAuto-Open`。

炉石传说自动化客户端源码（Windows / .NET 8 / WinForms + WebView2 + BepInEx）。
本仓库是 HsAuto 0.9.75 的清理与修改版本，保留多账号、定时、酒馆战棋、传统、
竞技场、双人、网易盒子与 AI2/AI3 策略，以及 GoldStudio 同步等能力。

> **这不是官方项目。** 本项目与网易、暴雪、HsAuto 官方均无关联。
> 仅用于学习、研究与个人自动化实验。使用本源码或构建产物可能导致账号被封禁，
> 也可能违反游戏服务条款；请自行评估并承担全部风险。详见 [NOTICE.md](NOTICE.md)。

## D16 下载与使用

[下载 Windows x64 版及校验文件](https://github.com/wuc2765/JiuZhang-HsAuto/releases/tag/v0.9.75-d16) · [版本说明](docs/D16.md)

D16 会自动点击原生登录协议弹窗的“继续”按钮，可能代表接受相关条款。请先确认同意相关条款。脚本运行时每个账号有一个独立监控进程，使用同一份 HsAuto.exe 启动。正常退出时监控随之停止。

## 功能概览

- 多账号管理、定时启停、并发客户端与自动登录（本机 DPAPI Token）。
- 酒馆战棋：内置酒馆、超强AI、超强AI2.0、超强AI3.0。
- 传统对战：传统基础、最强AI、最强AI2.0/2.1/3.0。
- 竞技场：更强AI、更强AI2.0/3.0；双人：内置双人、AI3.0 双人。
- 网易盒子 / HSAng 集成；AI2/AI3 支持无注入鉴权与网易直连推荐。
- UnityBridge 插件、BepInEx 补丁、GoldStudio 专用同步。
- 本地账号与战网 Token 使用 Windows DPAPI 保存，不随源码分发。

## 仓库结构

| 路径 | 内容 |
|---|---|
| `src/` | WinForms + WebView2 客户端（`HsAuto.dll`） |
| `core-src/` | 自动化核心、策略、原生读局与网易直连（`HsAuto.Core.dll`） |
| `plugin-src/` | BepInEx / UnityBridge 游戏插件（`overlay_bridge.dll`） |
| `assets/` | 清理后的 UI、图标与品牌资源 |
| `refs/` | 本地引用程序集占位说明；DLL 不提交（见 `refs/README.md`） |
| `tools/` | 构建、打包、门禁与清理脚本 |
| `docs/` | 环境、决策、外部依赖、AI3 说明与项目历史 |
| `release-manifest.json` | 发布包精确文件清单（59 个文件） |

清理阶段摘要见 [docs/HISTORY.md](docs/HISTORY.md)。

## 环境要求

完整说明见 [docs/ENVIRONMENT.md](docs/ENVIRONMENT.md)。最低要求：

- Windows 10 1809+ / Windows 11，x64；管理员权限。
- .NET 10 SDK（C# 14，目标框架 .NET 8）与 .NET 8 Desktop Runtime（源码运行；发布版为自包含单文件）。
- Microsoft Edge WebView2 Runtime。
- Python 3.10+（仅构建门禁与打包脚本使用）。
- 炉石传说 + Battle.net 客户端；BepInEx 5.4.x / Doorstop。
- 可选：网易炉石盒子 `HSAng.exe`（Box/AI2/AI3 鉴权；不随仓库分发）。
- `refs/` 下的第三方与游戏引用程序集，以及完整发布构建所需的官方 0.9.75
  运行包和 VC++/WebView2 安装包；仓库不包含这些二进制。

## 构建

请按 [refs/README.md](refs/README.md) 补齐 `refs/`，并自行准备项目文件引用的 build-inputs 资源。源码仓库不含完整构建输入。

```powershell
dotnet build .\core-src\HsAuto.Core.csproj -c Release
dotnet build .\src\HsAuto.csproj -c Release
dotnet build .\plugin-src\hdt.csproj -c Release
```

完整发布包（需要本地官方 0.9.75 包与安装包）：

```powershell
$env:HSAUTO_OFFICIAL_PACKAGE = 'path-to-package'
# 安装包放在 build-inputs/installers 目录
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build-release.ps1
```

严格门禁会检查 59 个文件、官方残留、禁用字符串与声明项。`out/`、`refs/*.dll`、
`build-inputs/` 均不提交。

## 运行与数据

- 客户端需要管理员权限（`app.manifest` 为 `requireAdministrator`）。
- 账号、设置、卡组与 DPAPI Token 位于 `%LOCALAPPDATA%\HsAuto\`。
- 网易盒子配置位于 `%APPDATA%\HSAng\`。
- AI2/AI3 会话 profile 位于 `%LOCALAPPDATA%\HsAuto\Ai2\request-profile.dpapi`
  （Windows DPAPI，当前用户，熵 `HsAuto.NeteaseDirectRequestProfile.v1`）。
- 战网 Token 还会出现在账号备份/导出 JSON、Token 导入/查看的文本与剪贴板；
  启用 GoldStudio/远程同步时会经 `SyncDevice` 上传到配置的同步服务器。
  如不希望 Token 离开本机，请勿使用这些功能。

## AI2/AI3 鉴权

AI2/AI3 优先读取 `%APPDATA%\HSAng\user.dat` 中已登录的网易盒子 token，调用
网易 `initbox_with_tokenverify` 建立会话；成功时不需要启动 HSAng。资料缺失或
失效时，客户端会启动 `HSAng.exe` 并等待用户在盒子内登录，不注入盒子，也不使用
Frida。详见 [docs/AI3-RESTORE-REPORT.md](docs/AI3-RESTORE-REPORT.md)。

## 许可

- 本仓库原创的清理、构建脚本与文档采用 MIT，见 [LICENSE](LICENSE)。
- 上游 HsAuto、炉石传说、HSAng、BepInEx、WebView2、SQLite 等代码与资源归各自
  权利人所有；MIT 不覆盖这些部分。详见 [NOTICE.md](NOTICE.md) 与
  [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- 本仓库不包含官方运行包、游戏程序集、BepInEx 运行时二进制或任何账号凭据。
