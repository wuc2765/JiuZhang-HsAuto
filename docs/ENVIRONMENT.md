# 环境与构建说明

本文件说明从源码构建、运行 JiuZhang-HsAuto 所需的 Windows 环境、外部依赖和
本地 `refs/` 准备方式。仓库不包含官方运行包、游戏程序集、BepInEx 运行时二进制
或任何账号凭据。

## 1. 系统要求

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 1809+ 或 Windows 11，x64；不支持 32 位 |
| 权限 | 客户端清单为 `requireAdministrator`，运行和注入炉石都需要管理员权限 |
| 构建 SDK | .NET 8 SDK（`dotnet --info` 显示 8.x） |
| 运行时 | 发布版为 .NET 8 自包含单文件；直接从源码运行需要 .NET 8 Desktop Runtime |
| 脚本 | PowerShell 5.1+；Python 3.10+（仅 `tools/` 打包/门禁脚本） |
| 浏览器组件 | Microsoft Edge WebView2 Runtime（Evergreen） |
| 游戏 | 炉石传说 + Battle.net 客户端 |
| 插件运行时 | BepInEx 5.4.x / Doorstop；插件目标为 `netstandard2.0` |
| 可选 | 网易炉石盒子 `HSAng.exe`（Box/AI2/AI3 鉴权；不随仓库分发） |

构建环境已在 Windows 11 x64 + .NET SDK 8 + PowerShell 5.1 上验证。

## 2. 准备 refs/

`refs/` 中的 DLL 被 `.gitignore` 排除，需要从本机或 NuGet 获取。目录结构：

```text
refs/
  bundle975/
    Microsoft.Web.WebView2.Core.dll
    Microsoft.Web.WebView2.WinForms.dll
    Microsoft.Web.WebView2.Wpf.dll
    WebView2Loader.dll
    Microsoft.AspNetCore.SignalR.*.dll
    Microsoft.AspNetCore.Http.Connections.*.dll
  Microsoft.Data.Sqlite.dll
  SQLitePCLRaw.*.dll
  e_sqlite3.dll
  Hearthstone/
    BepInEx/core/BepInEx.dll
    BepInEx/core/0Harmony.dll
    BepInEx/core/MonoMod.RuntimeDetour.dll
    Hearthstone_Data/Managed/Assembly-CSharp.dll
    Hearthstone_Data/Managed/UnityEngine*.dll
    Hearthstone_Data/Managed/Blizzard.T5.*.dll
    Hearthstone_Data/Managed/blizzard.bgsclient.dll
```

- 第三方 DLL 可通过对应的 NuGet 包/官方 WebView2 SDK 获取；版本不要求与开发机
  完全一致，但 API 需要兼容。
- `Hearthstone/` 必须来自你自己的炉石安装目录（`Hearthstone_Data/Managed` 与
  `BepInEx/core`）。这些程序集受版权保护，不能提交到公开仓库。
- 精确哈希参考 `refs/SHA256SUMS.txt`；缺失文件时构建会报 `HintPath` 找不到。

## 3. 构建三个程序集

在仓库根目录：

```powershell
dotnet build .\core-src\HsAuto.Core.csproj -c Release
dotnet build .\src\HsAuto.csproj -c Release
dotnet build .\plugin-src\hdt.csproj -c Release
```

插件默认使用 `refs\Hearthstone`；如果游戏在别处：

```powershell
dotnet build .\plugin-src\hdt.csproj -c Release -p:HearthstoneDir="<HEARTHSTONE_DIR>"
```

## 4. 组装完整发布包

`tools/build-release.ps1` 除了三个程序集，还依赖：

- 解包后的官方 0.9.75 运行包（提供 BepInEx 运行时、`hdt_v2.dll`、`hdt_v3.dll`、
  `Data/hdt-by-id.json` 等保留文件）；
- WebView2 / VC++ 安装包（可选，但完整 62 文件清单需要）；
- Python 3.10+。

通过环境变量或参数指定路径：

```powershell
$env:HSAUTO_OFFICIAL_PACKAGE = "<解包后的官方 0.9.75 目录>"
$env:HSAUTO_INSTALLERS_DIR  = "<WebView2/VC++ 安装包目录>"
$env:HSAUTO_PYTHON = "python"

powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build-release.ps1
```

常用参数：

```powershell
# 只审计，不因门禁失败退出
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build-release.ps1 -Audit

# 使用官方 apphost 重打包（回退方案）
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build-release.ps1 -UseOfficialRepack

# 跳过编译，使用已有 bin/Release 产物
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build-release.ps1 -SkipBuild
```

输出：

- `out/release/`：62 个文件的发布目录；
- `out/_verify_HsAuto.exe`：门禁扫描用临时容器（使用官方 apphost，**不可分发**）；
- `out/_verify_release/`：门禁解包目录。

`out/`、`build-inputs/`、`refs/*.dll` 都不进入 Git。

## 5. 运行

1. 安装 WebView2 Runtime 与 VC++ 2015-2022 Redistributable（x64/x86）。
2. 安装并启动炉石传说与 Battle.net；安装 BepInEx 5.4.x。
3. 以管理员身份运行 `HsAuto.exe`。
4. 配置游戏路径、账号和策略。账号/Token/设置位于
   `%LOCALAPPDATA%\HsAuto\`，网易盒子配置位于 `%APPDATA%\HSAng\`。

AI2/AI3 的鉴权优先读取 `%APPDATA%\HSAng\user.dat`；资料有效时无需启动 HSAng，
失效时会启动 HSAng 等待登录。详见 `docs/AI3-RESTORE-REPORT.md`。

## 6. 常见问题

- **`Dll was not found` / 回退旧 UI**：确认 `WebView2Loader.dll` 在发布目录，且
  WebView2 Runtime 已安装。
- **插件未加载**：确认 BepInEx 版本、Doorstop 配置和炉石路径；查看
  `BepInEx\LogOutput.log`。
- **AI3 一直等待鉴权**：确认 `%APPDATA%\HSAng\user.dat` 存在且网易盒子已登录；
  或让客户端启动 HSAng 后手动登录。
- **构建找不到 `Assembly-CSharp.dll`**：`refs/Hearthstone` 未准备或
  `HearthstoneDir` 指向错误。
- **门禁提示官方残留**：公开仓库不包含官方运行包；完整发布包只能使用你合法
  持有的官方文件，且不要把生成的 `out/` 提交到仓库。
