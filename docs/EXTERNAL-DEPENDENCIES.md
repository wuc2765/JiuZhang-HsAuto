# 外部依赖声明

本文件记录开源清理版**明确保留**的外部依赖，以及门禁对它们的处理方式。

## 1. 网易炉石盒子（HSAng）

- 用途：
  - 传统/酒馆/竞技场的“最强AI / 超强AI / 更强AI”盒子策略依赖官方网易炉石盒子；
  - AI2.0/2.1 与 AI3.0 策略（D11）通过盒子登录资料建立网易直连会话，并用
    AI3 原生读局代码获取局面；推荐请求直接发给网易接口。
- 行为：
  - 优先读取 `%APPDATA%\HSAng\user.dat` 中已登录的 token，调用
    `initbox_with_tokenverify` 建立会话；成功时**不需要启动盒子**。
  - 若 `user.dat` 缺失或 token 失效，客户端会启动 `HSAng.exe` 并轮询该文件，
    等待用户在盒子内完成登录；不注入 HSAng，不使用 Frida。
  - 盒子策略本身仍会检测运行中的 `HSAng.exe`，必要时启动/重启它，并通过本地
    进程读取盒子提供的推荐/胜率数据。
- 前提：用户需自行安装并登录官方网易炉石盒子；`user.dat` 有效时 AI3.0 可直接
  运行，失效时需打开盒子重新登录。内置策略仍可完全离线使用。
- 不随包分发：`HSAng.exe` 不在发布目录中。
- 门禁：`HSAng.exe` 仅允许出现在 `HsAuto.Core.dll`（Box/AI3 集成代码）；出现在
  UI、插件或其他二进制中仍视为违规。实现见 `tools/verify_release.py` 的
  `DECLARED_EXTERNAL`。

## 1.1 网易直连推荐接口（AI2/AI3）

- 地址：`https://hs-api.lushi.163.com/hs/...`（仅 HTTPS）。
- 用途：AI2.0/2.1、AI3.0 把局面发送给网易接口，获取选牌/战棋推荐与胜率。
- 鉴权：本机 `%APPDATA%\HSAng\user.dat` 的网易盒子登录资料；会话 profile 以
  Windows DPAPI 保存到 `%LOCALAPPDATA%\HsAuto\Ai2\request-profile.dpapi`
  （当前用户范围，熵 `HsAuto.NeteaseDirectRequestProfile.v1`）。
- 不随包分发：接口地址是代码常量；不会上传战网 Token，只发送网易盒子会话和
  游戏局面。
- 门禁：`lushi.163.com` 仅允许出现在 `HsAuto.Core.dll`；其他二进制命中即失败。
- 风险：该接口是官方网易盒子的外部服务，可能变更或停止；接口不可用时 AI3.0
  会等待重试，不会回退到内置策略。

## 1.2 AI3 原生读局

- `Ai3PredictStateSource` / `Ai3BattlegroundsStateSource` 使用跨进程原生读取
  获取炉石局面，并绑定 `Power.log` 增量状态；不注入 HSAng。
- 相关代码来自官方 0.9.75 Core，已在清理版中恢复；不含 Frida / `frida-clr`。

## 2. BepInEx / Doorstop

- `BepInEx.Runtime` 40 个文件，来自官方包携带的 BepInEx/Harmony/Doorstop 运行时。
- 第三方开源组件；保留用于游戏注入与 Harmony 补丁。

## 3. HsAuto 原生加载器（保留但声明）

- `BepInEx.Runtime/BepInEx/hsreplay/hdt_v2.dll`
- `BepInEx.Runtime/BepInEx/native/hsloader.dll`
- 两者同 sha256 `cd9f4041…`，是官方 HsAuto 原生输入加载器；重建插件仍 P/Invoke
  `hs_loader_imports/rejections/activate`，因此暂时保留。
- 长期计划：重建自有加载器或移除原生输入路径。

## 4. WebView 兼容层

- `hdt_v3.dll`：官方构建的 WebView 兼容 patcher，安装器强制要求，缺失会阻止 BepInEx
  安装。暂时保留并声明；长期从源码重建。

## 5. 数据与安装包

- `Data/hdt-by-id.json`：游戏卡牌数据。
- `环境安装包/`：微软签名的 WebView2 / VC++ 运行库，可选。

## 6. GoldStudio 同步通道

- `StudioSyncClient` 保留 `/hubs/remote` 同步，仅用于 GoldStudio/邮箱登录/账号映射。
- 网页门户、远程业务命令、设备名称管理、`PortalUrl`、`remote-control.bin` 已删除。
- 本地状态文件改为 `%LOCALAPPDATA%\HsAuto\studio-sync.bin`（DPAPI 熵
  `HsAuto.StudioSync.v1`）。
- 该通道依赖项目自有/部署的同步服务器；不再是官方网页远控入口。

## 7. 本地战网 Token 存储

- 决策 D8（2026-11-23）：保留并声明。
- `%LOCALAPPDATA%\HsAuto\login-credential.bin` 保存账号配置与战网 Token，
  使用 Windows DPAPI（当前用户范围、熵 `HsAuto.TokenLogin.v1`、文件版本 14）。
- 启动账号前会把 Token 以 DPAPI 形式写入
  `HKCU\Software\Blizzard Entertainment\Battle.net\Launch Options\WTCG`
  的 `WEB_TOKEN` 值，启动完成后立即清除；这是 Battle.net 自动登录所需。
- Token 不随发布包分发。除本机 DPAPI 文件外，Token 还会出现在：
  - 账号备份/导出 JSON（定时备份与桌面“导出所有账号信息”，明文）；
  - `导入 token` / `查看 token` 的文本与剪贴板；
  - GoldStudio/远程同步的 `SyncDevice` 上传（服务端会收到账号 Token）；
  - 邮箱登录回执 `%LOCALAPPDATA%\HsAuto\email-login-receipts\*.bin`
    （DPAPI 无熵，上传成功后清除）。
  
  如需 Token 完全不离开本机，请勿启用 GoldStudio/远程同步，也不要导出或备份账号。
- 门禁：`TokenLogin`/`login-credential.bin` 只允许出现在 `HsAuto.dll` 与其
  bundle 副本（以及 `login-credential.bin` 在 `HsAuto.Core.dll` 的修复保留名），
  实现见 `tools/verify_release.py` 的 `DECLARED_LOCAL_CREDENTIALS`。
- AI2/AI3 另存网易推荐会话 profile：
  `%LOCALAPPDATA%\HsAuto\Ai2\request-profile.dpapi`（Windows DPAPI、当前用户、
  熵 `HsAuto.NeteaseDirectRequestProfile.v1`）。它由本机 HSAng 登录资料派生，
  不是战网 Token，也不随发布包分发。

## 8. 已移除，不得重新引入

- Frida / `frida-clr` 注入、盒子原包监听
- 官方 Gitee 更新通道、RSA 更新签名公钥、官方更新标记
- 官方 Watchdog / Updater / `PackageInfo.json` / 5 份官方完整性清单
- 插件官方租约（官方租约标记、RSA-3072 公钥、能力环境变量）
- 插件 `AttackInputMethodCorrection` 遥测改写

> AI2/AI3 策略本身已在 D11 中恢复（无 Frida）；`frida-clr` 仍由门禁禁止。
> 网易直连接口与 AI3 原生读局见第 1.1、1.2 节。

门禁会阻止上述字符串重新出现在 `HsAuto.Core.dll` / `HsAuto.dll` / `hdt.dll` 中。
