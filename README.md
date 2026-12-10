> ⚠️ **重大 Bug 警告**：因 AI 上下文丢失后改了一些东西，当前版本存在重大问题——**首页的 4 个启动方式已完全不够用 / 不可靠**，直接启动可能导致**电脑黑屏、红字或大字错误警告**。修复前请勿直接点击启动，建议退回旧版脚本版或等待修复版本。
>
> ⚠️ **CRITICAL BUG WARNING**: Due to changes made after AI context loss, this version has a major problem — **the 4 launch options on the home page are no longer sufficient / reliable**. Launching directly may cause **a black screen and red or large-font error warnings**. Do not click launch until this is fixed; use the legacy script edition or wait for a patched release.

> [!IMPORTANT]
> 💡 **优先推荐：先用 `select_default_GPU` 把你的计算卡注册为 OpenGL / LCD 卡**：在按本工具箱启动前，强烈建议先借助开源项目 [select_default_GPU](https://github.com/nethe-GitHub/select_default_GPU) 把计算卡设为默认 OpenGL 渲染卡与显示（LCD）卡。做法：下载仓库里的 `select_default_GPU.bat`，**右键以管理员身份运行**，按提示选择你的计算卡，工具会生成对应的批处理文件（文件名以显卡描述首字母结尾，如 `select_GL_*.bat` / `select_DX_*.bat`），直接运行即可把 OpenGL / DirectX 默认卡指向该卡。
> - OpenGL 脚本会改注册表，需管理员权限，且**首次修改后要重启**才生效；
> - 若装了 OpenCL™/OpenGL® 兼容包（GLOn12），它优先级更高、需先卸载，否则此法的 ICD 备选不生效；
> - 该方法无法加载 Intel 核显的 OpenGL ICD（对 Tesla / CMP 计算卡不受影响）。
>
> 💡 **Highly recommended first step — register your compute card as the OpenGL / LCD GPU with `select_default_GPU`**: Before launching this toolbox, first use the open-source [select_default_GPU](https://github.com/nethe-GitHub/select_default_GPU) to set your compute card as the default OpenGL renderer and display (LCD) GPU. Download `select_default_GPU.bat`, **run it as Administrator**, pick your compute card, and it generates matching batch files (named after the first letter of the GPU description, e.g. `select_GL_*.bat` / `select_DX_*.bat`); run them to point OpenGL / DirectX at that card.
> - The OpenGL batch edits the registry (admin required) and needs a **reboot on first use**;
> - Uninstall the OpenCL™/OpenGL® Compatibility Pack (GLOn12) first, or the ICD fallback won't work;
> - It cannot load Intel iGPU OpenGL ICD this way (no impact on Tesla / CMP compute cards).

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

一句话：在「亮机卡 + NVIDIA 计算卡」（典型如 RX580 + Tesla V100）的双显卡机器上，把 **DaVinci Resolve 的 OpenGL/CUDA 上下文钉在计算卡上**，绕开跨卡 interop 失败导致的假 `GPU memory is full`，并管理虚拟显示器与串流场景。

> 本仓库是 C# .NET 8 + WPF + WebView2 重写版。旧版 PowerShell / Rust 实现只作为逻辑参考，不随本仓库分发。
> **绿色免安装**：只发 zip，解压即用、删除即走，没有安装程序。

---

## 1. 适用范围与它解决什么

**适用**：双显卡机器——一块带物理屏的亮机卡（AMD / Intel），一块无显示输出的 NVIDIA 计算卡（Tesla / Quadro 等）；或单卡无头（只有计算卡、无物理屏）场景。

**症状**：DaVinci Resolve 时间线报 `Your GPU memory is full`，但显存没满、音频波形和时间码照走——根因是 GL context 落在亮机卡、CUDA 落在计算卡，跨卡 interop 注册纹理被拒，达芬奇内部按 OOM 处理。

**做法**：装一块绑定计算卡的虚拟显示器，让 Resolve **启动那一刻**的 GL context 固化在计算卡上；进项目管理器、context 建完后即可把窗口搬回物理屏、关闭虚拟屏。

**核心判据（一句话）**：决定 GL 落点的是「启动那一秒在线的屏挂在哪块卡上」，而不是「有没有一块绑了算卡的虚拟屏」。绑卡 ≠ 只剩算卡屏——亮机卡没禁照样双屏、照样假 FULL。

---

## 2. 架构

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
| SunshineApi | `src/Wbh.Core/Sunshine/` | 本机令牌查/停 Sunshine 会话（现读不缓存、断网可用、无需账户密码） |
| CLI | `src/Wbh.App/Cli.cs` | 只打印 Core 结果，**不含任何判据** |
| GUI | `toolbox/index.html` + `src/Wbh.App/MainWindow.xaml.cs` | WebView2 承载，`toolbox.local` 虚拟目录映射 |

驱动素材随程序分发在 `toolbox/vdd/`（MTT）与 `toolbox/vdd/zako/`（Zako），编译时由 `Wbh.App.csproj` 自动复制到 exe 同目录的 `vdd\`。

---

## 3. 安装与编译

### 3.1 直接用（推荐普通用户）

> **绿色免安装，不提供安装程序**：只发 zip，解压即用、删除即走，不写注册表、不装服务、没有 setup.exe。驱动/显示拓扑类工具最怕改坏系统，整目录可删可回滚；更新时覆盖解压即可。

1. 到 [Releases](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases) 下载最新 `wbh-v2.0-win-x64.zip`
2. 解压到任意目录（**建议不要放在 `C:\Program Files`**，驱动安装和日志写入可能需要目录权限）
3. 双击 `wbh.exe`，首次会弹 UAC——本工具需要管理员权限（装驱动 / 改显示拓扑）
4. 前提：系统需有 **WebView2 运行时**（Windows 11 与较新 Win10 已内置；没有则装一次 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)）

### 3.2 从源码编译（开发者）

环境：Windows + .NET SDK 8.0（版本见 `global.json`）。

```bash
git clone https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox.git
cd new-net8-davinci-nvidia-compute-toolbox
dotnet build wbh.sln -c Release
```

产物在 `src/Wbh.App/bin/Release/net8.0-windows/`：exe + dll + `toolbox\` + `vdd\`。NuGet 源配置见 `NuGet.config`。

> 若 `wbh.exe` 正开着，编译时可能锁住 DLL（MSB3027）——请先关掉工具窗口再编译。

> MD 文档缺失不会导致编译失败：`Wbh.App.csproj` 里所有 `None Include` 都带 `Exists()` 条件，缺文件只跳过复制。

---

## 4. GUI 使用

- **主页**：环境状态（硬件 / 算卡 / 驱动模式 / 虚拟屏 / 授权）、「OpenGL 落点 · 上次启动记录」+「当前会话实时状态」、一键启动、启动进度与实时日志
- **检测中心**：状态、诊断、绑卡提示、更新检查、历史；GL 行明确区分"上次启动"与"当前会话"
- **更多工具**：分组动作清单——配屏、无头串流、虚拟屏精细控制、守卫与清理；二级页返回统一回到「更多工具」
- 所有写操作（绑卡 / 解绑 / 设分辨率 / 清理）默认 **DryRun**，需显式确认才执行

### 4.1 全局热键

> 热键由**守卫进程**注册（`wbh.exe guard watch`）。主 GUI 不注册热键——必须先点启动按钮或「开启紧急守卫」，热键才有效。

| 热键 | 行为 |
|---|---|
| `Ctrl+Shift+Alt+L` | 全禁/恢复虚拟屏切换：Zako 正被 Sunshine 虚拟屏串流使用（`use_vdd=true`）时**保留 Zako**，禁其余（MTT/UU/Honor）；读不到会话时保守保留 Zako。不杀达芬奇、不动驱动包 |
| `Ctrl+Shift+Alt+X` | 紧急恢复：杀 Resolve + `DisplaySwitch /extend` 恢复物理屏 + 拆 Zako + 禁 MTT |

**「退出所有串流」按钮**：停 Sunshine 会话（本机 token）+ UU/荣耀无接口仅提示手动断 + **无条件全禁四类虚拟屏** + 清本工具串流标签。

**「通用虚拟显示器串流模式」**：00:15 实测路线——禁亮机卡 → Zako 绑算卡出屏 → 不独占启动 → 项目管理器 +10s 恢复亮机卡；**会短暂中断 Sunshine 串流**（令牌停会话，启动后按原分辨率恢复，刷新率固定 60），**启动后不清屏**，虚拟屏留给串流。实验性质，会关闭物理亮机卡。

启动模式：`Normal`（全自动）、`Auto`、`AutoClean`、`Preview`（只看决策不改系统）、`Headless`（无头串流）。

---

## 5. 权限与安全

- exe 带 **requireAdministrator** manifest：双击会弹 UAC / 普通权限下命令行调用会报「请求的操作需要提升」
- 提权后当前目录可能变成 `System32`，所有相对路径均用 `AppContext.BaseDirectory` 拼绝对路径
- **只读命令**（`status` / `probe` / `display plan` / `display safety`）不改系统；**写操作**必须显式 `--apply`
- 停 Sunshine 串流用**本机令牌** `local-auth.token`，每次现读不缓存，断网可用，**不需要也不保存账户密码**
- 驱动安装调用系统 `pnputil.exe` 与自带 `nefconw.exe`；安装 Zako 时会导入证书到受信任根——请确认信任该驱动来源
- **禁用虚拟屏只禁设备实例，不动驱动包**：本机实测禁用虚拟显示驱动本身曾导致系统硬卡死

---

## 6. 常见问题

**Q：报 `GPU memory is full` 但显存没满？**
A：跨卡 interop 失败。用 `wbh.exe status --json` 看 `health`：它按会话切片给出**当前** GL 落点与 FULL 状态；`gl_context` 只是上次启动的历史值。

**Q：主页显示「达芬奇未运行」但它明明开着？**
A：旧版 exe/DLL 与新版 HTML 混用会导致该误显示；重启工具箱加载新 DLL。手动启动的达芬奇会标「非本工具启动（仅供观察）」。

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

## 7. 裸机部署清单

- 系统 OS：Windows 10/11 x64
- 运行时 Runtime：WebView2 Runtime（多数系统已内置 / built into most systems）
- 权限 Privileges：管理员（UAC 提权 / admin via UAC）
- 驱动素材 Drivers：随 zip 分发（`vdd\` 与 `vdd\zako\`），无需另装 Sunshine / bundled in the zip
- 网络 Network：更新检查需要联网；其余功能离线可用 / only the update check needs internet

---

## 8. 原理与视频串讲（为什么报 FULL）

### 8.1 为什么无头计算卡会出现达芬奇 full 报错

**先给结论：** 这个 FULL 不是显存真的满了（16G 显存往往只用了 3G），而是达芬奇把另一个失败**错误翻译**成了这句话。

无头计算卡（V100 / Tesla / SXM2）没有 HDMI/DVI，只能算不能画；物理屏挂在显示卡（如 RX580）上，OpenGL 工位天然长在那块卡。达芬奇播放一帧要走两条流水线——CUDA 算帧（解码/调色/降噪）+ OpenGL 画进预览窗——两者交接叫 **interop**（底层 `cuGraphicsGLRegisterImage`）。

**铁律：算和显必须是同一张卡，interop 才握手成功。** 工厂（CUDA）在 V100、画师（OpenGL）在 RX580，跨了厂商，Windows 返回 `cudaErrorOperatingSystem`，达芬奇把它误译成 "GPU memory is full"。于是你看到 FULL、黑屏、停播，显存却一点没满。

**图1 · 假 FULL 的真实原因**（CUDA 在 V100、OpenGL 在 RX580，interop 跨卡握手失败）：

![图1 · 假 FULL 的真实原因](video-handoff/diagram-1-fake-full.svg)

**破局点：GL 落点由"启动那一秒的屏"决定。** 实验证明决定权既不在窗口位置（搬窗口已证伪），也不在 GPUDetect 的主 GPU 标记（认 V100 为主时 GL 照样落 RX580），而在 Resolve 启动瞬间在线的显示器挂在哪块卡上。两套方案在此分道扬镳：

| 方案 | 做法 | 代价 |
|---|---|---|
| **UU 虚拟显示器** | 禁用 RX580 驱动，让整块卡退出系统，画面靠远程合成 | 屏幕模式一抖（防窥切换/主屏切换），context 与窗口失配 → 黑屏 |
| **本仓库方案** | RX580 驱动一直启用，只用 `DisplaySwitch /external` 让物理屏暂时离线；`Detected 0 monitors` → GL 钉在 V100 → 等第 4 个 context → `/extend` 恢复 | 须严格按顺序，且别禁用虚拟显示驱动本身 |

一句话：**UU 让卡消失，我们让屏离线。** context 在启动那一秒一次性固化，之后切屏不改它。

**图2 · UU 与本方案的分叉**（启动那一刻的拓扑）：

![图2 · UU 与本方案的分叉](video-handoff/diagram-2-branch.svg)

**三方时序与四条失败路。** 我们（脚本）控制顺序：切仅屏 → 启动 → 等 GL 落 V100 → 等第 4 个 context → 恢复双屏；Windows 只管屏在不在线；达芬奇只在启动那一秒建好 context，之后不再变。四条失败路：禁用 RX580（物理屏黑）、搬窗口（运行中改不了已建 context）、重启记位置（达芬奇不记）、切回双屏太早 18:52（撞上双屏初始化中途崩溃）；19:07 等第 4 个 context 建完才切，成功。**成败分界线在"启动那一秒"，不在播放时。**

**图3 · 启动那一刻三方时序**：

![图3 · 启动那一刻三方时序](video-handoff/diagram-3-timeline.svg)

**图4 · 四条失败路与最终成功**：

![图4 · 四条失败路与最终成功](video-handoff/diagram-4-failures.svg)

**适用四前提：** ① 一块无显示接口的算卡跑 CUDA + 一块有接口的卡管显示；② 虚拟显示驱动伪装成算卡型号（`vdd_settings.xml` 的 `friendlyname`）；③ 绝不禁用虚拟显示驱动本身（会拖死系统）；④ 顺序不可颠倒，全程不重启达芬奇。**边界：** 适用条件不是"算卡有没有 HDMI"，而是"启动那一刻在线屏是否挂在跑 CUDA 的那块卡上"——算卡自带 HDMI 且屏幕就接在它上面时，本来就不会报 FULL。

### 8.2 文档与素材（video-handoff/）

| 文件 | 内容 |
|---|---|
| [START-HERE.md](video-handoff/START-HERE.md) | 启动卡：阅读顺序、素材路径、别重踩的坑、工具状态 |
| [HANDOFF.md](video-handoff/HANDOFF.md) | 交接状态：任务目标、完成工作、关键决策、未决问题 |
| [VIDEO-CONTENT.md](video-handoff/VIDEO-CONTENT.md) | 内容本体：逐字稿（L 节）、表达红线（M 节）、边界问答（N 节）、日志原文（I 节） |
| [SCRIPT-STORYBOARD.md](video-handoff/SCRIPT-STORYBOARD.md) | 6–8 分钟深度版逐字稿 + 分镜表（已定稿） |
| [diagram-1-fake-full.svg](video-handoff/diagram-1-fake-full.svg) | 图1：假 FULL 的真实原因 |
| [diagram-2-branch.svg](video-handoff/diagram-2-branch.svg) | 图2：UU 与本方案的分叉 |
| [diagram-3-timeline.svg](video-handoff/diagram-3-timeline.svg) | 图3：启动那一刻三方时序 |
| [diagram-4-failures.svg](video-handoff/diagram-4-failures.svg) | 图4：四条失败路与最终成功 |

---

## 9. CLI

命令行只做「打印 Core 的结果」，完整命令、参数、默认值、退出码与示例见 **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)**。

---

## 10. 致谢

本项目站在这些开源与社区工作之上：

- **改版路线**：Zako VDD — [qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd)；Foundation Sunshine — [qiin2333/Sunshine-Foundation](https://github.com/qiin2333/Sunshine-Foundation)
- **官方路线**：MTT VDD — [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)；官方 Sunshine — [LizardByte/Sunshine](https://github.com/LizardByte/Sunshine)
- 作者与社区：水芙的达芬奇（B站）、[difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)

---

## 11. 许可证

MIT — 见 [LICENSE](LICENSE)。

---

<a id="english"></a>

## English

> 🧰 **This is the C# .NET 8 rewrite**: one main program with a WebView2 UI, Core modules sharing one decision logic — no ps1 / bat / py wrapper layer.
> **Portable, no installer**: distributed as a zip — extract and run, delete to remove. No registry writes, no services, no setup.exe.
> For dual-GPU machines (display card + headless NVIDIA compute card): one-click fix for fake FULL — auto virtual display → launch Resolve → restore physical screen when ready.
> Previous script edition (archived): [davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/davinci-nvidia-compute-toolbox) — same principles and assets; this repo only rewrites the implementation, not the method.

A hands-on collection about **running DaVinci Resolve on headless compute cards** (GPUs with no video output). One V100 does the computing, a display card does the drawing — when they are mismatched, Resolve pops up a fake "GPU memory is full".

> In one line: **FULL is not the disease, it's a symptom — "compute" and "display" failed to shake hands.**
> 📌 **Source**: builds on [v100-resolve-blackscreen](https://github.com/difaandailisi/v100-resolve-blackscreen). Condensed from three videos by Bilibili creator 水芙的达芬奇; this repo invents no method, it only structures and frame-checks the original material.

## 1. Scope and what it solves

**Applies to**: dual-GPU systems with a display card (AMD/Intel) plus a headless NVIDIA compute card (Tesla/Quadro), or a single-headless compute-GPU setup.

**Symptom**: Resolve reports `Your GPU memory is full` although VRAM is not full — the GL context lands on the display card while CUDA runs on the compute card; cross-GPU texture registration is rejected and Resolve treats it as OOM.

**Approach**: create a virtual display bound to the compute card so the GL context is fixed on it **at startup**; once the project manager is ready, restore the physical screen.

**Core criterion**: GL placement is decided by which card owns the online display **at the moment of launch**, not by whether a compute-bound virtual display exists. Binding a card does not mean only that card's screen is online — if the display card is still enabled you still get a fake FULL.

---

## 2. Architecture

Core + CLI + WebView2 GUI; GUI and CLI **share one set of criteria** (each criterion is implemented once in Core only).

| Layer | Directory | Responsibility |
|---|---|---|
| DetectCore | `src/Wbh.Core/Detect/` | Read-only detection of hardware / compute card / virtual display / license / streaming, single `Status()` pipeline |
| ResolveHealthCore | `src/Wbh.Core/Detect/` | Live session GL/FULL criteria: session slicing by `BMD_BUILD_UUID`, Zako by `use_vdd`, launch ownership |
| DisplayCore | `src/Wbh.Core/Detect/` | Virtual display planning: veto gates → real signals → scenario weights → scoring |
| DisplaySafety | `src/Wbh.Core/Detect/` | Streaming safety gate: `CanTouchZako`, `StreamModeLocked`, `AnyStreamActive` |
| LaunchCore | `src/Wbh.Core/Launch/` | Launch Resolve, wait for context settlement, GL verdict, black-screen notice, token-based stream stop |
| GuardCore | `src/Wbh.Core/Guard/` | Global hotkey guard, watchdog, exit-all-streaming |
| CleanCore | `src/Wbh.Core/Clean/` | Virtual display cleanup, restore, smart disable-all (keeps Zako while streaming) |
| SunshineApi | `src/Wbh.Core/Sunshine/` | Local-token Sunshine session query/stop (fresh read, offline-capable, no account password) |
| CLI | `src/Wbh.App/Cli.cs` | Prints Core results only, no criteria |
| GUI | `toolbox/index.html` + `src/Wbh.App/MainWindow.xaml.cs` | WebView2 host, `toolbox.local` virtual mapping |

Driver assets ship in `toolbox/vdd/` (MTT) and `toolbox/vdd/zako/` (Zako); the build copies them to `vdd\` next to the exe.

---

## 3. Install and build

### 3.1 Just run it (recommended for users)

> **Portable, no installer**: distributed as a zip — extract and run, delete to remove. No registry writes, no services, **no setup.exe**. A driver/display-topology tool benefits from a fully deletable directory; updates are an overwrite-extract.

1. Download the latest `wbh-v2.0-win-x64.zip` from [Releases](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases)
2. Extract anywhere (**avoid `C:\Program Files`** — driver install and log writing may need directory permissions)
3. Double-click `wbh.exe`; UAC appears on first run — admin rights are required (driver install / display topology changes)
4. Prerequisite: **WebView2 Runtime** (built into Windows 11 and newer Win10; otherwise install [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) once)

### 3.2 Build from source (developers)

Environment: Windows + .NET SDK 8.0 (version in `global.json`).

```bash
git clone https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox.git
cd new-net8-davinci-nvidia-compute-toolbox
dotnet build wbh.sln -c Release
```

Output: `src/Wbh.App/bin/Release/net8.0-windows/` — exe + dll + `toolbox\` + `vdd\`. NuGet sources are in `NuGet.config`.

> If `wbh.exe` is running, the build may lock a DLL (MSB3027) — close the toolbox window first.

> Missing MD files will not break the build: every `None Include` in `Wbh.App.csproj` has an `Exists()` condition, so missing files are simply skipped.

---

## 4. GUI usage

- **Home**: environment status, "GL placement · last launch" + "live session status", one-click launch, progress and live log
- **Detect center**: status, diagnostics, binding hints, update check, history; GL rows distinguish last-launch from live session
- **More tools**: grouped action list — display setup, headless streaming, fine-grained virtual display control, guard and cleanup; sub-page back always returns to More Tools
- All write operations default to **DryRun** and require explicit confirmation

### 4.1 Global hotkeys

> Hotkeys are registered by the **guard process** (`wbh.exe guard watch`), not by the main GUI. Launch Resolve from the toolbox or enable the guard first; otherwise the hotkeys are inactive.

| Hotkey | Behavior |
|---|---|
| `Ctrl+Shift+Alt+L` | Toggle disable-all/restore virtual displays: keeps Zako if used by a `use_vdd=true` Sunshine session, disables the rest (MTT/UU/Honor); conservative keep on read failure. Does not kill Resolve or touch driver packages |
| `Ctrl+Shift+Alt+X` | Emergency recovery: kill Resolve, `DisplaySwitch /extend` restore physical screen, destroy Zako monitor, disable MTT |

**"Exit all streaming" action**: stops the Sunshine session via local token, prompts manual disconnection for UU/Honor (no API), **unconditionally disables all four virtual display types**, and clears the toolbox stream-mode flag.

**"Generic virtual-display streaming"**: the 00:15 verified route — disable display GPU → bind Zako to compute GPU → launch without exclusive mode → restore display GPU 10s after project manager. **Briefly interrupts Sunshine streaming** (token stop, resolution restored afterwards at fixed 60 Hz), **does not clear the screen** after launch. Experimental; disables the physical display GPU.

Launch modes: `Normal`, `Auto`, `AutoClean`, `Preview` (decision only), `Headless` (streaming).

---

## 5. Permissions and security

- The exe carries a **requireAdministrator** manifest; UAC will prompt
- After elevation the current directory may become `System32`; all paths are resolved via `AppContext.BaseDirectory`
- **Read-only commands** (`status` / `probe` / `display plan` / `display safety`) do not change the system; write actions require explicit `--apply`
- Stopping Sunshine streaming uses the **local token** `local-auth.token`, read fresh on every call — offline-capable, **no account password required or stored**
- Driver installation invokes `pnputil.exe` and bundled `nefconw.exe`; installing Zako imports a cert into Trusted Root — make sure you trust the driver source
- **Disable-all only disables device instances, never driver packages** — disabling the virtual display driver itself has caused hard system freezes on this machine

---

## 6. FAQ

**Q: `GPU memory is full` but memory isn't full?**
A: Cross-card interop failure. Use `wbh.exe status --json` and inspect `health`: it slices the live session for the **current** GL/FULL status; `gl_context` is only the last-launch historical value.

**Q: Home says "Resolve not running" while it is?**
A: Mixing an old exe/DLL with new HTML causes this; restart the toolbox. A manually launched Resolve is marked "not launched by this toolbox (observation only)".

**Q: Hotkeys do nothing?**
A: Hotkeys live only in the guard process. Use a launch button or enable the guard first.

**Q: `display bind` does nothing when clicked?**
A: Write operations default to DryRun; add `--apply` or confirm twice in the GUI.

**Q: Headless streaming reports `VDD-NOT-READY`?**
A: Requires an already-enabled Zako/MTT virtual display (Sunshine creates Zako). A UU privacy screen doesn't count — start streaming from the client first.

**Q: MSB3027 DLL locked at build time?**
A: Close the running wbh.exe window before building.

**Q: Is Python still needed?**
A: No. Zako control is C# P/Invoke; Python is only an optional informational field.

---

## 7. Bare-machine deployment checklist

- OS: Windows 10/11 x64
- Runtime: WebView2 Runtime (built into most systems)
- Privileges: administrator (UAC elevation)
- Driver assets: shipped in the zip (`vdd\` and `vdd\zako\`), no separate Sunshine install needed
- Network: only the update check needs internet; everything else works offline

---

## 8. Behind the scenes: the video walkthrough (why FULL happens)

### 8.1 Why headless compute cards trigger the fake "GPU memory is full" error

**Bottom line:** the FULL is not real memory exhaustion (a 16 GB card is often using only 3 GB). It is DaVinci **mistranslating** a different failure into that message.

A headless card (V100 / Tesla / SXM2) has no HDMI/DVI — it can compute but cannot draw. The physical monitor hangs off a display card (e.g. RX580). Playing one frame takes two pipelines — CUDA computes it and OpenGL draws it into the preview window — and their handoff is called **interop** (`cuGraphicsGLRegisterImage`).

**Iron rule: compute and display must be the same card for interop to succeed.** The factory (CUDA) is on the V100, the painter (OpenGL) on the RX580 — Windows returns `cudaErrorOperatingSystem`, and DaVinci misreports it as "GPU memory is full".

**Diagram 1 · The real cause of fake FULL**:

![Diagram 1 · The real cause of fake FULL](video-handoff/diagram-1-fake-full.svg)

**The breakthrough: the GL landing spot is decided by "which screens are online at the moment of startup".** Experiments ruled out window position and the GPUDetect primary-GPU flag. The two approaches diverge here:

| Approach | Method | Cost |
|---|---|---|
| **UU virtual display** | Disables the RX580 driver so the whole card leaves the system | Any display-mode jitter desyncs context and window → black screen |
| **This repo's approach** | Keeps the RX580 driver enabled; uses `DisplaySwitch /external` to take the physical screen offline → GL pinned to V100 → wait for the 4th context → `/extend` restores | Order is strict; never disable the virtual display driver itself |

In one line: **UU makes the card disappear; we make the screen go offline.** The context is fixed once at startup.

**Diagram 2 · Where UU and our approach diverge**:

![Diagram 2 · Where UU and our approach diverge](video-handoff/diagram-2-branch.svg)

**Three-party timeline and four failure paths.** We control the order: single-screen → launch → wait for GL on V100 → wait for the 4th context → restore dual screens. Four failed paths: disabling RX580, moving the window, rebooting to remember position, restoring dual screens too early; waiting for the 4th context succeeded. **The line between success and failure is "that one second at startup".**

**Diagram 3 · Three-party timeline at startup**:

![Diagram 3 · Three-party timeline at startup](video-handoff/diagram-3-timeline.svg)

**Diagram 4 · Four failure paths and the eventual success**:

![Diagram 4 · Four failure paths and the eventual success](video-handoff/diagram-4-failures.svg)

**Four prerequisites:** ① one headless card for CUDA + one card with an output for display; ② the virtual display driver impersonates the compute card model (`friendlyname` in `vdd_settings.xml`); ③ never disable the virtual display driver itself; ④ the order is fixed and Resolve must not be restarted. **Boundary:** what matters is not "whether the compute card has HDMI", but "whether the online screen at startup is attached to the card running CUDA".

### 8.2 Documents and assets (video-handoff/)

| File | Contents |
|---|---|
| [START-HERE.md](video-handoff/START-HERE.md) | Start card: reading order, asset paths, pitfalls, tool status |
| [HANDOFF.md](video-handoff/HANDOFF.md) | Handoff status: goal, completed work, key decisions, open questions |
| [VIDEO-CONTENT.md](video-handoff/VIDEO-CONTENT.md) | Content pack: transcript (L), expression red lines (M), boundary Q&A (N), raw logs (I) |
| [SCRIPT-STORYBOARD.md](video-handoff/SCRIPT-STORYBOARD.md) | 6–8 min deep-dive script + storyboard (final) |
| [diagram-1-fake-full.svg](video-handoff/diagram-1-fake-full.svg) | Diagram 1: real cause of fake FULL |
| [diagram-2-branch.svg](video-handoff/diagram-2-branch.svg) | Diagram 2: UU vs our approach |
| [diagram-3-timeline.svg](video-handoff/diagram-3-timeline.svg) | Diagram 3: three-party timeline at startup |
| [diagram-4-failures.svg](video-handoff/diagram-4-failures.svg) | Diagram 4: four failure paths and success |

---

## 9. CLI

The CLI only prints Core results. Full commands, options, defaults, exit codes and examples are in **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)**.

---

## 10. Credits

This project stands on these open-source and community works:

- **Fork track**: Zako VDD — [qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd); Foundation Sunshine — [qiin2333/Sunshine-Foundation](https://github.com/qiin2333/Sunshine-Foundation)
- **Official track**: MTT VDD — [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver); upstream Sunshine — [LizardByte/Sunshine](https://github.com/LizardByte/Sunshine)
- Author and community: 水芙的达芬奇 (Bilibili), [difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)

---

## 11. License

MIT — see [LICENSE](LICENSE).
