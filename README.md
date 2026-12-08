<div align="center">

# 达芬奇 NVIDIA 计算卡工具箱（C# .NET 8 新版）
**DaVinci NVIDIA Compute Card Toolbox (C# .NET 8 Edition)**

**Tesla V100 等无头计算卡跑 DaVinci Resolve 的重写版**
**A rewrite for running DaVinci Resolve on headless compute cards such as the Tesla V100**

<a href="#chinese">🇨🇳 中文</a> · <a href="#english">🇬🇧 English</a>

</div>

---

<a id="chinese"></a>

## 中文

一句话：在「亮机卡 + NVIDIA 计算卡」（典型如 RX580 + Tesla V100）的双显卡机器上，把 **DaVinci Resolve 的 OpenGL/CUDA 上下文钉在计算卡上**，绕开跨卡 interop 失败导致的假 `GPU memory is full`，并管理虚拟显示器与串流场景。

> 本仓库是 C# .NET 8 + WPF + WebView2 重写版。旧版 PowerShell / Rust 实现只作为逻辑参考，不随本仓库分发。

---

## 1. 适用范围与它解决什么

**适用**：双显卡机器——一块带物理屏的亮机卡（AMD / Intel），一块无显示输出的 NVIDIA 计算卡（Tesla / Quadro 等）；或单卡无头（只有计算卡、无物理屏）场景。

**症状**：DaVinci Resolve 时间线报 `Your GPU memory is full`，但显存没满、音频波形和时间码照走——根因是 GL context 落在亮机卡、CUDA 落在计算卡，跨卡 interop 注册纹理被拒，达芬奇内部按 OOM 处理。

**做法**：装一块绑定计算卡的虚拟显示器，让 Resolve **启动那一刻**的 GL context 固化在计算卡上；进项目管理器、context 建完后即可把窗口搬回物理屏、关闭虚拟屏。

**核心判据（一句话）**：决定 GL 落点的是「启动那一秒在线的屏挂在哪块卡上」，而不是「有没有一块绑了算卡的虚拟屏」。绑卡 ≠ 只剩算卡屏——亮机卡没禁照样双屏、照样假 FULL。

---

## 2. 架构

五个 Core + 一个 CLI + 一个 WebView2 GUI，GUI 与 CLI **共用同一套判据**（判据只在 Core 里实现一次）：

| 层 | 目录 | 职责 |
|---|---|---|
| DetectCore | `src/Wbh.Core/Detect/` | 硬件/算卡/虚拟屏/授权/串流状态的只读检测，`Status()` 一次性流水线 |
| DisplayCore | `src/Wbh.Core/Detect/` | 虚拟屏配屏决策：门槛一票否决 → 真信号 → 场景权重 → 健康候选间打分 |
| LaunchCore | `src/Wbh.Core/Launch/` | 启动达芬奇、等 context 固化、GL 落点判定、黑屏提示、绑卡状态 |
| GuardCore | `src/Wbh.Core/Guard/` | 看门狗：串流/独占场景的恢复与宿主跟随 |
| CleanCore | `src/Wbh.Core/Clean/` | 虚拟屏清理、卡死恢复、历史记录 |
| CLI | `src/Wbh.App/Cli.cs` | 把 Core 结果打印出来，**不含任何判据** |
| GUI | `toolbox/GUI原型.html` + `src/Wbh.App/MainWindow.xaml.cs` | WebView2 承载，`toolbox.local` 虚拟目录映射 |

驱动素材随程序分发在 `toolbox/vdd/`（MTT）与 `toolbox/vdd/zako/`（Zako），编译时由 `Wbh.App.csproj` 自动复制到 exe 同目录的 `vdd\`。

---

## 3. 安装与编译

### 3.1 直接用（推荐普通用户）

1. 到 [Releases](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases) 下载最新 `wbh-vX.X-win-x64.zip`
2. 解压到任意目录（**建议不要放在 `C:\Program Files`**，驱动安装和日志写入可能需要目录权限）
3. 双击 `wbh.exe`，首次会弹 UAC——本工具需要管理员权限（装驱动 / 改显示拓扑）
4. 前提：系统需有 **WebView2 运行时**（Windows 11 与较新 Win10 已内置；没有则装一次 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)）

### 3.2 从源码编译（开发者）

环境：Windows + .NET SDK 8.0（版本见 `global.json`，当前要求 8.0.428，`rollForward: latestFeature`）。

```bash
git clone https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox.git
cd new-net8-davinci-nvidia-compute-toolbox
dotnet build wbh.sln -c Release
```

产物在 `src/Wbh.App/bin/Release/net8.0-windows/`：exe + dll + `toolbox\` + `vdd\`。NuGet 源配置见 `NuGet.config`。

> 若 `wbh.exe` 正开着，编译时可能锁住 DLL（MSB3027）——请先关掉工具窗口再编译。

> ⚠️ **当前源码的一个已知问题**：`Wbh.App.csproj` 引用了 `docs\CODEBUDDY.md`，但仓库里尚无 `CODEBUDDY.md`，编译前需先补上该文件或移除该引用。

---

## 4. GUI 使用

- **主页**：环境状态（硬件 / 算卡 / 驱动模式 / 虚拟屏 / 授权）、一键启动、启动进度与实时日志
- **检测中心**：状态、诊断、绑卡提示、更新检查、历史
- **更多工具**：分组的动作清单——配屏（安装 MTT / Zako、绑定 / 解绑、窗口归位）、无头串流四入口、虚拟屏精细控制、守卫与清理
- 所有写操作（绑卡 / 解绑 / 设分辨率 / 清理）默认 **DryRun**，需显式确认才执行

启动模式：`Normal`（全自动）、`Auto`、`AutoClean`、`Preview`（只看决策不改系统）、`Headless`（无头串流，不碰配屏）。

---

## 5. 权限与安全

- exe 带 **requireAdministrator** manifest：直接双击会弹 UAC；普通权限下命令行调用会报「请求的操作需要提升」
- 提权后当前目录可能变成 `System32`，程序内所有相对路径均用 `AppContext.BaseDirectory` 拼绝对路径
- **只读命令**（`status` / `probe` / `display plan` / `display safety` 等）不改系统；**写操作**必须显式 `--apply`
- 驱动安装会调用系统 `pnputil.exe` 与自带 `nefconw.exe`，安装 Zako 时会导入证书到受信任根——请确认你信任该驱动来源

---

## 6. 常见问题

**Q：报 `GPU memory is full` 但显存没满？**
A：跨卡 interop 失败。用 `wbh.exe status` 看 GL 落点；启动后实时日志会给出「OpenGL 回落到计算卡（绿）/ 回落错误到亮机卡（红）」的人话结论。

**Q：`display bind` 点了没反应？**
A：写操作默认 DryRun，加 `--apply` 才真正执行；GUI 里需要确认二次弹窗。

**Q：无头串流启动报 `VDD-NOT-READY`？**
A：该分支要求已有一块启用的 Zako/MTT 虚拟屏（Sunshine 串流会建好 Zako）。UU 隐私屏不算——请先在平板端开启串流。

**Q：编译时 MSB3027 DLL 被占用？**
A：关掉正在运行的 wbh.exe 窗口再编译。

**Q：Python 还需要装吗？**
A：不需要。Zako 控制已用 C# P/Invoke 重写，Python 仅作为可选信息显示，不参与判据。

---

## 7. 裸机部署清单

- 系统：Windows 10/11 x64
- 运行时：WebView2 Runtime（多数系统已内置）
- 权限：管理员（UAC 提权）
- 驱动素材：随 zip 分发（`vdd\` 与 `vdd\zako\`），无需另装 Sunshine
- 网络：更新检查需要联网；其余功能离线可用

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

> 🧰 **This is the C# .NET 8 rewrite**: a single main program with a WebView2 UI, five Core modules sharing one decision logic — no ps1 / bat / py wrapper layer.
> For dual-GPU machines (display card + headless NVIDIA compute card): one-click fix for fake FULL — auto virtual display → launch Resolve → restore physical screen when ready → clean up after playback.
> Previous script edition (archived): [davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/davinci-nvidia-compute-toolbox) — same principles and assets; this repo only rewrites the implementation, not the method.

A hands-on collection about **running DaVinci Resolve on headless compute cards** (GPUs with no video output). One V100 does the computing, a display card does the drawing — when they are mismatched, Resolve pops up a fake "GPU memory is full". This repo documents the root cause, the fix, real log evidence, and the script/storyboard for a 6–8 minute explainer video.

> In one line: **FULL is not the disease, it's a symptom — "compute" and "display" failed to shake hands.**
> 📌 **Source**: This repo builds on [v100-resolve-blackscreen](https://github.com/difaandailisi/v100-resolve-blackscreen), which documents why Resolve goes black on a Tesla V100 with a display card on Windows and the three workarounds — the starting point for the "fake FULL" analysis here.
> Condensed from three videos by Bilibili creator 水芙的达芬奇. This repo invents no method; it only structures and frame-checks the original material.

## 1. Scope and what it solves

**Applies to**: dual-GPU machines — a display card with a physical monitor (AMD / Intel) plus a headless NVIDIA compute card (Tesla / Quadro etc.); or a single-card headless setup (compute card only, no physical screen).

**Symptom**: DaVinci Resolve reports `Your GPU memory is full` on the timeline, yet memory is not full and audio waveforms / timecode keep running — the root cause is that the GL context lands on the display card while CUDA lands on the compute card, cross-card interop texture registration is refused, and DaVinci treats it internally as OOM.

**Approach**: install a virtual display bound to the compute card so the GL context **at the moment of startup** is fixed on it; once the project manager is in and the context is built, move the window back to the physical screen and close the virtual display.

**Core criterion (in one line)**: what decides the GL landing spot is "which GPU the online screens are attached to in that one second at startup", not "whether a compute-bound virtual display exists". Binding a card ≠ only the compute card's screen remains — if the display card is not disabled, you still get dual screens and still get fake FULL.

---

## 2. Architecture

Five Core modules + one CLI + one WebView2 GUI; the GUI and CLI **share one decision logic** (criteria are implemented only once, in the Core):

| Layer | Directory | Responsibility |
|---|---|---|
| DetectCore | `src/Wbh.Core/Detect/` | Read-only detection of hardware / compute card / virtual display / license / streaming state, one `Status()` pipeline |
| DisplayCore | `src/Wbh.Core/Detect/` | Virtual display decision: gates veto first → real signals → scenario weights → score only among healthy candidates |
| LaunchCore | `src/Wbh.Core/Launch/` | Launch Resolve, wait for context settlement, GL landing detection, black-screen hints, binding state |
| GuardCore | `src/Wbh.Core/Guard/` | Watchdog: recovery and host-following in streaming / exclusive scenarios |
| CleanCore | `src/Wbh.Core/Clean/` | Virtual display cleanup, stuck-state recovery, history |
| CLI | `src/Wbh.App/Cli.cs` | Prints Core results, **contains no decision logic** |
| GUI | `toolbox/GUI原型.html` + `src/Wbh.App/MainWindow.xaml.cs` | WebView2 host, `toolbox.local` virtual folder mapping |

Driver assets ship alongside the program in `toolbox/vdd/` (MTT) and `toolbox/vdd/zako/` (Zako); `Wbh.App.csproj` copies them to `vdd\` next to the exe at build time.

---

## 3. Install and build

### 3.1 Just run it (recommended for users)

1. Download the latest `wbh-vX.X-win-x64.zip` from [Releases](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases)
2. Extract to any folder (**avoid `C:\Program Files`** — driver install and log writing may need directory permissions)
3. Double-click `wbh.exe`; UAC appears on first run — this tool needs administrator rights (install drivers / change display topology)
4. Prerequisite: **WebView2 Runtime** (built into Windows 11 and newer Win10; otherwise install [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) once)

### 3.2 Build from source (developers)

Environment: Windows + .NET SDK 8.0 (version in `global.json`, currently 8.0.428, `rollForward: latestFeature`).

```bash
git clone https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox.git
cd new-net8-davinci-nvidia-compute-toolbox
dotnet build wbh.sln -c Release
```

Output goes to `src/Wbh.App/bin/Release/net8.0-windows/`: exe + dll + `toolbox\` + `vdd\`. NuGet sources are in `NuGet.config`.

> If `wbh.exe` is running, the build may lock a DLL (MSB3027) — close the tool window first.

> ⚠️ **Known issue in the current source**: `Wbh.App.csproj` references `docs\CODEBUDDY.md`, but `CODEBUDDY.md` is not yet in the repo — add that file or remove the reference before building.

---

## 4. GUI usage

- **Home**: environment status (hardware / compute card / driver mode / virtual display / license), one-click launch, launch progress and live log
- **Detect center**: status, diagnostics, binding hints, update check, history
- **More tools**: grouped action list — display setup (install MTT / Zako, bind / unbind, window relocating), four headless-streaming entries, fine-grained virtual display control, guard and cleanup
- All write operations (bind / unbind / set resolution / clean) default to **DryRun** and require explicit confirmation

Launch modes: `Normal` (full auto), `Auto`, `AutoClean`, `Preview` (decide only, no system change), `Headless` (headless streaming, no display setup).

---

## 5. Permissions and security

- The exe carries a **requireAdministrator** manifest: double-click triggers UAC; CLI calls without elevation report "operation requires elevation"
- After elevation the current directory may become `System32`; all relative paths in the program are resolved to absolute paths via `AppContext.BaseDirectory`
- **Read-only commands** (`status` / `probe` / `display plan` / `display safety` etc.) do not change the system; **write operations** require explicit `--apply`
- Driver installation invokes system `pnputil.exe` and the bundled `nefconw.exe`; installing Zako imports a certificate into the trusted root — make sure you trust the driver source

---

## 6. FAQ

**Q: `GPU memory is full` but memory isn't full?**
A: Cross-card interop failure. Run `wbh.exe status` to see the GL landing spot; after launch the live log gives a plain-language verdict ("OpenGL fell back to the compute card" in green / "fell back to the display card by mistake" in red).

**Q: `display bind` does nothing when clicked?**
A: Write operations default to DryRun; add `--apply` to actually execute; in the GUI a confirmation dialog must be accepted.

**Q: Headless streaming reports `VDD-NOT-READY`?**
A: That branch requires an already-enabled Zako/MTT virtual display (Sunshine streaming creates Zako). A UU privacy screen doesn't count — start streaming from the client first.

**Q: MSB3027 DLL locked at build time?**
A: Close the running wbh.exe window before building.

**Q: Is Python still needed?**
A: No. Zako control has been rewritten with C# P/Invoke; Python is only optional info display and takes no part in decisions.

---

## 7. Bare-machine deployment checklist

- OS: Windows 10/11 x64
- Runtime: WebView2 Runtime (built into most systems)
- Permissions: administrator (UAC elevation)
- Driver assets: shipped in the zip (`vdd\` and `vdd\zako\`), no separate Sunshine install needed
- Network: update check needs internet; everything else works offline

---

## 8. Behind the scenes: the video walkthrough (why FULL happens)

### 8.1 Why headless compute cards trigger the fake "GPU memory is full" error

**Bottom line:** the FULL is not real memory exhaustion (a 16 GB card is often using only 3 GB). It is DaVinci **mistranslating** a different failure into that message.

A headless card (V100 / Tesla / SXM2) has no HDMI/DVI — it can compute but cannot draw. The physical monitor hangs off a display card (e.g. RX580), so the OpenGL context naturally lives there. Playing one frame takes two pipelines — CUDA computes it (decode / grade / denoise) and OpenGL draws it into the preview window — and their handoff is called **interop** (internally `cuGraphicsGLRegisterImage`).

**Iron rule: compute and display must be the same card for interop to succeed.** The factory (CUDA) is on the V100, the painter (OpenGL) on the RX580 — different vendors. Windows returns `cudaErrorOperatingSystem`, and DaVinci misreports it as "GPU memory is full". You get FULL, black screen, playback stop — while memory is nowhere near full.

**Diagram 1 · The real cause of fake FULL** (CUDA on V100, OpenGL on RX580, cross-card interop handshake fails):

![Diagram 1 · The real cause of fake FULL](video-handoff/diagram-1-fake-full.svg)

**The breakthrough: the GL landing spot is decided by "which screens are online at the moment of startup".** Experiments ruled out window position (moving the window doesn't help) and the GPUDetect primary-GPU flag (GL still lands on RX580 even when V100 is marked primary). What matters is which GPU the online monitors are attached to when Resolve starts. The two approaches diverge here:

| Approach | Method | Cost |
|---|---|---|
| **UU virtual display** | Disables the RX580 driver so the whole card leaves the system; the physical screen is remotely composited | Any display-mode jitter (privacy-screen toggle / main-screen switch) desyncs context and window → black screen |
| **This repo's approach** | Keeps the RX580 driver enabled; only uses `DisplaySwitch /external` to temporarily take the physical screen offline → `Detected 0 monitors` → GL pinned to V100 → wait for the 4th context → `/extend` restores the screen | Order is strict; never disable the virtual display driver itself |

In one line: **UU makes the card disappear; we make the screen go offline.** The context is fixed once at startup; switching screens later doesn't change it.

**Diagram 2 · Where UU and our approach diverge** (topology at startup):

![Diagram 2 · Where UU and our approach diverge](video-handoff/diagram-2-branch.svg)

**Three-party timeline and four failure paths.** We (the script) control the order: single-screen → launch → wait for GL on V100 → wait for the 4th context → restore dual screens. Windows only manages whether screens are online. DaVinci decides everything in that one startup second, then never changes. Four failed paths: disabling RX580 (physical screen black), moving the window (can't change an existing context), rebooting to remember position (Resolve doesn't), restoring dual screens too early at 18:52 (crashed into dual-screen initialization); at 19:07 we waited for the 4th context and succeeded. **The line between success and failure is "that one second at startup", not playback time.**

**Diagram 3 · Three-party timeline at startup**:

![Diagram 3 · Three-party timeline at startup](video-handoff/diagram-3-timeline.svg)

**Diagram 4 · Four failure paths and the eventual success**:

![Diagram 4 · Four failure paths and the eventual success](video-handoff/diagram-4-failures.svg)

**Four prerequisites:** ① one headless card for CUDA + one card with an output for display; ② the virtual display driver must impersonate the compute card model (`friendlyname` in `vdd_settings.xml`); ③ never disable the virtual display driver itself (it will crash the system); ④ the order is fixed and Resolve must not be restarted. **Boundary:** what matters is not "whether the compute card has HDMI", but "whether the online screen at startup is attached to the card running CUDA" — if the card has HDMI and the monitor is plugged into it, FULL wouldn't occur in the first place.

### 8.2 Documents and assets (video-handoff/)

| File | Contents |
|---|---|
| [START-HERE.md](video-handoff/START-HERE.md) | Start card: reading order, asset paths, pitfalls, tool status |
| [HANDOFF.md](video-handoff/HANDOFF.md) | Handoff status: goal, completed work, key decisions, open questions |
| [VIDEO-CONTENT.md](video-handoff/VIDEO-CONTENT.md) | Content pack: full transcript (L), expression red lines (M), boundary Q&A (N), raw logs (I) |
| [SCRIPT-STORYBOARD.md](video-handoff/SCRIPT-STORYBOARD.md) | 6–8 min deep-dive script + storyboard (final) |
| [diagram-1-fake-full.svg](video-handoff/diagram-1-fake-full.svg) | Diagram 1: real cause of fake FULL |
| [diagram-2-branch.svg](video-handoff/diagram-2-branch.svg) | Diagram 2: UU vs our approach |
| [diagram-3-timeline.svg](video-handoff/diagram-3-timeline.svg) | Diagram 3: three-party timeline at startup |
| [diagram-4-failures.svg](video-handoff/diagram-4-failures.svg) | Diagram 4: four failure paths and success |

---

## 9. CLI

The command line only prints Core results. Full commands, parameters, defaults, exit codes and examples are in **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)**.

---

## 10. Credits

This project stands on these open-source and community works:

- **Fork track**: Zako VDD — [qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd); Foundation Sunshine — [qiin2333/Sunshine-Foundation](https://github.com/qiin2333/Sunshine-Foundation)
- **Official track**: MTT VDD — [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver); upstream Sunshine — [LizardByte/Sunshine](https://github.com/LizardByte/Sunshine)
- Author and community: 水芙的达芬奇 (Bilibili), [difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)

---

## 11. License

MIT — see [LICENSE](LICENSE).
