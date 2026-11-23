# 清理决策记录

> 2026-11-23

| # | 决策 | 结果 |
|---|---|---|
| D1 | 产品身份 | 暂时使用“酒章”；最终名称未定 |
| D2 | 自动更新 | 完全移除（Phase 1A） |
| D3 | Watchdog | 移除官方进程，保留 no-op 方法（Phase 1B） |
| D4 | 网易盒子 / HSAng | **保留并声明**（2026-11-23）；原决定不做 Frida/AI2/AI3，已由 D11 修订 |
| D5 | 游戏插件 | 使用重建插件，去官方租约（Phase 1C） |
| D6 | 单文件 exe 底座 | **自建 single-file**（2026-11-23）：`dotnet publish` 自包含单文件，84.9 MB；官方 apphost 仅用于验证扫描/回退 |
| D7 | 网页远控 / GoldStudio | 网页门户/远程命令已移除；保留 GoldStudio 专用同步（`StudioSyncClient`/`studio-sync.bin`） |
| D8 | App 层战网 Token/DPAPI | **保留并声明**（2026-11-23）：`login-credential.bin` 仍由 Windows DPAPI 保存，用于自动启动/定时/多账号；门禁按声明项处理 |
| D9 | 插件遥测改写 | 已移除（Phase 1C） |
| D10 | 运行态数据清理 | **安全清理已执行**（2026-11-23）：Ai2/Ai3/Backups/Updater/缓存/RuntimeImages/license-auth/remote-control 已移入隔离；账号与 Token 保留；完整重置未执行 |
| D11 | AI3.0 恢复 | **恢复 AI2.0/2.1 与 AI3.0 策略（2026-11-23），保持无 Frida**：复用官方 AI3 原生读局与网易直连代码；鉴权改为读取 `%APPDATA%\HSAng\user.dat` 建立会话，profile 缺失/失效时启动 HSAng 并轮询登录资料，不再注入盒子。详见 `docs/AI3-RESTORE-REPORT.md` |

## 当前明确保留

- 网易盒子 / `HSAng.exe`（仅 Core，见 `docs/EXTERNAL-DEPENDENCIES.md`）
- AI2.0/2.1 / AI3.0 策略（D11）：原生读局 + 网易直连推荐；鉴权优先读
  `%APPDATA%\HSAng\user.dat`，不注入盒子；用户资料失效时才启动 HSAng 等待登录
- 网易直连接口 `hs-api.lushi.163.com`（仅 Core，见 `docs/EXTERNAL-DEPENDENCIES.md`）
- 本机网易推荐会话 profile：`%LOCALAPPDATA%\HsAuto\Ai2\request-profile.dpapi`
  （Windows DPAPI，熵 `HsAuto.NeteaseDirectRequestProfile.v1`）
- BepInEx/Doorstop 运行时
- `hdt_v2.dll` / `hsloader.dll`（官方原生加载器）
- `hdt_v3.dll`（官方 WebView 兼容层）
- `Data/hdt-by-id.json`
- 环境安装包（可选）
- 本地战网 Token：`%LOCALAPPDATA%\HsAuto\login-credential.bin`（Windows DPAPI，
  仅当前用户可解密；用于自动启动与多账号调度）

## 当前明确移除

- 官方更新通道/Updater/PackageInfo/完整性清单
- Watchdog
- 插件官方租约、能力校验、TokenLogin/DPAPI、遥测改写
- Frida / `frida-clr` 注入与盒子原包监听（AI2/AI3 已用 Frida-free 鉴权恢复，D11）
- 本地 `LicenseSession`/卡密授权占位（Phase 2E）
