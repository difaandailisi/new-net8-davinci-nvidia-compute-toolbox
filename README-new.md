# 达芬奇 NVIDIA 计算卡工具箱（C# .NET 8 新版）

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

环境：Windows + .NET SDK 8.0（本机实测 `C:\tools\dotnet\dotnet.exe`，`DOTNET_ROOT=C:\tools\dotnet`）。

```bash
git clone https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox.git
cd new-net8-davinci-nvidia-compute-toolbox
DOTNET_ROOT=C:/tools/dotnet dotnet build wbh.sln -c Release
```

产物在 `src/Wbh.App/bin/Release/net8.0-windows/`：exe + dll + `toolbox\` + `vdd\`。NuGet 源配置见 `NuGet.config`。

> 若 `wbh.exe` 正开着，编译时可能锁住 DLL（MSB3027）——请先关掉工具窗口再编译。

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

## 8. CLI

命令行只做「打印 Core 的结果」，完整命令、参数、默认值、退出码与示例见 **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)**。

---

## 9. 致谢

本项目站在这些开源与社区工作之上：

- **改版路线**：Zako VDD — [qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd)；Foundation Sunshine — [qiin2333/Sunshine-Foundation](https://github.com/qiin2333/Sunshine-Foundation)
- **官方路线**：MTT VDD — [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)；官方 Sunshine — [LizardByte/Sunshine](https://github.com/LizardByte/Sunshine)
- 作者与社区：水芙的达芬奇（B站）、[difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)

---

## 10. 许可证

MIT — 见 [LICENSE](LICENSE)。
