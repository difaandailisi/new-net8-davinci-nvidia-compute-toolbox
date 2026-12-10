# 达芬奇 NVIDIA 计算卡工具箱（C# .NET 8 新版）
# DaVinci Resolve NVIDIA Compute-GPU Toolbox (C# .NET 8 Edition)

一句话：在「亮机卡 + NVIDIA 计算卡」（典型如 RX580 + Tesla V100）的双显卡机器上，把 **DaVinci Resolve 的 OpenGL/CUDA 上下文钉在计算卡上**，绕开跨卡 interop 失败导致的假 `GPU memory is full`，并管理虚拟显示器与串流场景。

In short: on dual-GPU machines (a display card plus a headless NVIDIA compute card, e.g. RX580 + Tesla V100), this tool pins **DaVinci Resolve's OpenGL/CUDA context to the compute card**, avoiding the fake `GPU memory is full` caused by cross-GPU interop failures, and manages virtual displays and streaming scenarios.

> 本仓库是 C# .NET 8 + WPF + WebView2 重写版。旧版 PowerShell / Rust 实现只作为逻辑参考，不随本仓库分发。
> This repository is a C# .NET 8 + WPF + WebView2 rewrite. Legacy PowerShell/Rust implementations serve only as logic references and are not distributed.

---

## 1. 适用范围与它解决什么 / Scope and problem solved

**适用**：双显卡机器——一块带物理屏的亮机卡（AMD / Intel），一块无显示输出的 NVIDIA 计算卡（Tesla / Quadro 等）；或单卡无头（只有计算卡、无物理屏）场景。

**Use cases**: dual-GPU systems with a display card (AMD/Intel) plus a headless NVIDIA compute card (Tesla/Quadro), or single headless compute-GPU systems.

**症状**：DaVinci Resolve 时间线报 `Your GPU memory is full`，但显存没满、音频波形和时间码照走——根因是 GL context 落在亮机卡、CUDA 落在计算卡，跨卡 interop 注册纹理被拒，达芬奇内部按 OOM 处理。

**Symptom**: Resolve reports `Your GPU memory is full` although VRAM is not full — the GL context lands on the display card while CUDA runs on the compute card; cross-GPU texture registration is rejected and Resolve treats it as OOM.

**做法**：装一块绑定计算卡的虚拟显示器，让 Resolve **启动那一刻**的 GL context 固化在计算卡上；进项目管理器、context 建完后即可把窗口搬回物理屏、关闭虚拟屏。

**Approach**: create a virtual display bound to the compute card so that Resolve's GL context is fixed on it **at startup**; once the project manager is ready, move the window back to the physical screen and close the virtual display.

**核心判据（一句话）**：决定 GL 落点的是「启动那一秒在线的屏挂在哪块卡上」，而不是「有没有一块绑了算卡的虚拟屏」。绑卡 ≠ 只剩算卡屏——亮机卡没禁照样双屏、照样假 FULL。

**Key criterion**: GL placement is decided by which card owns the online display **at the moment of launch**, not by whether a compute-bound virtual display exists. Binding a card does not mean only that card's screen is online — if the display card is still enabled you still get two screens and a fake FULL.

---

## 2. 架构 / Architecture

Core + CLI + WebView2 GUI；GUI 与 CLI **共用同一套判据**（判据只在 Core 里实现一次，禁止第二份）。
Core + CLI + WebView2 GUI; GUI and CLI **share one set of criteria** (each criterion is implemented once in Core only — no second copy).

| 层 Layer | 目录 Path | 职责 Responsibility |
|---|---|---|
| DetectCore | `src/Wbh.Core/Detect/` | 硬件/算卡/虚拟屏/授权/串流只读检测，`Status()` 一次性流水线 / read-only detection, single-pass `Status()` pipeline |
| ResolveHealthCore | `src/Wbh.Core/Detect/` | 当前会话实时 GL/FULL 判据：按 `BMD_BUILD_UUID` 切会话、按 `use_vdd` 判 Zako、标注启动归属 / live session GL/FULL criteria: session slicing, `use_vdd`, launch ownership |
| DisplayCore | `src/Wbh.Core/Detect/` | 虚拟屏配屏决策：门槛一票否决 → 真信号 → 场景权重 → 打分 / display planning: veto gates → real signals → weights → scoring |
| DisplaySafety | `src/Wbh.Core/Detect/` | 串流安全门：`CanTouchZako`、`StreamModeLocked`、`AnyStreamActive` / streaming safety gate |
| LaunchCore | `src/Wbh.Core/Launch/` | 启动达芬奇、等 context 固化、GL 落点判定、黑屏提示、token 停流 / launch, context settling, GL verdict, black-screen notice, token-based stream stop |
| GuardCore | `src/Wbh.Core/Guard/` | 全局热键守卫、看门狗、退出所有串流 / global hotkey guard, watchdog, exit-all-streaming |
| CleanCore | `src/Wbh.Core/Clean/` | 虚拟屏清理、恢复、智能全禁 / virtual display cleanup, restore, smart disable-all |
| SunshineApi | `src/Wbh.Core/Sunshine/` | 本机令牌查/停 Sunshine 会话（现读不缓存、断网可用、无需账户密码）/ local-token session query/stop (fresh read, offline-capable, no account password) |
| CLI | `src/Wbh.App/Cli.cs` | 只打印 Core 结果，**不含任何判据** / prints Core results only, no criteria |
| GUI | `toolbox/index.html` + `src/Wbh.App/MainWindow.xaml.cs` | WebView2 承载，`toolbox.local` 虚拟目录映射 / WebView2 host, `toolbox.local` virtual mapping |

驱动素材随程序分发在 `toolbox/vdd/`（MTT）与 `toolbox/vdd/zako/`（Zako），编译时由 `Wbh.App.csproj` 自动复制到 exe 同目录的 `vdd\`。
Driver assets ship in `toolbox/vdd/` (MTT) and `toolbox/vdd/zako/` (Zako); the build copies them to `vdd\` next to the exe.

---

## 3. 安装与编译 / Install and build

### 3.1 直接用（推荐普通用户）/ For end users

> **绿色免安装，不提供安装程序 / Portable — no installer**：本工具以 zip 分发，解压即用、删除即走，不写注册表、不装服务、**没有 setup.exe**。这样便于整目录回滚——驱动 / 显示拓扑类工具出问题可直接删掉重来；更新时覆盖解压即可。
> **Portable, no installer**: shipped as a zip — extract and run, delete to remove. No registry writes, no services, **no setup.exe**. This makes a full-directory rollback easy (important for a driver/display-topology tool); updates are just an overwrite-extract.

1. 到 [Releases](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases) 下载最新 `wbh-v2.0-win-x64.zip`（当前 v2.0）/ download the latest `wbh-v2.0-win-x64.zip` (currently v2.0) from Releases
2. 解压到任意目录（**建议不要放在 `C:\Program Files`**，驱动安装和日志写入可能需要目录权限）/ extract anywhere (avoid `C:\Program Files` — driver install and log writes may need directory permissions)
3. 双击 `wbh.exe`，首次会弹 UAC——本工具需要管理员权限（装驱动 / 改显示拓扑）/ run `wbh.exe`; UAC will prompt — admin rights are required (driver install / display topology changes)
4. 前提：系统需有 **WebView2 运行时**（Windows 11 与较新 Win10 已内置；没有则装一次 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)）/ prerequisite: **WebView2 Runtime** (built into Windows 11 and recent Win10; otherwise install it once)

### 3.2 从源码编译（开发者）/ Build from source

环境：Windows + .NET SDK 8.0。
Requirements: Windows + .NET SDK 8.0.

```bash
git clone https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox.git
cd new-net8-davinci-nvidia-compute-toolbox
dotnet build wbh.sln -c Release
```

产物在 `src/Wbh.App/bin/Release/net8.0-windows/`：exe + dll + `toolbox\` + `vdd\`。NuGet 源配置见 `NuGet.config`。
Output: `src/Wbh.App/bin/Release/net8.0-windows/` — exe + dll + `toolbox\` + `vdd\`. NuGet sources are in `NuGet.config`.

> 若 `wbh.exe` 正开着，编译时可能锁住 DLL（MSB3027）——请先关掉工具窗口再编译。
> If `wbh.exe` is running, the build may fail with MSB3027 (DLL locked) — close the toolbox window first.

> MD 文档缺失不会导致编译失败：`Wbh.App.csproj` 里所有 `None Include` 都带 `Exists()` 条件，缺文件只跳过复制。
> Missing MD files will not break the build: every `None Include` in `Wbh.App.csproj` has an `Exists()` condition, so missing files are simply skipped.

---

## 4. GUI 使用 / GUI usage

- **主页 Home**：环境状态（硬件 / 算卡 / 驱动模式 / 虚拟屏 / 授权）、「OpenGL 落点 · 上次启动记录」+「当前会话实时状态」、一键启动、启动进度与实时日志 / environment status, historical GL placement + live session status, one-click launch, progress and live log
- **检测中心 Detect center**：状态、诊断、绑卡提示、更新检查、历史；GL 行明确区分"上次启动"与"当前会话" / status, diagnosis, binding hints, update check, history; GL rows distinguish last-launch from live session
- **更多工具 More tools**：分组动作清单——配屏、无头串流、虚拟屏精细控制、守卫与清理；二级页返回统一回到「更多工具」/ grouped action list; sub-page back always returns to More Tools
- 所有写操作（绑卡 / 解绑 / 设分辨率 / 清理）默认 **DryRun**，需显式确认才执行 / all write actions default to **DryRun**, requiring explicit confirmation

### 4.1 全局热键 / Global hotkeys

> 热键由**守卫进程**注册（`wbh.exe guard watch`）。主 GUI 不注册热键——必须先点启动按钮或「开启紧急守卫」，热键才有效。
> Hotkeys are registered by the **guard process** (`wbh.exe guard watch`), not by the main GUI. Launch Resolve from the toolbox or enable the guard first; otherwise the hotkeys are inactive.

| 热键 Hotkey | 行为 Behavior |
|---|---|
| `Ctrl+Shift+Alt+L` | 全禁/恢复虚拟屏切换：Zako 正被 Sunshine 虚拟屏串流使用（`use_vdd=true`）时**保留 Zako**，禁其余（MTT/UU/Honor）；读不到会话时保守保留 Zako。不杀达芬奇、不动驱动包 / toggle disable-all/restore: keep Zako if used by a `use_vdd=true` Sunshine session, disable the rest; conservative keep on read failure. Does not kill Resolve or touch driver packages |
| `Ctrl+Shift+Alt+X` | 紧急恢复：杀 Resolve + `DisplaySwitch /extend` 恢复物理屏 + 拆 Zako + 禁 MTT / emergency recovery: kill Resolve, restore physical display, destroy Zako monitor, disable MTT |

**「退出所有串流」按钮 / "Exit all streaming" action**：停 Sunshine 会话（本机 token）+ UU/荣耀无接口仅提示手动断 + **无条件全禁四类虚拟屏** + 清本工具串流标签。/ Stops Sunshine session via local token, prompts manual disconnection for UU/Honor (no API), unconditionally disables all four virtual display types, and clears the toolbox stream-mode flag.

**「通用虚拟显示器串流模式」/ Generic virtual-display streaming**：00:15 实测路线——禁亮机卡 → Zako 绑算卡出屏 → 不独占启动 → 项目管理器 +10s 恢复亮机卡；**会短暂中断 Sunshine 串流**（令牌停会话，启动后按原分辨率恢复，刷新率固定 60），**启动后不清屏**，虚拟屏留给串流。实验性质，会关闭物理亮机卡。
The 00:15 verified route: disable display GPU → bind Zako to compute GPU → launch without exclusive mode → restore display GPU 10s after project manager. **Briefly interrupts Sunshine streaming** (token stop, resolution restored afterwards at fixed 60 Hz), **does not clear the screen** after launch. Experimental; disables the physical display GPU.

启动模式：`Normal`（全自动）、`Auto`、`AutoClean`、`Preview`（只看决策不改系统）、`Headless`（无头串流）。
Launch modes: `Normal`, `Auto`, `AutoClean`, `Preview` (decision preview only), `Headless` (streaming).

---

## 5. 权限与安全 / Permissions and security

- exe 带 **requireAdministrator** manifest：双击会弹 UAC / exe has a **requireAdministrator** manifest; UAC will prompt
- 提权后当前目录可能变成 `System32`，所有相对路径均用 `AppContext.BaseDirectory` 拼绝对路径 / after elevation the CWD may become `System32`; all paths are resolved via `AppContext.BaseDirectory`
- **只读命令**（`status` / `probe` / `display plan` / `display safety`）不改系统；**写操作**必须显式 `--apply` / read-only commands do not change the system; write actions require explicit `--apply`
- Stop Sunshine streaming uses the **local token** read fresh from `local-auth.token` on every call — no caching, offline-capable, **no account password required or stored**
- 驱动安装调用系统 `pnputil.exe` 与自带 `nefconw.exe`；安装 Zako 时会导入证书到受信任根——请确认信任该驱动来源 / driver install uses `pnputil.exe` and bundled `nefconw.exe`; Zako install imports a cert to Trusted Root — make sure you trust the driver source
- **禁用虚拟屏只禁设备实例，不动驱动包**：本机实测禁用虚拟显示驱动本身曾导致系统硬卡死 / disable-all only disables **device instances**, never driver packages — disabling the driver itself has caused hard system freezes on this machine

---

## 6. 常见问题 / FAQ

**Q：报 `GPU memory is full` 但显存没满？/ Reports `GPU memory is full` but VRAM is fine?**
A：跨卡 interop 失败。用 `wbh.exe status --json` 看 `health`：它按会话切片给出当前 GL 落点与 FULL 状态；`gl_context` 只是上次启动的历史值。/ Cross-GPU interop failure. Use `wbh.exe status --json` and inspect `health`: it slices the live session for current GL/FULL status; `gl_context` is only the last-launch historical value.

**Q：主页显示「达芬奇未运行」但它明明开着？/ Home says "Resolve not running" while it is?**
A：旧版 exe/DLL 与新版 HTML 混用会导致该误显示；重启工具箱加载新 DLL。手动启动的达芬奇会标「非本工具启动（仅供观察）」。/ Mixing an old exe/DLL with new HTML causes this; restart the toolbox. A manually launched Resolve is marked "not launched by this toolbox (observation only)".

**Q：按 L/X 没反应？/ Hotkeys do nothing?**
A：热键只在守卫进程注册。先点启动按钮或「开启紧急守卫」。/ Hotkeys live only in the guard process. Use a launch button or enable the guard first.

**Q：`display bind` 点了没反应？/ `display bind` does nothing?**
A：写操作默认 DryRun，加 `--apply` 才执行；GUI 需要二次确认。/ Write actions default to DryRun; add `--apply` or confirm twice in the GUI.

**Q：无头串流启动报 `VDD-NOT-READY`？/ Headless launch reports `VDD-NOT-READY`?**
A：该分支要求已有一块启用的 Zako/MTT 虚拟屏（Sunshine 串流会建好 Zako）。UU 隐私屏不算——请先在平板端开启串流。/ Requires an enabled Zako/MTT virtual display (Sunshine creates Zako). UU's display does not count — start streaming on the tablet first.

**Q：Python 还需要装吗？/ Is Python needed?**
A：不需要。Zako 控制已用 C# P/Invoke 重写，Python 仅作为可选信息显示。/ No. Zako control is C# P/Invoke; Python is only an optional informational field.

---

## 7. 裸机部署清单 / Clean-machine checklist

- 系统 OS：Windows 10/11 x64
- 运行时 Runtime：WebView2 Runtime（多数系统已内置 / built into most systems）
- 权限 Privileges：管理员（UAC 提权 / admin via UAC）
- 驱动素材 Drivers：随 zip 分发（`vdd\` 与 `vdd\zako\`），无需另装 Sunshine / bundled in the zip, no separate Sunshine install needed
- 网络 Network：更新检查需要联网；其余功能离线可用 / only the update check needs internet; everything else works offline

---

## 8. CLI

命令行只做「打印 Core 的结果」，完整命令、参数、默认值、退出码与示例见 **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)**。
The CLI only prints Core results. See **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)** for all commands, options, defaults, exit codes and examples.

---

## 9. 致谢 / Credits

本项目站在这些开源与社区工作之上 / This project builds on these open-source and community efforts:

- **改版路线 Modified route**：Zako VDD — [qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd)；Foundation Sunshine — [qiin2333/Sunshine-Foundation](https://github.com/qiin2333/Sunshine-Foundation)
- **官方路线 Official route**：MTT VDD — [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)；官方 Sunshine — [LizardByte/Sunshine](https://github.com/LizardByte/Sunshine)
- 作者与社区 Author & community：水芙的达芬奇（B站 / Bilibili）、[difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)

---

## 10. 许可证 / License

MIT — 见 [LICENSE](LICENSE)。/ MIT — see [LICENSE](LICENSE).
