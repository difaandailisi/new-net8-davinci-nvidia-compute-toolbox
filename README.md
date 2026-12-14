<div align="center">

# 达芬奇 NVIDIA 计算卡工具箱（C# .NET 8 新版）
**DaVinci Resolve NVIDIA Compute-GPU Toolbox (C# .NET 8 Edition)**

**Tesla V100 等无头计算卡跑 DaVinci Resolve 的重写版**
**A rewrite for running DaVinci Resolve on headless compute cards such as the Tesla V100**

<a href="#chinese">🇨🇳 中文</a> · <a href="#english">🇬🇧 English</a>

</div>

---

<a id="chinese"></a>

## 中文

一句话：在「亮机卡 + NVIDIA 计算卡」（典型如 RX580 + Tesla V100）的双显卡机器上，把 **DaVinci Resolve 的 OpenGL/CUDA 上下文钉在同一张卡上**，绕开跨卡 interop 失败导致的假 `GPU memory is full`，并管理虚拟显示器与串流场景。

> 本仓库是 C# .NET 8 + WPF + WebView2 重写版。旧版 PowerShell / Rust 实现只作为逻辑参考，不随本仓库分发。
> **绿色免安装**：只发 zip，解压即用、删除即走，没有安装程序。

### 🔓 关于完整形态 / About the full feature set

**本工具箱的完整形态需要通过逐级解锁才能使用。** 默认主页只开放基础能力；「更多工具」里的高级项（显示缓存清理、虚拟机游戏物理屏救急、启动历史等）分布在四级解锁阶梯上，需按提示依次解锁才能看到与使用。

**如果你觉得这个工具帮你省了时间，建议关注作者和仓库**——更新、新路线和踩坑记录都发在这里：

- 作者：水芙的达芬奇（B 站）
- 仓库：[difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)（点 Star 方便下次找到）

> The full feature set is **progressively unlocked**; advanced tools appear only as you climb the four-tier unlock ladder. If this tool saved you time, **follow the author and star the repo** — updates and new routes land here first.

---

## 1. 适用范围与它解决什么

**适用**：双显卡机器——一块带物理屏的亮机卡（AMD / Intel），一块无显示输出的 NVIDIA 计算卡（Tesla / Quadro 等）；或单卡无头（只有计算卡、无物理屏）场景。

**症状**：DaVinci Resolve 时间线报 `Your GPU memory is full`，但显存没满、音频波形和时间码照走——根因是 GL context 落在亮机卡、CUDA 落在计算卡，跨卡 interop 注册纹理被拒，达芬奇内部按 OOM 处理。

**两条独立解法**（两条路都能让 GL 落到计算卡，机制不同、不是互相顶替）：

| 路线 | 机制 | 代价 |
|---|---|---|
| **A · 屏离线**（12-06 验证） | `DisplaySwitch /external` 让物理屏暂时离线，系统里没有主显示 GPU 时达芬奇 fallback 到算力卡 → `Detected 0 monitors` → GL 钉在 V100 | 物理屏黑约 40 秒，须严格按启动顺序 |
| **B · OpenGL ICD**（12-10 验证，本工具箱主线） | 在亮机卡的 OpenGL 槽写 `OpenGLVendorName=nvoglv64.dll`，把 OpenGL 调用转交 NVIDIA ICD → 屏一直在线也能落 V100 | 需改注册表（本工具自动完成、可恢复），一次注册后保持 |

**核心判据（一句话）**：决定 GL 落点的是「启动那一秒 OpenGL 被解析到哪个 ICD / 哪张卡」，而不是「有没有一块绑了算卡的虚拟屏」。绑卡 ≠ 只剩算卡屏——亮机卡没禁照样双屏、照样假 FULL。

> **时序诚实说明**：12-06 19:07 那次成功是路线 A（日志 `gl=cuda=V100 / interopFails=0`，当时尚未写 ICD），**不是**靠 ICD；ICD 是 12-10 才发现的**另一条**更优雅的路。网上/视频里"归错功劳"的说法对此不成立——那里是真赢，只是代价大。

---

## 2. OpenGL ICD 技术说明（官方出处 / 路径键值 / 本工具箱方法 / 与旧 BAT 对比）

> 本工具箱是开源项目。下面把**微软官方文档逐字记载**、**本工具箱实际写入**、以及**与旧版选择显卡 BAT 的区别**全部列明，供任何人复核与检索。不回避争议——**路是官方修的，我们在路上做的转向是自己的。**

### 2.1 官方路径与键值（微软一手文档，逐字）

- 出处：微软《Loading an OpenGL Installable Client Driver》
  <https://learn.microsoft.com/zh-cn/windows-hardware/drivers/display/loading-an-opengl-installable-client-driver>（文档标识 `ff568203`）
- 原文要点：「若要查找 OpenGL ICD 的名称，`D3DKMTQueryAdapterInfo` 在以下项中搜索注册表：
  `HKLM\System\CurrentControlSet\Control\Class\{Adapter GUID}\0000\`」
- 官方列出的值：`OpenGLDriverName`（REG_SZ）、`OpenGLVersion`（REG_DWORD）、`OpenGLFlags`（REG_DWORD），另有 32 位对应 `*_Wow`。
- 显示适配器类 GUID：`{4D36E968-E325-11CE-BFC1-08002BE10318}`。

**关键事实：微软这篇文档里 `OpenGLVendorName` 出现 0 次**（中英两个语言版本逐字计数）。它是**未被文档记载（undocumented）**的键——本工具箱从未声称"官方写了这个键"。官方记载的是 **per-adapter 槽位架构 + `OpenGLDriverName` 这个正门**。

### 2.2 本工具箱实际写的路径与键值（源码 `src/Wbh.Core/Route/IcdApplier.cs`）

| 项 | 值 |
|---|---|
| 路径 | `HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\00N\` |
| 槽位 `N` | 亮机卡（AMD RX580）槽位，**动态解析**（从 `Enum\<实例ID>\Driver` 末段由 `ResolveClassKey` 得出，不写死） |
| 写入键 | `OpenGLVendorName` = `nvoglv64.dll`（指向 NVIDIA ICD） |
| 类型 | **REG_MULTI_SZ**（铁律，见下） |
| 配套值 | `OpenGLFlags=3`、`OpenGLVersion=1` |
| 安全措施 | 写前备份原值 → 写后回读校验 → 六道门禁 → **注册后保持**（不在每次启动时重写） |

> ⚠️ **类型铁律**：若用 `-Type String` 去写 REG_MULTI_SZ 数组，两条路径会被空格拼成一个不存在的路径 → `opengl32.dll` 加载时报 `LoadLibrary failed with error 126`，**整机 OpenGL 报废**。这是 12-10 踩过的真实事故，已固化进回归测试。

### 2.3 唯一变量 A/B 证据（为什么确定是它起作用）

实验设计：让 `OpenGLDriverName` **全程保持 AMD 原值不动**、全局 `MSOGL` 键**全程不存在**，**唯一变量只有 `OpenGLVendorName`**：

| 把 `OpenGLVendorName` 设为 | `GL_RENDERER` 结果 |
|---|---|
| AMD 原值 `atio6axx.dll` | `AMD Radeon RX 580 2048SP` |
| `nvoglv64.dll` | `Tesla V100-SXM2-16GB/PCIe/SSE2`，达芬奇 `Initialized OpenGL 4.5 on 'NVIDIA Tesla V100'`、`Let There Be CUDA Light!`、三条失败标志全无 |

因变量的变化只能归因于这个唯一变量。**旁证**：2012 年 rush-zone 原帖与 2023 年巴哈姆特帖都描述"ICD loader 读此键决定加载哪个 DLL"，机制同源（一个填 AMD DLL 修 AMD 加载失败，我们填 NVIDIA DLL 来选卡）。

**已证伪的旧结论**（保留以便检索）：
- ❌「V100 没有 DisplayPort、GL 只能落 AMD」——12-10 17:00 实测：屏全在 AMD、V100 output=0，GL 照样落 V100。
- ❌「nvoglv64 会拒绝 AMD 的 DC」——12-10 17:00：DC 在 AMD，nvoglv64 照样给出 V100 上下文。
- ❌「GPUDetect 认谁为主 GPU 就决定 GL」——认 V100 为主时 GL 照样落 RX580。

### 2.4 与旧版「手动强行选择调用显卡.bat」（SELECT 显卡）对比

旧 BAT（`H:\DOWN\手动强行选择调用显卡.bat`，源自 nethe-GitHub/select_default_GPU）走的是**官方正门 + 全局改法**，与本工具箱**不同**：

| 对比项 | 旧 BAT（select_default_GPU） | 本工具箱 ICD 方法 |
|---|---|---|
| OpenGL 键 | `OpenGLDriverName` + 全局 `MSOGL\DLL` | 亮机卡槽 `OpenGLVendorName` |
| 作用域 | 全局（删所有卡的 `OpenGLDriverName`，写全局 MSOGL） | 只改一个亮机卡槽，不动全局、不删键 |
| 生效时机 | 首次使用需**重启** | 免重启；注册后保持 |
| 备份 / 回读 | 无（另存 `_OpenGLDriverName` 备份键） | 写前备份到文件 + 写后回读校验 + 六道门禁 |
| DirectX 选卡 | 写 `HKCU\Software\Microsoft\DirectX\UserGpuPreferences` | 不碰 DirectX；靠屏在线状态 + ICD 决定 GL 落点 |

**一句话**：路是官方修的（路径逐字符一致），我们在路上做的转向是自己的（值名 + 单槽 + 免重启 + 备份校验）。GitHub 上四个同类开源项目（select_default_GPU / gpu-selector / TeslaCMP / GLGpuSelect）**没有一个**用 `OpenGLVendorName`——"没人用"不等于"不生效"，只说明这条路冷门。

### 2.5 与另一个 AI 的辩证（照实记录）

另一个 AI 曾主张：`OpenGLVendorName` 只是修 AMD 老驱动加载失败的历史补丁、不是选卡开关，选卡只能靠 `OpenGLDriverName`。逐条裁定：

- **路径层：对方对，我方认。** 官方文档确实写的是 `Class\{GUID}\0000` 槽位 + `OpenGLDriverName`。
- **值名层：对方最终自己承认不成立**——其口径收敛为"只 claim 本机 A/B 实测有效"。
- **微软文档 0 次命中**印证"该键无官方文档"，但**沉默不等于否定**：它既不支持也不否定这个值名。第三方 2012/2023 帖与本机 A/B 都指向"填哪个 DLL 就加载哪个 ICD"。

### 2.6 时间线（精确到分，区分实测 / 推断）

| 时间 | 事件 | 性质 |
|---|---|---|
| 12-06 19:07 | 屏离线成功：`gl=cuda=V100 / interopFails=0`，**当时未写 ICD**（路线 A） | 实测 |
| 12-10 16:37 | 原厂干净基线：`GL_RENDERER=AMD Radeon RX 580`；备份 AMD 槽 `OpenGLVendorName=atio6axx.dll`（REG_MULTI_SZ、两条重复） | 实测 |
| 12-10 17:00 | 改 `OpenGLVendorName→nvoglv64.dll` 后 GL 落 V100、达芬奇跑通（路线 B 诞生） | 实测 |
| 12-10 某次 | rollback 用错 `-Type String` 触发 error 126 事故（整机 OpenGL 报废） | 实测事故 |
| 12-11 03:15 | ICD 改为"注册后保持"，不再每次启动重写 | 设计决策 |
| 12-11 | 辨析文档逐字核实微软文档"`OpenGLVendorName` 命中 0 次" | 实测核对 |
| 12-12 14:55–14:58 | 六源交叉核对路径层，我方认"路径与官方一致" | 实测核对 |
| 12-14 14:1x | 时序核实：19:07 成功与 ICD 无关，确认两条独立机制并存 | 实测核对 |

完整证据档案（含被推翻结论与谁推翻）：源码目录 `辨析-OpenGLVendorName是不是选卡开关-证据链-2026-12-11.md`。

---

## 3. 架构

Core + CLI + WebView2 GUI；GUI 与 CLI **共用同一套判据**（判据只在 Core 里实现一次，禁止第二份）。

| 层 | 目录 | 职责 |
|---|---|---|
| DetectCore | `src/Wbh.Core/Detect/` | 硬件/算卡/虚拟屏/授权/串流只读检测，`Status()` 一次性流水线 |
| ResolveHealthCore | `src/Wbh.Core/Detect/` | 当前会话实时 GL/FULL 判据：按 `BMD_BUILD_UUID` 切会话、按 `use_vdd` 判 Zako、标注启动归属 |
| DisplayCore | `src/Wbh.Core/Detect/` | 虚拟屏配屏决策：门槛一票否决 → 真信号 → 场景权重 → 打分 |
| DisplaySafety | `src/Wbh.Core/Detect/` | 串流安全门：`CanTouchZako`、`StreamModeLocked`、`AnyStreamActive` |
| LaunchCore | `src/Wbh.Core/Launch/` | 启动达芬奇、等 context 固化、GL 落点判定、黑屏提示、本机令牌停流 |
| GuardCore | `src/Wbh.Core/Guard/` | 全局热键守卫、看门狗、退出所有串流 |
| CleanCore | `src/Wbh.Core/Clean/` | 虚拟屏清理、恢复、智能全禁（串流中保留 Zako） |
| DisplayCacheCore | `src/Wbh.Core/Clean/` | 显示缓存清理：EDID / CRU / 三拓扑键只读清单与删除，物理屏救急 |
| SunshineApi | `src/Wbh.Core/Sunshine/` | 本机令牌查/停 Sunshine 会话（现读不缓存、断网可用、无需账户密码） |
| CLI | `src/Wbh.App/Cli.cs` | 只打印 Core 结果，**不含任何判据** |
| GUI | `toolbox/GUI原型.html` + `src/Wbh.App/MainWindow.xaml.cs` | WebView2 承载，`toolbox.local` 虚拟目录映射 |

驱动素材随程序分发在 `toolbox/vdd/`（MTT）与 `toolbox/vdd/zako/`（Zako），编译时由 `Wbh.App.csproj` 自动复制到 exe 同目录的 `vdd\`。

---

## 4. 安装与编译

### 4.1 直接用（推荐普通用户）

> **绿色免安装，不提供安装程序**：只发 zip，解压即用、删除即走，不写注册表、不装服务、没有 setup.exe。驱动/显示拓扑类工具最怕改坏系统，整目录可删可回滚；更新时覆盖解压即可。

1. 到 [Releases](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases) 下载最新 `wbh-v100.0-win-x64.zip`（当前 v100.0）
2. 解压到任意目录（**建议不要放在 `C:\Program Files`**，驱动安装和日志写入可能需要目录权限）
3. 双击 `wbh.exe`，首次会弹 UAC——本工具需要管理员权限（装驱动 / 改显示拓扑 / 改 ICD 注册表）
4. 前提：系统需有 **WebView2 运行时**（Windows 11 与较新 Win10 已内置；没有则装一次 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)）

### 4.2 从源码编译（开发者）

环境：Windows + .NET SDK 8.0（版本见 `global.json`）。

```bash
git clone https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox.git
cd new-net8-davinci-nvidia-compute-toolbox
dotnet build wbh.sln -c Release
```

产物在 `src/Wbh.App/bin/Release/net8.0-windows/`：exe + dll + `toolbox\` + `vdd\`。NuGet 源配置见 `NuGet.config`。

> 若 `wbh.exe` 正开着，编译时可能锁住 DLL（MSB3027）——请先关掉工具窗口再编译。

> **缺 MD 文档也能编译、不闪退**：`Wbh.App.csproj` 里所有 `None Include` 都带 `Exists()` 条件，删光 MD 文档仍能 0 错 0 警告编译；GUI 运行时打开本地文档处有 `File.Exists` 保护，缺失只提示"请点在线链接"，不抛异常（隔离树实测）。

---

## 5. GUI 使用

- **主页**：环境状态（硬件 / 算卡 / 驱动模式 / 虚拟屏 / 授权）、「OpenGL 落点 · 上次启动记录」+「当前会话实时状态」、一键启动、启动进度与实时日志
- **检测中心**：状态、诊断、绑卡提示、更新检查、历史；GL 行明确区分"上次启动"与"当前会话"
- **更多工具**：分组动作清单——配屏、无头串流、虚拟屏精细控制、守卫与清理、显示缓存清理、物理屏救急；**高级项按四级解锁逐步开放**；二级页返回统一回到「更多工具」
- 所有写操作（绑卡 / 解绑 / 设分辨率 / 清理）默认 **DryRun**，需显式确认才执行
- **智能启动**（新主页，零虚拟屏）：有物理屏且无串流时走路线 A 快捷启动；采一次主界面就绪 + GL 落算卡的证据填进启动详情页
- **启动项 UI 缩放提示**：所有启动项确认后自动写一条剪贴板"请设置缩放率为百分之百才能使达芬奇 UI 正常显示"——达芬奇"自动"UI scale 跟**屏幕分辨率**走，双虚拟屏下按钮会被搬到第二屏；此提示在主机端 `Ctrl+V` 可见
- **虚拟机游戏物理屏救急**（更多工具第 4 档解锁，免二次确认）：一键清全部 EDID（**含物理屏**）+ CRU 覆盖 + 三拓扑缓存 → 写审计 → 10 秒后自动重启让 Windows 重新枚举恢复；`shutdown /a` 可取消重启。解决虚拟机游戏/串流后物理屏黑屏消失（哪怕没开独占）。CLI：`wbh.exe displaycache rescue --apply`，见 [CLI 手册](CLI_COMMAND_GUIDE-new.md) §11a。

### 5.1 全局热键

> 热键由**守卫进程**注册（`wbh.exe guard watch`）。主 GUI 不注册热键——必须先点启动按钮或「开启紧急守卫」，热键才有效。

| 热键 | 行为 |
|---|---|
| `Ctrl+Shift+Alt+L` | 全禁/恢复虚拟屏切换：Zako 正被 Sunshine 虚拟屏串流使用（`use_vdd=true`）时**保留 Zako**，禁其余（MTT/UU/Honor）；读不到会话时保守保留 Zako。不杀达芬奇、不动驱动包 |
| `Ctrl+Shift+Alt+X` | 紧急恢复：杀 Resolve + `DisplaySwitch /extend` 恢复物理屏 + 拆 Zako + 禁 MTT |

**「退出所有串流」按钮**：停 Sunshine 会话（本机 token）+ UU/荣耀无接口仅提示手动断 + **无条件全禁四类虚拟屏** + 清本工具串流标签。

**「通用虚拟显示器串流模式」**：00:15 实测路线——禁亮机卡 → Zako 绑算卡出屏 → 不独占启动 → 项目管理器 +10s 恢复亮机卡；**会短暂中断 Sunshine 串流**（令牌停会话，启动后按原分辨率恢复，刷新率固定 60），**启动后不清屏**，虚拟屏留给串流。实验性质，会关闭物理亮机卡。

启动模式：`Normal`（全自动）、`Auto`、`AutoClean`、`Preview`（只看决策不改系统）、`Headless`（无头串流）。

---

## 6. 权限与安全

- exe 带 **requireAdministrator** manifest：双击会弹 UAC；ICD 注册表写入同样需要管理员
- 提权后当前目录可能变成 `System32`，所有相对路径均用 `AppContext.BaseDirectory` 拼绝对路径
- **只读命令**（`status` / `probe` / `display plan` / `display safety`）不改系统；**写操作**必须显式 `--apply`
- 停 Sunshine 串流用**本机令牌** `local-auth.token`，每次现读不缓存，断网可用，**不需要也不保存账户密码**
- 驱动安装调用系统 `pnputil.exe` 与自带 `nefconw.exe`；安装 Zako 时会导入证书到受信任根——请确认信任该驱动来源
- **禁用虚拟屏只禁设备实例，不动驱动包**：本机实测禁用虚拟显示驱动本身曾导致系统硬卡死
- **ICD 写入用 REG_MULTI_SZ 且写前备份**：类型写错会触发 error 126 报废整机 OpenGL，已固化进测试与回读校验
- **「虚拟机游戏物理屏救急」会 10 秒后强制重启**：会关掉所有程序（游戏/未存盘文档），点前先存盘；10 秒内 cmd 输 `shutdown /a` 可取消重启（清理已做）。无还原功能，只写审计 `%APPDATA%\wbh\logs\display-cache-audit.txt`

---

## 7. 常见问题

**Q：报 `GPU memory is full` 但显存没满？**
A：跨卡 interop 失败。用 `wbh.exe status --json` 看 `health`：它按会话切片给出**当前** GL 落点与 FULL 状态；`gl_context` 只是上次启动的历史值。

**Q：主页显示「达芬奇未运行」但它明明开着？**
A：旧版 exe/DLL 与新版 HTML 混用会导致该误显示；重启工具箱加载新 DLL。手动启动的达芬奇会标「非本工具启动（仅供观察）」。

**Q：达芬奇有些按钮不显示 / 图标跑没了？**
A：不是虚拟屏分辨率的问题，是达芬奇在**双屏模式**下 Workspace→Dual Screen 把那排按钮搬到了第二屏。正解：达芬奇里 `Workspace → 取消 Dual Screen` 或 `Reset UI Layout`；窗口没最大化也会挤掉按钮。系统 DPI 本来就是 100%，改 Windows/ Moonlight 缩放没用（Moonlight 缩放只管平板端铺画面）。

**Q：按 L/X 没反应？**
A：热键只在守卫进程注册。先点启动按钮或「开启紧急守卫」。

**Q：`display bind` 点了没反应？**
A：写操作默认 DryRun，加 `--apply` 才执行；GUI 需要二次确认。

**Q：无头串流启动报 `VDD-NOT-READY`？**
A：该分支要求已有一块启用的 Zako/MTT 虚拟屏（Sunshine 串流会建好 Zako）。UU 隐私屏不算——请先在平板端开启串流。

**Q：编译时 MSB3027 DLL 被占用？**
A：关掉正在运行的 wbh.exe 窗口再编译。

**Q：Python 还需要装吗？**
A：不需要。Zako 控制已用 C# P/Invoke 重写，Python 仅作为可选信息显示。

---

## 8. 裸机部署清单

- 系统 OS：Windows 10/11 x64
- 运行时 Runtime：WebView2 Runtime（多数系统已内置）
- 权限 Privileges：管理员（UAC 提权）
- 驱动素材 Drivers：随 zip 分发（`vdd\` 与 `vdd\zako\`），无需另装 Sunshine
- 网络 Network：更新检查需要联网；其余功能离线可用

---

## 9. 原理与视频串讲（为什么报 FULL）

### 9.1 为什么无头计算卡会出现达芬奇 full 报错

**先给结论：** 这个 FULL 不是显存真的满了（16G 显存往往只用了 3G），而是达芬奇把另一个失败**错误翻译**成了这句话。

无头计算卡（V100 / Tesla / SXM2）没有 HDMI/DVI，只能算不能画；物理屏挂在显示卡（如 RX580）上，OpenGL 工位天然长在那块卡。达芬奇播放一帧要走两条流水线——CUDA 算帧（解码/调色/降噪）+ OpenGL 画进预览窗——两者交接叫 **interop**（底层 `cuGraphicsGLRegisterImage`）。

**铁律：算和显必须是同一张卡，interop 才握手成功。** 工厂（CUDA）在 V100、画师（OpenGL）在 RX580，跨了厂商，Windows 返回 `cudaErrorOperatingSystem`，达芬奇把它误译成 "GPU memory is full"。于是你看到 FULL、黑屏、停播，显存却一点没满。

**图1 · 假 FULL 的真实原因**（CUDA 在 V100、OpenGL 在 RX580，interop 跨卡握手失败）：

![图1 · 假 FULL 的真实原因](video-handoff/diagram-1-fake-full.svg)

**破局点：GL 落点由"启动那一秒的屏 / ICD"决定。** 实验证明决定权既不在窗口位置（搬窗口已证伪），也不在 GPUDetect 的主 GPU 标记（认 V100 为主时 GL 照样落 RX580），而在 Resolve 启动瞬间 OpenGL 被解析到哪个 ICD / 哪张卡。两条路线在此分道扬镳（详见 §1）：UU 让卡消失、屏离线让系统 fallback、ICD 直接把 vendor 指向 NVIDIA。

**图2 · UU 与本方案的分叉**（启动那一刻的拓扑）：

![图2 · UU 与本方案的分叉](video-handoff/diagram-2-branch.svg)

**三方时序与四条失败路。** 我们（脚本）控制顺序：切仅屏 → 启动 → 等 GL 落 V100 → 等第 4 个 context → 恢复双屏；Windows 只管屏在不在线；达芬奇只在启动那一秒建好 context，之后不再变。四条失败路：禁用 RX580（物理屏黑）、搬窗口（运行中改不了已建 context）、重启记位置（达芬奇不记）、切回双屏太早 18:52（撞上双屏初始化中途崩溃）；19:07 等第 4 个 context 建完才切，成功。**成败分界线在"启动那一秒"，不在播放时。**

**图3 · 启动那一刻三方时序**：

![图3 · 启动那一刻三方时序](video-handoff/diagram-3-timeline.svg)

**图4 · 四条失败路与最终成功**：

![图4 · 四条失败路与最终成功](video-handoff/diagram-4-failures.svg)

> ⚠️ 上述视频/图讲的是**历史演进**（12-06 屏离线路线 A）。当前工具的**主线已是 ICD 路线 B**（§2），无需再让屏离线。看视频时请留意这个时间差。

### 9.2 文档与素材（video-handoff/）

| 文件 | 内容 |
|---|---|
| [START-HERE.md](video-handoff/START-HERE.md) | 启动卡：阅读顺序、素材路径、别重踩的坑、工具状态 |
| [HANDOFF.md](video-handoff/HANDOFF.md) | 交接状态：任务目标、完成工作、关键决策、未决问题 |
| [VIDEO-CONTENT.md](video-handoff/VIDEO-CONTENT.md) | 内容本体：逐字稿（L 节）、表达红线（M 节）、边界问答（N 节）、日志原文（I 节） |
| [SCRIPT-STORYBOARD.md](video-handoff/SCRIPT-STORYBOARD.md) | 6–8 分钟深度版逐字稿 + 分镜表 |
| [SCRIPT-FINAL-三层反转版.md](video-handoff/SCRIPT-FINAL-三层反转版.md) | 三层反转版定稿候选（注意：第三层"归错功劳"讲法存在 12-06/12-10 时序问题，见 §2.6） |
| [HANDOFF-DELTA-2026-12-13.md](video-handoff/HANDOFF-DELTA-2026-12-13.md) | 交接缺口补全：十处会踩空的地方 + 优先级 |
| [diagram-1-fake-full.svg](video-handoff/diagram-1-fake-full.svg) | 图1：假 FULL 的真实原因 |
| [diagram-2-branch.svg](video-handoff/diagram-2-branch.svg) | 图2：UU 与本方案的分叉 |
| [diagram-3-timeline.svg](video-handoff/diagram-3-timeline.svg) | 图3：启动那一刻三方时序 |
| [diagram-4-failures.svg](video-handoff/diagram-4-failures.svg) | 图4：四条失败路与最终成功 |

---

## 10. CLI

命令行只做「打印 Core 的结果」，完整命令、参数、默认值、退出码与示例见 **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)**。显示缓存清理命令见该文档 §11a。

---

## 11. 致谢

本项目站在这些开源与社区工作之上：

- **改版路线**：Zako VDD — [qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd)；Foundation Sunshine — [qiin2333/Sunshine-Foundation](https://github.com/qiin2333/Sunshine-Foundation)
- **官方路线**：MTT VDD — [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)；官方 Sunshine — [LizardByte/Sunshine](https://github.com/LizardByte/Sunshine)
- ICD 旁证：2012 rush-zone 原帖、2023 巴哈姆特帖（ICD loader 读 `OpenGLVendorName` 决定加载哪个 DLL）
- 作者与社区：水芙的达芬奇（B站）、[difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)

---

## 12. 许可证

MIT — 见 [LICENSE](LICENSE)。

---

<a id="english"></a>

## English

> 🧰 **This is the C# .NET 8 rewrite**: one main program with a WebView2 UI, Core modules sharing one decision logic — no ps1 / bat / py wrapper layer.
> **Portable, no installer**: distributed as a zip — extract and run, delete to remove. No registry writes by the app itself, no services, no setup.exe.

### 🔓 About the full feature set

**The full feature set is progressively unlocked.** The default home shows only basic capabilities; advanced tools (display-cache cleanup, VM-game physical-screen rescue, launch history) sit on a four-tier unlock ladder and appear as you climb it. **If this tool saved you time, follow the author and star the repo** — updates and new routes land here first.

## 1. Scope and what it solves

**Applies to**: dual-GPU systems with a display card (AMD/Intel) plus a headless NVIDIA compute card (Tesla/Quadro), or a single-headless compute-GPU setup.

**Symptom**: Resolve reports `Your GPU memory is full` although VRAM is not full — GL lands on the display card while CUDA runs on the compute card; cross-GPU texture registration is rejected and Resolve treats it as OOM.

**Two independent solutions** (both land GL on the compute card; different mechanisms, neither replaces the other):

| Route | Mechanism | Cost |
|---|---|---|
| **A · Screen offline** (verified 12-06) | `DisplaySwitch /external` takes the physical screen offline; with no main display GPU Resolve falls back to the compute card → `Detected 0 monitors` → GL pinned to V100 | Physical screen black ~40 s; strict startup order |
| **B · OpenGL ICD** (verified 12-10, main route) | Write `OpenGLVendorName=nvoglv64.dll` into the display card's OpenGL slot → OpenGL calls go to the NVIDIA ICD → GL lands on V100 with the screen always online | One registry write (automated, reversible); kept after first registration |

**Core criterion**: GL placement is decided by **which ICD / which card OpenGL resolves to at the moment of launch**, not by whether a compute-bound virtual display exists.

> **Timeline honesty**: the 12-06 19:07 success was Route A (log `gl=cuda=V100 / interopFails=0`, no ICD written yet) — **not** ICD. ICD was discovered on 12-10 as a **second**, cleaner route. The "wrong credit" framing in some videos does not apply to 19:07 — that was a real win, just costly.

## 2. OpenGL ICD technical disclosure (official vs ours vs legacy BAT)

> Open-source transparency: below are Microsoft's **verbatim** documentation, what this toolbox **actually writes**, and how it differs from the legacy **select-GPU BAT**, so anyone can verify and search.

### 2.1 Official path and values (Microsoft, verbatim)

- Source: Microsoft, *Loading an OpenGL Installable Client Driver* — <https://learn.microsoft.com/en-us/windows-hardware/drivers/display/loading-an-opengl-installable-client-driver> (doc `ff568203`).
- Verbatim: "To find the name of the OpenGL ICD, `D3DKMTQueryAdapterInfo` searches the registry under `HKLM\System\CurrentControlSet\Control\Class\{Adapter GUID}\0000\`."
- Official values: `OpenGLDriverName` (REG_SZ), `OpenGLVersion` (REG_DWORD), `OpenGLFlags` (REG_DWORD), plus `*_Wow` for 32-bit. Display adapter class GUID: `{4D36E968-E325-11CE-BFC1-08002BE10318}`.
- **Key fact: `OpenGLVendorName` appears 0 times in that document** (counted in both language versions). It is **undocumented** — we never claimed Microsoft wrote it.

### 2.2 What this toolbox actually writes (`src/Wbh.Core/Route/IcdApplier.cs`)

| Item | Value |
|---|---|
| Path | `HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\00N\` |
| Slot `N` | Display card (AMD RX580) slot, **dynamically resolved** from `Enum\<instance>\Driver` (not hardcoded) |
| Key written | `OpenGLVendorName` = `nvoglv64.dll` (points to NVIDIA ICD) |
| Type | **REG_MULTI_SZ** (critical, below) |
| Companion values | `OpenGLFlags=3`, `OpenGLVersion=1` |
| Safety | backup before write → read-back verification → six gates → **kept after registration** |

> ⚠️ **Type rule**: writing the REG_MULTI_SZ array with `-Type String` joins two paths with a space into a nonexistent path → `opengl32.dll` fails `LoadLibrary` with error 126, **breaking OpenGL system-wide**. A real 12-10 incident, now covered by regression tests.

### 2.3 Single-variable A/B evidence

With `OpenGLDriverName` kept at its AMD value throughout and the global `MSOGL` key absent throughout, the **only variable was `OpenGLVendorName`**:

| `OpenGLVendorName` set to | `GL_RENDERER` result |
|---|---|
| AMD original `atio6axx.dll` | `AMD Radeon RX 580 2048SP` |
| `nvoglv64.dll` | `Tesla V100-SXM2-16GB/PCIe/SSE2`; Resolve logs `Initialized OpenGL 4.5 on 'NVIDIA Tesla V100'`, no FULL |

Corroborated by a 2012 rush-zone post and a 2023 Bahamut post describing the same ICD-loader mechanism. **Falsified old claims**: "V100 has no DC so GL must land on AMD" ❌; "nvoglv64 rejects AMD's DC" ❌; "GPUDetect's primary-GPU flag decides GL" ❌.

### 2.4 vs the legacy `手动强行选择调用显卡.bat` (select-GPU BAT)

| Item | Legacy BAT (select_default_GPU) | This toolbox ICD method |
|---|---|---|
| OpenGL key | `OpenGLDriverName` + global `MSOGL\DLL` | Display-card slot `OpenGLVendorName` |
| Scope | Global (renames all cards' `OpenGLDriverName`, writes global MSOGL) | One display-card slot only; no global change, no deletions |
| Effect | Requires **reboot** on first use | No reboot; kept after registration |
| Backup / read-back | None (saves a `_OpenGLDriverName` copy) | File backup + read-back verification + six gates |
| DirectX selection | Writes `HKCU\...\DirectX\UserGpuPreferences` | Does not touch DirectX |

In one line: **the road was built by Microsoft (path matches character-for-character); the turn we made on it is ours** (value name + single slot + no reboot + backup/verify). Four similar open-source projects (select_default_GPU / gpu-selector / TeslaCMP / GLGpuSelect) use none of them `OpenGLVendorName` — "nobody uses it" ≠ "it doesn't work", just that this path is obscure.

### 2.5 The debate with another AI (recorded as-is)

Another AI argued `OpenGLVendorName` is only a historical patch for old AMD driver load failures, not a card-selection switch, and that only `OpenGLDriverName` selects the card. Verdict: **path layer — they were right, we concede** (official docs indeed describe `Class\{GUID}\0000` + `OpenGLDriverName`); **value-name layer — they eventually conceded it does not hold** (their final stance: "only claim the local A/B is valid"). Microsoft's 0 hits confirm the key is undocumented, but **silence is not denial**.

### 2.6 Timeline (to the minute; measured vs inferred)

| Time | Event | Kind |
|---|---|---|
| 12-06 19:07 | Screen-offline success `gl=cuda=V100 / interopFails=0`, **no ICD written yet** (Route A) | measured |
| 12-10 16:37 | Stock baseline `GL_RENDERER=AMD Radeon RX 580`; backup AMD slot `OpenGLVendorName=atio6axx.dll` (REG_MULTI_SZ, 2 duplicates) | measured |
| 12-10 17:00 | Set `OpenGLVendorName→nvoglv64.dll` → GL lands on V100, Resolve runs (Route B born) | measured |
| 12-10 (later) | rollback with wrong `-Type String` → error 126 incident | measured |
| 12-11 03:15 | ICD changed to "keep after registration" | design decision |
| 12-11 | Verbatim check: Microsoft doc has 0 hits for `OpenGLVendorName` | measured |
| 12-12 14:55–14:58 | Six-source cross-check of path layer; we concede path matches official | measured |
| 12-14 14:1x | Timeline verification: 19:07 success unrelated to ICD; two independent mechanisms confirmed | measured |

Full evidence archive (including falsified conclusions and who falsified them): `辨析-OpenGLVendorName是不是选卡开关-证据链-2026-12-11.md`.

## 3. Architecture

Core + CLI + WebView2 GUI; GUI and CLI **share one set of criteria**.

| Layer | Directory | Responsibility |
|---|---|---|
| DetectCore | `src/Wbh.Core/Detect/` | Read-only hardware/card/virtual-display/license/streaming detection |
| ResolveHealthCore | `src/Wbh.Core/Detect/` | Live session GL/FULL criteria (session slicing, `use_vdd`, launch ownership) |
| DisplayCore | `src/Wbh.Core/Detect/` | Virtual display planning |
| DisplaySafety | `src/Wbh.Core/Detect/` | Streaming safety gate |
| LaunchCore | `src/Wbh.Core/Launch/` | Launch, context settling, GL verdict, token-based stream stop |
| GuardCore | `src/Wbh.Core/Guard/` | Hotkey guard, watchdog, exit-all-streaming |
| CleanCore | `src/Wbh.Core/Clean/` | Virtual display cleanup/restore/smart disable-all |
| DisplayCacheCore | `src/Wbh.Core/Clean/` | Display cache cleanup (EDID / CRU / topology), physical-screen rescue |
| SunshineApi | `src/Wbh.Core/Sunshine/` | Local-token Sunshine session query/stop |
| CLI / GUI | `src/Wbh.App/` | CLI prints Core results only; GUI hosts WebView2 |

## 4. Install and build

> **Portable, no installer**: zip only — extract and run, delete to remove.

1. Download the latest `wbh-v100.0-win-x64.zip` from [Releases](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases)
2. Extract anywhere (**avoid `C:\Program Files`**)
3. Run `wbh.exe`; UAC appears — admin rights are required
4. Prerequisite: **WebView2 Runtime**

Build from source: `dotnet build wbh.sln -c Release` with .NET 8 SDK. **Missing MD files will not break the build** — all `None Include` entries have `Exists()` conditions (verified in an isolated tree).

## 5. GUI usage

- **Home**: environment status, GL placement (last launch + live session), one-click launch, live log
- **Detect center**: status, diagnostics, update check, history
- **More tools**: grouped actions; **advanced items on the four-tier unlock ladder**
- **Smart launch** (new home, zero virtual display): Route A when a physical screen is online with no streaming; collects manager-ready + GL-on-compute evidence into the launch detail page
- **UI-scale hint**: every confirmed launch writes a clipboard hint "set display scale to 100% for correct Resolve UI" — Resolve's "Auto" UI scale follows **screen resolution**, so dual virtual displays move buttons to the second screen; visible via `Ctrl+V` on the host
- **VM-game physical-screen rescue** (More Tools, tier-4 unlock, no second confirm): clears all EDIDs (**including the physical screen**), CRU overrides and three topology caches → audit → auto-reboot in 10 s (`shutdown /a` cancels). CLI: `wbh.exe displaycache rescue --apply`, see CLI guide §11a.

Global hotkeys (`Ctrl+Shift+Alt+L` toggle disable-all/restore; `Ctrl+Shift+Alt+X` emergency recovery) are registered by the guard process only.

## 6. Permissions and security

- exe carries **requireAdministrator** manifest; ICD registry write also needs admin
- Read-only commands don't change the system; write actions require explicit `--apply`
- Sunshine stream stop uses the **local token**, read fresh, offline-capable, **no account password stored**
- **ICD writes use REG_MULTI_SZ with backup**: wrong type triggers error 126, covered by regression tests
- **VM-game physical-screen rescue force-reboots in 10 s** — save your work first; `shutdown /a` cancels

## 7. FAQ / deployment / behind the scenes

See the Chinese section §7–§9 for FAQ, clean-machine checklist, and the video walkthrough with diagrams. Key point: the video describes the **historical** 12-06 screen-offline route; the current tool's main line is the **ICD route** (§2).

## 8. CLI

The CLI only prints Core results. Full commands in **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)** (display-cache commands in §11a).

## 9. Credits

- **Fork track**: Zako VDD — [qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd); Foundation Sunshine — [qiin2333/Sunshine-Foundation](https://github.com/qiin2333/Sunshine-Foundation)
- **Official track**: MTT VDD — [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver); upstream Sunshine — [LizardByte/Sunshine](https://github.com/LizardByte/Sunshine)
- ICD corroboration: 2012 rush-zone post, 2023 Bahamut post
- Author and community: 水芙的达芬奇 (Bilibili), [difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)

## 10. License

MIT — see [LICENSE](LICENSE).
