# AI3.0 恢复报告（D11）

> 2026-11-23

## 1. 背景

D4 原决定保留网易盒子/HSAng，但不恢复 Frida/AI2/AI3。用户随后要求恢复
AI3.0，并接受少量的盒子启动；同时希望尽量避免 Frida 注入。D11 据此修订：
恢复官方 0.9.75 的 AI2.0/2.1 与 AI3.0 策略，保留 AI3 原生读局和网易直连
推荐，但把官方 Frida 采集替换为无注入的鉴权引导。

## 2. 恢复内容

从 `<OFFICIAL_CORE_SOURCE>` 恢复：

- `HsAuto.Core.Automation`（14 个文件）：
  `NeteaseAccountSession`、`NeteaseDirect*`、`NeteaseZlibCodec` 等。
- `HsAuto.Core.Strategy`（12 个文件）：
  `NeteaseDirectArena*`、`NeteaseDirectBattlegroundsStrategy`、
  `NeteaseDirectConstructedStrategy`、`NeteaseNativeArenaStrategy`、
  `NeteaseNativeBattlegrounds*`、`NeteaseNativeConstructedStrategy` 等。
- `HsAuto.Core.zlib1.dll`：作为 `EmbeddedResource` 嵌入 Core，供网易直连
  压缩/解压使用。

UI 侧恢复：

- `ArenaStrategyCatalog`：支持 `NeteaseNativeArena`（更强AI3.0）与
  `NeteaseDirectArena`（更强AI2.0）。
- `BattlegroundsDuosStrategyCatalog`：支持 `NeteaseNativeBattlegroundsDuos`
  （AI3.0 双人）。
- `DeckImportProfilePolicy`：高级策略恢复为 `NeteaseNativeConstructed`。
- `Form1`：恢复酒馆、传统、竞技场、双人策略的工厂、标签、解析和下拉选项：
  - 酒馆：内置酒馆 / 超强AI / 超强AI2.0 / 超强AI3.0；
  - 传统：传统基础 / 最强AI / 最强AI2.0 / 最强AI2.1 / 最强AI3.0；
  - 竞技场：更强AI / 更强AI2.0 / 更强AI3.0；
  - 双人：内置双人 / AI3.0 双人。

## 3. Frida-free 鉴权

官方 `NeteaseDirectProfileBootstrapper` 会在盒子进程内注入 Frida 采集请求
profile。清理版将其替换为无注入实现：

1. 读取 `%APPDATA%\HSAng\user.dat` 中的网易盒子登录 token；
2. 调用 `https://hs-api.lushi.163.com/hs/i/initbox_with_tokenverify` 建立
   会话并在线验证；
3. 将验证后的会话以 DPAPI 保存到
   `%LOCALAPPDATA%\HsAuto\Ai2\request-profile.dpapi`（当前用户，熵
   `HsAuto.NeteaseDirectRequestProfile.v1`）；
4. 若 `user.dat` 缺失/失效，启动 `HSAng.exe` 并轮询该文件，等待用户在盒子
   内登录；不会注入盒子，也不会加载 `frida-clr`。

同时修复了独立鉴权进程入口：`Program.TryExecuteSinglePurposeCommand` 重新
识别 `--ai2-auth-worker` 并调用 `NeteaseDirectAuthenticationWorker.Run()`。
没有该入口时，工作进程会误走主程序互斥体并立即退出，导致 AI3.0 一直等待
鉴权。该问题在首次实测中发现并修复。

## 4. 门禁

- `tools/verify_release.py`：
  - `HSAng.exe` 继续只允许出现在 `HsAuto.Core.dll`；
  - 新增 `lushi.163.com`，只允许出现在 `HsAuto.Core.dll`；
  - `frida-clr` 仍在 `BANNED` 中。
- 重新构建严格门禁结果：
  - 62 个文件，0 violations，0 warnings；
  - 0 binary hits，7 declared，0 frontend hits；
  - 声明项：`TokenLogin` ×2、`login-credential.bin` ×3、`HSAng.exe` ×17、
    `lushi.163.com` ×7；
  - `RESULT: PASS`。

最终版本（去掉运行日志中的 “Frida-free” 字样后）再次构建并复测：

- 严格门禁仍为 62 个文件、0 violations、0 binary hits、7 declared、
  `RESULT: PASS`；
- 启动冒烟：`23:33:40 酒章 界面已就绪 · 0.9.75`，Bai UI 正常加载；
- 产物：`out/release/HsAuto.exe` 85,187,849 B，
  sha256 `D5C2690D…422B28`。

## 5. 实测（账号 test-account）

环境：`<HEARTHSTONE_DIR>`，账号 `test-account`（KR），模式 `酒馆战棋`，策略
`超强AI3.0`。测试时 HSAng 未运行。

关键日志（测试时的 `out/release/Data/logs/controller.log`；最终重建已清理该日志，
以下为测试会话中的原始引文）：

```text
[23:06:02] 超强AI3.0 鉴权采集进度：正在使用本机盒子登录资料建立独立推荐会话
[23:06:02] 超强AI3.0 鉴权采集进度：独立推荐会话已在线验证，全部账号可复用，本次无需启动盒子
[23:06:03] 超强AI3.0 直连源已初始化：接口=zq_substep，共用最强AI2.0的本机DPAPI鉴权；盒子内存读取=0。
[23:06:03] 超强AI3.0 已就绪：只执行网易接口战棋方案A（主 data）操作，忽略方案B，不回退内置酒馆策略。
[23:06:31] 超强AI3.0 直接推荐：回合=3，HTTP=225ms，局面=7995/2251字节，A打法=1，站位=0；盒子内存读取=0。
[23:06:31] 超强AI3.0 收到盒子操作：盒子回合 3，option=3，choice=3108，步骤 1/1，buy。
[23:06:31] 超强AI3.0 操作已映射：buy -> BuyMinion。
[23:06:31] 写入动作 #140: BuyMinion 1037: 超强AI3.0 执行盒子 buy
```

结论：

- 鉴权走 `user.dat` + 网易在线验证，**没有启动 HSAng**；
- AI3 原生读局与 `Power.log` 绑定成功；
- 网易直连推荐在 225 ms 内返回，并映射为 `BuyMinion` 执行；
- 日志明确显示 `盒子内存读取=0`，说明没有依赖 Frida 或盒子内存。

对局结果：

- AI3.0 接管时当前对局已进行到第 3 回合；接管后持续给出推荐并执行
  BuyMinion / PlayCard / UseHeroPower / UpgradeTavern / RefreshTavern /
  FreezeShop / ReorderBoard 等操作。
- `23:27:18` 日志：`已确认酒馆战棋结算：第 3 名。`，随后
  `战绩已保存：酒馆战棋，第 3 名`。
- 结算后脚本自动进入下一局；`23:31:48` 已从第 1 回合打到第 7 回合招募，
  期间仍持续输出 `直接推荐`（HTTP 约 50–120 ms）并执行站位确认。
  `23:31:49` 手动停止脚本，客户端保持运行。
- 测试期间 `Get-Process HSAng` 始终为空；独立鉴权进程在空闲后自行退出。

## 6. 已知限制

- AI3/AI2 依赖网易 `hs-api.lushi.163.com`；接口不可用时只会等待重试，不会
  回退内置策略。
- `user.dat` 有效时无需盒子；失效时需要启动 HSAng 并重新登录。无 Frida 模式
  不会从盒子进程直接采集 profile。
- 本次只实测酒馆战棋 `超强AI3.0`；传统 `最强AI3.0`、竞技场 `更强AI3.0`、
  `AI3.0 双人` 尚未做完整对局测试。
- `request-profile.dpapi` 是网易会话凭据，不是战网 Token；仍按本机 DPAPI
  凭据处理，不要随发布包分发。

## 7. 构建与回退

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build-release.ps1
```

如 AI3 恢复导致构建/门禁问题，可回退到 D6 官方 apphost 重打包：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\build-release.ps1 -UseOfficialRepack
```

AI3 代码本身可通过移除新增的 `NeteaseDirect*` / `NeteaseNative*` 文件和
`Program` 的 `--ai2-auth-worker` 入口回退；但这会同时移除 AI2/AI3 策略。
