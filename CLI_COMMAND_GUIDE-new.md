# CLI 命令手册

> 以 `src/Wbh.App/Cli.cs` 的实际实现为准。`wbh.exe --help` 的输出见文末附录；凡 help 未列出但代码已实现的命令，本文标注「help 未列出，代码已实现」。

## 0. 可执行文件与调用方式

- **文件**：`wbh.exe`（发布包根目录）。所有命令都通过它调用：`wbh.exe <命令> [参数]`
- **权限**：exe 带 `requireAdministrator` manifest。**任何命令都必须以管理员身份运行**；普通权限直接调用会报「请求的操作需要提升」（这是实测行为，不是 bug）。
- **工作目录**：代码内部所有路径均用 `AppContext.BaseDirectory` 拼接（提权后当前目录可能变成 `System32`），**所以从任意目录调用都可以**，但建议 `cd` 到 exe 所在目录，便于 `--save` 落盘。
- **输出编码**：UTF-8；`--json` 模式下中文不转义（`UnsafeRelaxedJsonEscaping`），字段名 snake_case，与旧 `detect.ps1` 兼容。
- **退出码**：`0` = 成功 / 判据通过；`1` = 设备不可用 / 判据不通过；`2` = 用法错误（未知命令、缺参数）。

### 全局参数

| 参数 | 含义 |
|---|---|
| `--json` / `-j` | 以 JSON 输出，便于脚本比对 |
| `--save <路径>` | 把输出同时写入文件（提权/无控制台时取证用）；UTF-8 无 BOM |
| `--apply` | **写操作的开关**；不带时所有写命令只做 DryRun，不改系统 |
| `--kind MTT\|Zako` | 指定虚拟屏类型（用于 `display bind/unbind`） |
| `--role display\|compute` | 指定实体显卡角色（用于 `physical`，默认 `display`） |
| `--prefer MTT\|Zako` | 偏好驱动（用于 `display plan/bind` 与 `launch`） |
| `--allow-zako` | 实验开关：没串流且 Sunshine 未运行时给 Zako 打分加权 +5，允许它跑达芬奇。默认关，GUI 不暴露 |
| `--mode <模式>` | 启动模式（用于 `launch`，见 §6） |
| `--wait <秒>` | 启动等待秒数（用于 `launch`，默认 0） |
| `--clean-delay <秒>` | 清理延迟（用于 `launch`，默认 20） |
| `--session` | 守卫会话模式（用于 `guard watch`，见第 10 节） |
| `--host-pid <pid>` | 守卫跟随的宿主 PID（用于 `guard watch/watchdog`，见第 10 节） |

> 参数顺序：选项可出现在命令前后；`--apply` / `--session` 是开关（无值），其余选项必须是 `--name value` 成对出现。

---

## 1. `status` — 完整只读检测

```
wbh.exe status [--json]
```

调 `DetectCore.Status()` 一次性流水线，输出硬件结构、算卡/显示卡、驱动模式（WDDM/TCC）、虚拟屏安装与启用状态、串流状态、Studio 授权、绑卡提示等。与旧 `detect.ps1` 的**结论**对齐（四项）。纯只读，退出码 0。

### 1.1 两个 GL/ FULL 字段别混用（2026-12-09）

`status --json` 里有两个容易混淆的字段，含义完全不同：

| 字段 | 含义 | 能证明什么 |
|---|---|---|
| `gl_context` | **上次由工具箱启动**时固化的 GL 落点（`launch-timing.json`，只在 verdict=SUCCESS 时写） | 只能证明"那一次"落了算卡；用户自己双击打开达芬奇后此值不变，**不能证明当前会话** |
| `health` | **当前会话**实时快照（`ResolveHealthCore.Snapshot()`） | 按 `BMD_BUILD_UUID` 切出最后一段会话，给本次 GL 落点 + FULL 错误 + 观测时间 |

`health` 的关键字段：

- `started_by_toolbox` / `reliability`：当前 Resolve 进程的 PID 是否匹配 `zako-active.flag` / `mtt-active.flag`。**手动启动的照样给数据，但 `reliability=observe-only`，前端必须标注"仅供观察"**，不得冒充本工具结果。
- `session_anchor_found`：是否成功切出会话。false 表示退回日志尾部原文，**不能当本次会话结论**。
- `full_error` / `full_evidence`：本次会话内是否命中统一错误集合（`cudaErrorOperatingSystem` / `GPU memory is full` / `FULL_ERROR`），附最多 3 条原始日志行作依据。
- `session_start` / `observed_at` / `log_last_write`：会话起点、观测时间、日志最后写入时间。

**边界必须说清**：`health.full_error=false` 只代表"**当前会话截至观测时刻、在启动与加载阶段**没命中错误标记"，**不覆盖用户进项目点播放之后才弹的 FULL**。要在播放后复核，重新跑一次 `status --json` 看 `health`。

判据唯一实现：`src/Wbh.Core/Detect/ResolveHealthCore.cs`。启动循环的 FULL 检测、启动前门禁 `CheckResolveState`、本字段三处共用 `IsFullError()`，不再各写一套字符串集合。

## 2. `selftest` — IOCTL 契约静态自检

```
wbh.exe selftest [--json]
```

不需要驱动在场，静态核对 IOCTL 常量 / 结构体布局 / GUID（见 `CODEBUDDY.md` 第 5 节）。

## 3. `ping` — 只读存活探针

```
wbh.exe ping [--json]
```

`IOCTL_VDD_PING`（无 payload）探针，只证明 DeviceIoControl 返回 true。

## 4. `caps` — 查询帧通道能力

```
wbh.exe caps [--json]
```

`IOCTL_VDD_QUERY_FRAME_CHANNEL_CAPS`，返回 32 字节结构；三项强判据：返回成功 + 长度=32 + 固定字段匹配（`Size=32`、`Version=1`）。

## 5. `probe` — 组合探针

```
wbh.exe probe [--json]
```

`ping` + `caps` 组合，输出四条判据（成功 / 长度 / 固定字段 / 综合结论）。

## 6. `whoami` — 权限与接口状态

```
wbh.exe whoami [--json]
```

查看当前进程是否管理员 + Zako 控制接口实例数（`CreateFile err=5` 排查用）。

## 7. `log` — 查看 GUI 执行日志

```
wbh.exe log
```

打印 GUI 日志路径 + 最近 40 行。日志在 `%APPDATA%\wbh\logs`。

---

## 8. `display` — 虚拟屏配屏与绑卡

```
wbh.exe display plan|safety|bind|unbind|setres [--apply] [--kind MTT|Zako] [--prefer MTT|Zako]
```

默认 verb：`plan`。写操作（`bind`/`unbind`/`setres`）**必须显式 `--apply`**，否则只 DryRun。

| verb | 行为 | 默认/参数 |
|---|---|---|
| `plan` | 一键配屏决策（DryRun，不改系统），输出 ok / target / compute / needRestart / actions 明细 | 门槛一票否决 → 真信号 → 场景权重 → 健康候选间打分 |
| `safety` | 串流安全判据：streaming / canTouchZako / client / logPath / reason | 读 Sunshine 日志尾部事件，**不看进程名** |
| `bind` | 应用配屏方案（别名 `apply`） | `--prefer` 指定偏好 |
| `unbind` | 解绑 | `--kind` 指定 MTT/Zako，默认 Zako |
| `setres <宽> <高>` | 设置分辨率 | 缺宽高报用法错误（退出码 2）— 见下方说明 |

> `setres` 的完整用法：`wbh.exe display setres <宽> <高> [--apply]`。

## 9. `launch` — 启动达芬奇

```
wbh.exe launch [--mode Normal|Auto|AutoClean|Preview|Headless]
               [--wait 秒] [--clean-delay 秒] [--prefer MTT|Zako] [--allow-zako]
```

> `--allow-zako` 是实验判据（2026-12-08）：**没串流 + Sunshine 未运行**时 Zako 得分 +5，可能超过 MTT 被选中跑达芬奇。串流中 Zako 仍被场景否决，绝不会被加权顶上来。此路线实测 `GL_ON_WRONG_GPU` 概率高，默认关闭，仅 CLI 显式传才生效。

默认 mode：`Normal`；`--wait` 默认 0，`--clean-delay` 默认 20。

| 模式 | 含义 |
|---|---|
| `Normal` | 标准全自动：配屏 + 绑卡 + 启动达芬奇 + 等 context 固化 |
| `Auto` | 自动模式 |
| `AutoClean` | 启动后自动清理虚拟屏 |
| `Preview` | 只预览决策，不改系统 |
| `Headless` | 无头串流：不配屏、不碰 Zako（Sunshine 已建好），只启动达芬奇；要求已有一块启用的 Zako/MTT 虚拟屏，否则 `VDD-NOT-READY` |

启动过程中实时解析达芬奇日志的 GL 落点，输出「OpenGL 回落到计算卡（绿）/ 回落错误到亮机卡（红）」人话结论。

### 9.1 `quick` — 一键启动（路线 A，新主页默认按钮，2026-12-11 新增）

```
wbh.exe quick [--json]
```

**和 `launch` 的本质区别**：`quick` 是路线 A——**只注册 ICD + 启动达芬奇，零虚拟屏、零黑屏、零切屏**。对应 2026-12-10 18:08 端到端实测通过的默认路线（零虚拟屏 + 只改 ICD）。`launch` 那套会黑屏倒计时、建虚拟屏、切屏、清屏，是给串流/复杂拓扑用的，两者不是一回事。

| 行为 | 说明 |
|---|---|
| 流程 | `IcdSession.Begin(go:true)` 清残留 → 求解 → 备份改 ICD → 启动前门禁 → 保持 |
| 有达芬奇 | 直接 `Process.Start(Resolve.exe)`；**ICD 注册后保持，退出不还原** |
| 没达芬奇 | **不算失败**：ICD 已注册并保持，提示"装好达芬奇后直接启动即可；还原用 icd" |
| 确认 | **一点即走，无需 `--apply`**（2026-12-11 03:15 按用户要求：用户不会点第二次确认） |

> ICD 保持策略（2026-12-11 03:15 用户明确）：注册后长期保持，**退出达芬奇、重启电脑都不还原**，以后直接开达芬奇就能用。只有显式点「恢复 ICD」/ `wbh.exe icd` 才还原原厂。不再有"后台盯 PID 退出还原"的守望。

### 9.2 `icd` — 恢复 ICD（2026-12-11 新增）

```
wbh.exe icd [--apply] [--json]
```

调 `IcdApplier.Recover()`（唯一实现）：回滚最近备份 / 还原原厂显示卡 ICD / 体检死路径（`OpenGLVendorName` 指向不存在的 dll → error 126 → 整机 OpenGL 报废）。按 `State` 字段判断结果（Clean / Restored / Adopted / Repaired / Orphaned / BrokenIcd / Manual），不解析 Message。写操作需 `--apply`。

### 9.3 `lcd` — 启动 LCD 工具 BAT（2026-12-11 新增）

```
wbh.exe lcd [--apply] [--json]
```

启动独立的「达芬奇计算卡 ICD 选择显卡版」BAT（`tools/dev/lcd-bat/lcd-all.bat`，自带 UAC 自提权）。路径解析 `ResolveLcdBat()`：先 exe 同目录，再向上最多 6 级找项目根，不写死盘符。BAT 里可选计算卡 + 显示卡，功能比 `quick` 更细粒度。

**新增时间线（2026-12-11）**：02:12 用户要求把新主页两个按钮接后端；02:14 注册 `icd.recover`/`lcd.launch`；02:16 编译通过；02:18 正反用例 7/7。02:20 用户指出三处偷懒（默认页就新主页 / 真机没图 / 一键启动错用全自动），02:22 新增 `launch.quick` 路线 A + 背景图 data URL 注入 + 解锁判据，CLI 同步加 `quick`/`icd`/`lcd` 三命令。

## 10. `guard` — 守卫/看门狗

```
wbh.exe guard status|recover-now|watch|watchdog|stream-on|stream-off [--apply] [--session] [--host-pid <pid>]
```

默认 verb：`status`（只读，输出 streamMode / launchActive / zakoFlag / mttFlag）。

| verb | 行为 | 副作用 |
|---|---|---|
| `status` | 只读状态 | 无 |
| `recover-now` / `recover` | 杀 Resolve + `DisplaySwitch /extend` + 按串流保护清理虚拟屏 | **高副作用，必须 `--apply`**；不带则 DryRun |
| `watch` | 热键守卫（长期阻塞）：`Ctrl+Shift+Alt+L` 全禁/恢复虚拟屏；`Ctrl+Shift+Alt+X` 紧急恢复物理屏 | 常驻；带 `--session` 则达芬奇退出且空闲 30 秒后自退；带 `--host-pid` 则宿主消失立即自退 |

> **两个热键的区别（2026-12-09）**：`L` = 一键全禁/恢复所有虚拟屏设备实例（Zako/MTT/UU/Honor），**不杀达芬奇、不动驱动包、可逆**，用于关机前彻底熄灭虚拟屏、防下次开机黑屏；`X` = 原紧急恢复（杀达芬奇 + `DisplaySwitch /extend` + 拆 Zako + 禁 MTT）。全禁实现在 `Wbh.Core.Clean.VirtualDisplaySwitch`，禁用前把设备实例写入 `%APPDATA%\wbh\state\virtual-disabled.json`，再按 L 按记录还原。
>
> **为什么不是「禁驱动包」**：本机 `pnputil` 没有 `/disable-driver`，真正禁驱动包只剩 `/delete-driver`（删包、需重启、不可逆），项目约定明令禁止——实测禁虚拟显示驱动会让 HnTrustCircleService 崩溃、系统硬卡死只能强重启。禁设备实例是 WMI 可逆操作，重启后也不会卡死。
| `watchdog` | 看门狗（长期阻塞）；用法 `guard watchdog <hostPid>` | 宿主消失即清守卫标志后退出，杜绝孤儿 |
| `stream-on` / `stream-off` | 开/关串流模式标志 | 写操作，必须 `--apply`（否则 DryRun） |

> `watch` / `watchdog` / `recover` 是 help 未列出但代码已实现的 verb。

## 11. `clean` — 清理

```
wbh.exe clean virtual|reset-stuck|history [--apply]
```

默认 verb：`virtual`。

| verb | 行为 |
|---|---|
| `virtual` / `clear-virtual` | 清理虚拟屏（写操作，`--apply` 才执行） |
| `reset-stuck` | 重置卡死状态（写操作） |
| `history` | 只读，输出历史记录条数与内容 |

## 12. `physical` — 实体显卡启停与检测

```
wbh.exe physical status|enable|disable [--role display|compute] [--apply]
```

**只操作 PCI 物理显卡**，与 `display`（虚拟屏 `ROOT\DISPLAY`）严格隔离，绝不混用。2026-12-08 新增，对应 GUI 的「实体显卡精细操作」6 个按钮。

| 参数 | 含义 |
|---|---|
| `--role display` | 亮机卡（带物理屏，如 RX580）—— **默认** |
| `--role compute` | 算力卡（无物理输出，如 Tesla V100） |
| `--apply` | `enable`/`disable` 必须带才会真正执行；不带只 DryRun |

| verb | 行为 | 副作用 |
|---|---|---|
| `status` | 只读检测该角色物理卡：型号 / 驱动 / 当前状态 / 问题码 | 无，不需要 `--apply` |
| `enable` | 启用目标物理卡 | 写操作，需 `--apply`；安全方向，不加达芬奇运行门 |
| `disable` | 禁用目标物理卡 | 写操作，需 `--apply`；**达芬奇运行中拒绝**，失败自动回滚启用 |

**安全门（写操作前逐条过）**：

1. 只认 `PCI\VEN_` 物理设备——非物理卡（如荣耀 `INDIRECTDSP` 虚拟屏）直接拒绝，绝不误伤
2. 必须管理员权限
3. `disable` 时达芬奇若在运行 → 拒绝（`blockedByResolve=true`），防播放中途断卡
4. 禁用失败自动回滚启用，不让卡卡在半禁用状态
5. **串流中允许禁用**（用户 2026-12-08 拍板：UU/荣耀方案本就串流中禁亮机卡；断不断流留给用户实测）

**只读检测**：`wbh.exe physical status --role display` / `--role compute`。也可直接用 `wbh.exe status` 看拓扑里的物理卡与状态。

> 典型用法：先 `status` 看清目标，再 `disable --apply`；串流中禁亮机卡后，用 `enable --apply` 恢复。

## 13. `help` — 帮助

```
wbh.exe help     # 或 -h / --help；无参数直接运行 wbh.exe 则打开 GUI
```

## 14. Sunshine 本机令牌停流（实测，非 wbh 命令）

> 这组命令**不是 wbh.exe 的子命令**——2026-12-08 用户拍板放弃"向用户要账户密码"方案后，停止 Sunshine 串流改用本机令牌。凭证每次现读、不缓存（Sunshine 每次启动轮换 token），全程走 `127.0.0.1` 回环，断网 / 无 AI 密钥也可用。

**读令牌 + 查会话**（只读）：

```powershell
$TOKEN = (Get-Content "C:\Program Files\Sunshine\config\local-auth.token" -Raw).Trim()
& curl.exe -sk -H "X-Sunshine-Local-Token: $TOKEN" "https://127.0.0.1:47990/api/runtime/sessions"
```

**停掉全部串流会话**（会断客户端画面，需用户确认）：

```powershell
& curl.exe -sk -X POST -H "X-Sunshine-Local-Token: $TOKEN" `
  -w "`nHTTP %{http_code}`n" "https://127.0.0.1:47990/api/runtime/sessions/stop"
```

- 成功返回 HTTP 200 `{"status_message":"session termination requested","success":true}`；日志写 `Stopping streaming session ... reason=host_terminate`。
- 这组能力已固化进 Core：读令牌 = `SunshineApi.ReadLocalToken()`，抓会话快照 = `ReadSessionInfo()`，停流 = `StopSessions()`（详见 `src/Wbh.Core/Sunshine/SunshineApi.cs`）。CLI 目前**没有**对应的 `sunshine` 子命令，GUI 通用模式内部调用。

**几个必须记住的坑**（都来自实测）：

| 坑 | 说明 |
|---|---|
| `guard stream-off` ≠ 停流 | 它只清工具箱内部的 `stream-mode.flag`（第二道门），**不碰 Sunshine 会话**。且必须在停流**之后**跑才有效（实时会话优先） |
| token 停流不拆屏 | 走 `host_terminate`，不触发"销毁 VDD / 恢复显示"；Zako 拓展屏仍在，要拆屏得另调工具箱 `DESTROYMONITOR` |
| PowerShell 语法 | `$TOKEN=$(tr ...)` 是 bash 语法，PS 不认；`Invoke-WebRequest -SkipCertificateCheck` 仅 PS7，PS5.1 用 `curl.exe` |
| 尖括号是占位符 | 文档里的 `<...>` 不要照抄，PS 会当重定向符报语法错 |
| 手算 hash 判密码无效 | 判密码对错直接 `curl -u` 打接口（200 即对），别手算 `SHA256(密码+salt)` |

---

## 附录：`--help` 原始输出（取自 `Cli.cs` 的 `Usage()`）

```
wbh.exe —— 达芬奇计算卡工具箱

用法：
  wbh.exe                       打开界面
  wbh.exe status   [--json]     完整只读检测（与 detect.ps1 四项对齐）
  wbh.exe selftest [--json]     IOCTL 契约静态自检（不需要驱动在场）
  wbh.exe ping     [--json]     只读存活探针（无 payload）
  wbh.exe caps     [--json]     查询帧通道能力（返回 32 字节结构，强判据）
  wbh.exe probe    [--json]     ping + caps 组合，输出四条判据
  wbh.exe whoami   [--json]     查看当前是否管理员 + Zako 接口实例数
  wbh.exe log                   查看 GUI 执行日志（路径 + 最近 40 行）
  wbh.exe guard    status|recover-now|stream-on|stream-off [--apply]
  wbh.exe clean    virtual|reset-stuck|history [--apply]
  wbh.exe icd      [--apply]     恢复 ICD（回滚备份 / 还原原厂）
  wbh.exe lcd      [--apply]     启动 LCD 工具 BAT（弹 UAC）
  wbh.exe quick    [--json]      路线A一键启动：只改ICD+启动，不碰屏（一点即走，无需 --apply）
  wbh.exe launch   [--mode Normal|Auto|AutoClean|Preview|Headless]
                   [--wait 秒] [--clean-delay 秒] [--prefer MTT|Zako]
  wbh.exe display  plan|safety|bind|unbind|setres
                   [--apply] [--kind MTT|Zako] [--prefer MTT|Zako]
  wbh.exe physical status|enable|disable [--role display|compute] [--apply]
                   实体显卡只读检测/启停；达芬奇运行中拒绝禁用
  --allow-zako              没串流+Sunshine未运行时给 Zako 加权（实验，默认关）
                   注意：写操作默认 DryRun，必须显式 --apply 才执行

通用选项：
  --json                        以 JSON 输出，便于脚本比对
  --save <文件路径>             同时把输出写入文件（提权/无控制台时取证用）

退出码：0=成功 1=设备不可用/判据不通过 2=用法错误
```
