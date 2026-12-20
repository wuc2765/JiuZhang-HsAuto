# 清理决策记录

> 初始决策：2026-11-23 · 最近更新：2026-12-20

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
| D9 | 插件遥测改写 | 已移除（Phase 1C）；**2026-12-14 由 D14 修订：允许在自建插件中显式采纳并声明反检测实现** |
| D10 | 运行态数据清理 | **安全清理已执行**（2026-11-23）：Ai2/Ai3/Backups/Updater/缓存/RuntimeImages/license-auth/remote-control 已移入隔离；账号与 Token 保留；完整重置未执行 |
| D11 | AI3.0 恢复 | **恢复 AI2.0/2.1 与 AI3.0 策略（2026-11-23），保持无 Frida**：复用官方 AI3 原生读局与网易直连代码；鉴权改为读取 `%APPDATA%\HSAng\user.dat` 建立会话，profile 缺失/失效时启动 HSAng 并轮询登录资料，不再注入盒子。详见 `docs/AI3-RESTORE-REPORT.md` |
| D12 | 移植 0.9.80 兼容修复 | **已合入主线（`e3a91ab`，2026-12-02）**：AI3.0 支持 Unity 6 Mono 运行库、修复新版竞技场补牌后弃牌、内置中文卡牌库更新至 0.9.80（36,802 张）、移除已结束周年活动自动领取。详见 `D:\AutoHS\dist\RELEASE-NOTES-D12.md` |
| D13 | 移植 0.9.82–0.9.89 可用特性 | **已合入主线（`30a1717`，2026-12-13）**：移植时空酒馆残留卡牌隐藏、0.9.89 卡牌库（36,803 张）、AI3.0 坟场 >100 修复、主菜单稳定等待、拟人延迟与距离感知拖拽、一键修复保留设置与旧运行目录清理、每周定时重启、竞技场金币预算、传说补丁自动安装；跳过 GoldUnlock、随机运行镜像、插件改名与版本伪装。详见 `docs/PORT-0.9.89-REPORT.md` |
| D14 | 0.9.89 领先架构与反检测深度复刻 | **已实施（2026-12-14，修订 D9）**：① 彻底退役官方闭源原生组件 `hdt_v2.dll` / `hsloader.dll` / `hdt_v3.dll`，插件转为纯托管并更名为中性隐匿名 `overlay_bridge.dll`（发布白名单 62→59 文件，BepInEx 运行时 40→38 文件），安装器按哈希/程序集名安全清理旧组件；② 在自建插件中显式采纳 `AttackInputMethodCorrection`（采用中性 Harmony ID `local.overlay.input-telemetry`，由 `tools/antidetection-declarations.json` 严格限定仅允许出现在 `@plugin`）并复刻 `RuntimeImageLauncher.WindowTitle` 随机窗口标题隐匿（WinForms 与 WebView2 同步）；③ 复刻 `MemoryFailure` 内存溢出恢复、`SetRotationNewPlayerPopup` 弹窗关闭、`JourneyProgressionCoordinator`（SPJ 征程推进，默认关闭）、补齐 D11 遗留的竞技场/传统/战棋 AI2/AI3 选牌与原生读局接线、盒子 3 分钟绑定超时、战网 401 即时拒绝识别、开局延迟停机二次复核、Web 竞技场预算即时校验与全局炉石路径选择器。仍严格禁止卡密/租约/Updater/Watchdog/Frida/官方品牌与版本伪装。 |
| D15 | 移植官方 0.9.91–0.9.97 全部可用更新与跨层加固 | **已实施（2026-12-19，`0.9.75-clean.5`）**：① 完整同步官方 `0.9.97` 可用功能：账号详情“一键开启所有卡包”（含数量确认、批次上限 `PackBatchLimits`、中途取消、会话绑定与异常防卡死）、当前版本卡牌收藏进度统计（按品质展示与缓存）、“不换友谊赛”任务保护、成就领取 30 秒无弹窗回执延后复核（`AchievementAcknowledgementWait`）、主界面稳定等待与弹窗识别（`CardListPopup` / 退环境 / 回归玩家）、传统对局烧绳 `TIMEOUT` 状态跨回合失效修复与触点随机抖动（`HumanizedVisualPoints` / `VisualContact`）、AI3.0 开局读局启动重试（`Ai3ReaderStartup`）与 `Power.log` 开局失步重放恢复（`Ai3OpeningLogRecovery` + 代际快照一致性锁）、战棋 AI3.0 站位后继续决策与剩余铸币二次复核、账号“导入账号 / 导出账号”简洁版与完整版切换、控制台底栏快捷开关与到期剩余天数、`CloseToTray` 新安装默认关闭、启动/安装时 `overlay_bridge.dll` 一致性校验及 GoldStudio 大厅最终复核；② 安全迁移官方 `0.9.91–0.9.97` 伪装插件名 `firestone.dll`（严格校验 `HsAuto Unity Bridge` 元数据与程序集身份，绝不误删第三方同名 DLL，并纳入 `verify_release.py` 门禁）；③ 修复传统 AI2/AI3 `_enableDirectCompatibility` 与直连/战棋二次推荐鉴权异常传播、补齐缓存与协调器 `MemoryFailure.Is` OOM 保护、升级严格门禁默认直接解包扫描实发 `out/release/HsAuto.exe`；继续排除官方 `SessionGrant`/`VerifiedLease` 商业租约、差分更新器、Watchdog、Frida 与官方品牌。 |
| D16 | 登录协议与独立监控 | 修订 D3。原生登录时对匹配的协议弹窗执行一次“继续”。每个账号使用 HsAuto.exe 独立监控进程，支持心跳、进度、游戏窗口和控制台异常恢复。 |

## 当前明确保留

- 网易盒子 / `HSAng.exe`（仅 Core，见 `docs/EXTERNAL-DEPENDENCIES.md`）
- AI2.0/2.1 / AI3.0 策略（D11）：原生读局 + 网易直连推荐；鉴权优先读
  `%APPDATA%\HSAng\user.dat`，不注入盒子；用户资料失效时才启动 HSAng 等待登录
- 网易直连接口 `hs-api.lushi.163.com`（仅 Core，见 `docs/EXTERNAL-DEPENDENCIES.md`）
- 本机网易推荐会话 profile：`%LOCALAPPDATA%\HsAuto\Ai2\request-profile.dpapi`
  （Windows DPAPI，熵 `HsAuto.NeteaseDirectRequestProfile.v1`）
- BepInEx/Doorstop 运行时（38 个文件，已退役 `hdt_v2`/`hsloader`/`hdt_v3`）
- 自建纯托管游戏插件 `overlay_bridge.dll`（含 D14 显式声明的 `AttackInputMethodCorrection` 攻击输入遥测纠正，中性 Harmony ID `local.overlay.input-telemetry`）
- `Data/hdt-by-id.json`（已与官方 0.9.97 逐字节复核一致，36,803 张中文卡牌库，存放于 `build-inputs/official-runtime/`）
- 环境安装包（WebView2 与 VC++ x64/x86，已迁入 `build-inputs/installers/` 与旧 `dev/` 目录解耦）
- 本地战网 Token：`%LOCALAPPDATA%\HsAuto\login-credential.bin`（Windows DPAPI，
  仅当前用户可解密；用于自动启动与多账号调度）

## 当前明确移除

- 官方更新通道/Updater/PackageInfo/完整性清单
- 官方 Watchdog 二进制（D16 自建独立进程）
- 插件官方租约、能力校验、TokenLogin/DPAPI、官方原始遥测改写（D14 自建显式声明实现除外）
- 已退役官方闭源原生组件与旧版/伪装插件名：`hdt_v2.dll`、`hsloader.dll`、`hdt_v3.dll`、`hswebcompat.dll`、`HSA_v3.dll` 与旧名 `hdt.dll`/`heart_overlay1.dll`/`firestone.dll`
- Frida / `frida-clr` 注入与盒子原包监听（AI2/AI3 已用 Frida-free 鉴权恢复，D11）
- 本地 `LicenseSession`/卡密授权占位（Phase 2E）
