<div align="center">

# 达芬奇算力卡工具箱 · new .NET 8 版
**DaVinci Compute Card Toolbox · new .NET 8 Edition**

**Tesla V100 等无头计算卡跑 DaVinci Resolve —— C# .NET 8 重写版**
**A C# .NET 8 rewrite for running DaVinci Resolve on headless compute cards (Tesla V100 etc.)**

<a href="#chinese">🇨🇳 中文</a> · <a href="#english">🇬🇧 English</a>

</div>

---

<a id="chinese"></a>

## 中文

> 🧰 **这是 C# .NET 8 重写版**：单主程序 + WebView2 界面，五大 Core 共用一套判据，交付目录不再依赖 ps1 / bat / py 包装层。
> 双显卡（物理显示卡 + headless NVIDIA 算卡）机器上一键消除假 FULL：自动配屏 → 启动达芬奇 → 就绪后恢复物理屏 → 播完清屏。
> 上一代脚本版（存档）：[davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/davinci-nvidia-compute-toolbox) —— 原理与素材一脉相承，本仓库只重写实现，不改方法。

这是一份关于**无头计算卡（没有视频输出接口）跑达芬奇**的整理：一张 V100 负责算、一张显示卡负责显，两者错位就会弹出假的 "GPU memory is full"。本仓库收录完整的成因分析、解决方案、真实日志证据，以及一条 6–8 分钟科普视频的逐字稿与分镜。

> 一句话定位：**FULL 不是病，是症状——"算"和"显"没握上手。**
> 📌 **前提来源**：本仓库的原理整理建立在 [v100-resolve-blackscreen](https://github.com/difaandailisi/v100-resolve-blackscreen) 之上——那份仓库记录了 Tesla V100 配亮机卡在 Windows 下黑屏的成因与三种解法，是这里"假 FULL"分析的起点。
> 整理自 B 站 UP 主「水芙的达芬奇」的三条视频，本仓库不发明方法，只做结构化整理与逐帧核对。

### 一、这个版本是什么（new .NET 8）

> 🧰 **重写版，不是脚本版的搬运**：原理照旧，实现全部换掉。旧脚本版请到 [上一代仓库](https://github.com/difaandailisi/davinci-nvidia-compute-toolbox) 存档查看。

**技术栈**：C# .NET 8 单主程序 + WebView2 渲染 HTML 界面；P/Invoke 直调 Win32 / IOCTL，不再靠 ps1 / bat / py 包装层。交付目录 ps1 / bat / py 清零。

**五个 Core，一个能力一处实现**：

| Core | 职责 |
|---|---|
| `DetectCore` | 检测判据、型号优先级、`nvidia-smi` 单次懒加载缓存 |
| `LaunchCore` | 启动编排（Auto / Preview / Headless / NoAutoClean）、时序与沉降 |
| `DisplayCore` | 屏幕选择：门槛一票否决 → 真实 monitor 信号 → 场景硬规则 → 分数只在同池裁决 |
| `GuardCore` | 守护与接管/交还（Zako 与 Sunshine 串流共存） |
| `CleanCore` | 清残留、恢复物理屏 |

**GUI 与 CLI 共用 Core**：菜单项数量 ≠ 功能数量，同一能力只有一处实现。

**屏幕选择的关键修正**：`count=1` 只是配置残留，不是"已出屏"；真信号是 `monitor.Status=OK` + `enabled` + 控制接口在线。禁用的设备 / 控制接口失联直接一票否决、不参与打分；`prefer` 只在分数打平时决胜；场景权重跟着用途走（达芬奇 → MTT，Sunshine 串流 → Zako 让路）。

**虚拟显示驱动**：MTT VDD（官方路线）或 Zako VDD（改版路线），至少有一个。

### 二、为什么无头计算卡会出现达芬奇 full 报错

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

### 三、文档与素材（video-handoff/）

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

### 四、出处与许可

方法来自 B 站 UP 主「水芙的达芬奇」的三条视频，链接与 BibTeX 引用见 [VIDEO-CONTENT.md](video-handoff/VIDEO-CONTENT.md)。**本仓库不发明任何方法**，只做结构化整理、逐帧核对，并把"为什么报 FULL"讲清楚。

- **代码**（本仓库 C# .NET 8 源码及 GUI）：**MIT License**，见仓库根目录 [LICENSE](LICENSE)。
- **文字内容**（README、文档、逐字稿、分镜）：**CC BY-SA 4.0**（原视频与截图版权归原作者）。
- **第三方驱动与工具**：本工具箱不打包、不修改下列项目的代码，仅在运行时调用或引导安装；它们各自独立授权：
  - [MTT VDD](https://github.com/VirtualDrivers/Virtual-Display-Driver) — MIT
  - [Zako VDD](https://github.com/qiin2333/zako-vdd) — MIT
  - `nefconw`（用于静默补装 MTT）— MIT，许可全文见 [toolbox/tools/nefcon-LICENSE.txt](https://github.com/difaandailisi/davinci-nvidia-compute-toolbox/blob/main/toolbox/tools/nefcon-LICENSE.txt)
  - Sunshine / Foundation Sunshine、WebView2、DaVinci Resolve 等外部项目各遵循其原协议，不因本仓库授权而改变。

### 五、致谢 · 虚拟显示器上游

本工具箱支持两种虚拟显示器方案，分别站在两个优秀开源项目的肩膀上。感谢它们让"无显示输出算力卡 + 虚拟屏"成为可能：

- **改版路线**：虚拟显示器来自 [Zako VDD](https://github.com/qiin2333/zako-vdd)，由 [Foundation Sunshine](https://github.com/AlkaidLab/foundation-sunshine) 内置集成。感谢二者对 HDR 虚拟显示与串流共存的支持。
- **官方路线**：虚拟显示器来自 [MTT VDD](https://github.com/VirtualDrivers/Virtual-Display-Driver)，配合官方原版 [Sunshine](https://github.com/LizardByte/Sunshine) 使用。感谢二者提供独立、通用的虚拟显示器方案。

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

### 1. What this edition is (new .NET 8)

> 🧰 **A rewrite, not a port of the scripts**: same principles, completely new implementation. See the [previous repo](https://github.com/difaandailisi/davinci-nvidia-compute-toolbox) for the archived script edition.

**Stack**: a single C# .NET 8 program with an HTML UI rendered by WebView2; Win32 / IOCTL calls go directly through P/Invoke, with no ps1 / bat / py wrapper layer. The delivery tree contains zero ps1 / bat / py files.

**Five Core modules, one implementation per capability**:

| Core | Responsibility |
|---|---|
| `DetectCore` | Detection criteria, model priority, single lazy-loaded `nvidia-smi` cache |
| `LaunchCore` | Launch orchestration (Auto / Preview / Headless / NoAutoClean), timing and settle |
| `DisplayCore` | Screen selection: gates veto first → real monitor signals → scenario hard rules → score only breaks ties |
| `GuardCore` | Guard and takeover / hand-back (Zako coexisting with Sunshine streaming) |
| `CleanCore` | Clean up leftovers, restore the physical screen |

**GUI and CLI share the Core**: menu item count ≠ capability count; one capability has only one implementation.

**Key fix in screen selection**: `count=1` is only a config leftover, not "a screen is up"; the real signals are `monitor.Status=OK` + `enabled` + control interface online. A disabled device or an unreachable control interface is vetoed outright and never scored; `prefer` only breaks ties; scenario weights follow the use case (DaVinci → MTT, Sunshine streaming → Zako steps aside).

**Virtual display driver**: either MTT VDD (official track) or Zako VDD (fork track) — at least one is required.

### 2. Why headless compute cards trigger the fake "GPU memory is full" error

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

### 3. Documents and assets (video-handoff/)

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

### 4. Credit and license

The method comes from three videos by Bilibili creator 水芙的达芬奇; links and BibTeX citations are in [VIDEO-CONTENT.md](video-handoff/VIDEO-CONTENT.md). **This repo invents no method** — it only structures and frame-checks the material, and explains "why FULL happens".

- **Code** (C# .NET 8 sources and GUI in this repo): **MIT License**, see [LICENSE](LICENSE) at the repository root.
- **Text content** (README, docs, transcript, storyboard): **CC BY-SA 4.0** (original videos and screenshots remain the property of the original author).
- **Third-party drivers and tools**: This toolbox does not bundle or modify their code; it only invokes or guides their installation at runtime. Each keeps its own license:
  - [MTT VDD](https://github.com/VirtualDrivers/Virtual-Display-Driver) — MIT
  - [Zako VDD](https://github.com/qiin2333/zako-vdd) — MIT
  - `nefconw` (used to silently install MTT) — MIT, full text at [toolbox/tools/nefcon-LICENSE.txt](https://github.com/difaandailisi/davinci-nvidia-compute-toolbox/blob/main/toolbox/tools/nefcon-LICENSE.txt)
  - Sunshine / Foundation Sunshine, WebView2, DaVinci Resolve and other external projects follow their original licenses, unaffected by this repository's license.

### 5. Credits · virtual display upstreams

This toolbox supports two virtual display options, each standing on the shoulders of great open-source projects. Thanks to them for making "headless compute card + virtual screen" possible:

- **Fork track**: the virtual display comes from [Zako VDD](https://github.com/qiin2333/zako-vdd), bundled inside [Foundation Sunshine](https://github.com/AlkaidLab/foundation-sunshine) — thanks to both for HDR virtual displays and streaming coexistence.
- **Official track**: the virtual display comes from [MTT VDD](https://github.com/VirtualDrivers/Virtual-Display-Driver), paired with upstream [Sunshine](https://github.com/LizardByte/Sunshine) — thanks to both for a standalone, general-purpose virtual display.
