# CODEBUDDY.md —— 达芬奇工具箱（DAFENQI V100）长期生效约定

> 本文件是本项目的硬约束。任何 AI 接手先读它，按它执行，不要凭习惯另起炉灶。
> 长期有效，除非用户明确书面修改。

---

## 0. 语言边界（锁定）

**当前阶段：C# .NET 8 主体 + 5 Core + CLI + 提权 + 检测 + 流程；HTML/WebView2 界面；Rust 一行不写。**

- IOCTL 一律用 **C# P/Invoke**（`NativeMethods.cs`），只读 PING + 结构体对齐验证。
- **不许提议用 Rust 重写 PING**：unsafe、结构体布局、驱动返回校验，Rust 不会让它变简单。
- 旧代码目录（`VDD工具箱` / `Documents\达芬奇 计算卡 full修复 工具箱`）**只读参考**，不写入、不迁移、不复用其语法。

### 未来只有三道门槛全过才准动 Rust，缺一不可

1. **实测门槛**：profiler / Stopwatch 真实数据证明某块持续耗时或频繁运行。不接受“感觉慢”或“理论上更快”。
2. **边界门槛**：只做纯函数 DLL（C# P/Invoke）或独立 sidecar exe（JSON / stdio / 管道），接口只传简单参数，不跨语言传复杂对象；不碰菜单、流程、GUI。
3. **收益门槛**：预估收益 > 双语言维护 + ABI 风险 + 编译慢的成本。

**默认答案永远是“不写 Rust”。三门槛没全过，看到“也许该用 Rust”的念头，直接按 C# 写，不要问用户。**

候选位置（仅在过门槛后）：大量日志/事件高速解析、大文件校验/批量数据、独立高频监控/应急守护进程、真正需要极致稳定的底层小工具。

不该用 Rust：GUI/WebView2/HTML、14 菜单项、流程编排、提权、启动、nvidia-smi 包装、文件管理、配置、日志展示、更新检查、一天几次的 IOCTL、需求不稳的代码。

---

## 1. 目录与交付

- **唯一代码目录**：`C:\DAFENQI V100`
- **交付目录**：`wbh.exe` + `GUI原型.html` 一对；交付目录 `ps1/bat/py` 数 = 0
- **开发脚本**：`tools/dev/` 下可放对比、验证脚本，不算违规，不进交付目录
- 不硬吹“纯单文件”——WebView2 必须映射磁盘上真实 html

---

## 2. 架构

- 5 个 Core：`DetectCore` / `LaunchCore` / `DisplayCore` / `GuardCore` / `CleanCore`
- 菜单可显示 14 项（不破坏习惯），但底层只有 5 个 Core：**菜单项数量 ≠ 功能数量**
- 每个能力只有一个实现：检测只在 DetectCore、配置只在 Config.cs、进程只在 ProcessUtil.cs、日志只在 Logger.cs、IOCTL 常量只在 `VddContract.cs`
- GUI 和 CLI 共用同一套 Core，不许各自实现判据
- 写新类前先搜现有类有没有该方法，有就调用，禁止复制粘贴
- 发现第二处实现 → 删掉，改调用第一处

---

## 3. 顺序铁律

1. **先 CLI 后 GUI**：判据没在命令行跑对之前，GUI 一行别写。
2. **风险前移**：IOCTL 最小 PING 第一步做，三条成功判据缺一不可（见第 5 节）。
3. **判据闭环**：`wbh.exe status` 四项结论与 `detect.ps1` 一致才算 DetectCore 过关。**不是字面格式一致，是结论一致**。
4. **验收第 0 项**：干净机器（无 .NET、无开发工具）冒烟测试 `status` + GUI，开发机测不出来。

---

## 4. 参考来源（只学逻辑，不抄代码）

两边都看，互相印证：

- 线上：`https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox` → 《达芬奇工具箱-原生版最终指令-给AI看.md》第 2 节 + `toolbox/lib/common.ps1`
- 本地旧代码：`达芬奇 计算卡 full修复 工具箱\wbh-core\`（**注意不是 VDD工具箱\wbh-core，那个路径不存在**）

判定标准：用 C# 自己的方式重新实现，不翻译 Rust 语法，不复制 ps1 结构。

### 判据规则（照抄 common.ps1，一个别改）

- SetupAPI 枚举 PCI 认卡；GDI `EnumDisplaySettingsEx` 判出屏（等价 `CurrentHorizontalResolution>0`）；WMI 只作辅助补设备状态/驱动日期
- 算卡 = NVIDIA 且无活动分辨率；有分辨率 = 显示卡；命中虚拟适配器特征的跳过
- 双显卡：compute>0 且 display>0；仅虚拟屏模式分辨率空时按非 NVIDIA 适配器推断
- 单卡无头：compute==1 且 display==0（模式 B，合法，**别判成硬件不满足**）
- 型号优先级：GDI `DeviceString` > SetupAPI `DeviceDesc` > 注册表 `DriverDesc` > 泛化 `NVIDIA`。SXM2 在 GDI 读不到名，必须走 SetupAPI/注册表补准确型号
- 驱动版本：SetupAPI `DriverVersion` 优先，注册表兜底
- **驱动模式只信 `nvidia-smi -q` 的 Driver Model，绝不从 GDI 可见性反推**（SXM2 WDDM ≠ TCC）
- `nvidia-smi` 做成**单次懒加载缓存**：第一次调用存静态字段，后续直接返回缓存。方法注释写明“NVML 不支持并发，第二次 exit=5”。靠人记不住，靠结构保证
- `nvidia-smi` 带 6 秒超时，按序找绝对路径（System32 → NVSMI → 注册表 → 裸命令），失败显示“未知”不报“没卡”
- 串流判据读**日志尾部** `Starting/Stopping streaming session` 事件，**绝不用进程名**
- Studio 授权两级：`Resolve_License.txt` + dongle 弱判 / `127.0.0.1:1144` 端口强判；多显卡非 Studio 提示别白黑屏
- 六条判据和型号优先级做成 `DetectCore.Status()` 里的一次性流水线，别让调用方自己拼判据

---

## 5. IOCTL 契约（已实测，别再推倒）

- 唯一权威来源：`qiin2333/zako-vdd` → `Common/Include/vdd_control_ioctl.h`（Sunshine 侧同份，必须 byte-for-byte 一致）
- GUID：`{DA9F8C2B-7E4F-49A1-9D4E-6F2B0E1A0C4D}`
- `IOCTL_VDD_COMMAND = 0x0022A000`（写操作，有副作用）
- `IOCTL_VDD_PING = 0x00226004`（**无 payload**，只能证明 DeviceIoControl 返回 true）
- `IOCTL_VDD_QUERY_FRAME_CHANNEL_CAPS = 0x00226008`（只读，返回 32B `VDD_FRAME_CHANNEL_CAPS`）
- `IOCTL_VDD_OPEN_FRAME_CHANNEL = 0x0022E00C`（**有副作用，探活阶段禁止调用**）
- 设备路径：注册表 `DeviceClasses\{guid}` 的子键 `##?#ROOT#DISPLAY#0001#{guid}` 反推 `\\?\ROOT#DISPLAY#0001#{guid}`
- **CTL_CODE 禁止脑算**：必须独立实现交叉核对。曾把 OPEN 算成 `0x22C00C`，实测应为 `0x22E00C`
- 结构体：`StructLayout(Sequential, Pack=8)`；7 个字段偏移 `0/4/8/12/16/20/24`；`sizeof==32`
- **查 DeviceClasses 不要吞异常**：`Get-ChildItem -ErrorAction SilentlyContinue` 会静默返回空，极易误判成“驱动未安装”。用 `RegistryKey.GetSubKeyNames()` 并显式捕获异常
- 三条成功判据：① DeviceIoControl 返回 true；② 返回长度符合契约（PING=0 / CAPS=32）；③ 已知固定字段对得上（CAPS `Size=32` 且 `Version=1`）。PING 本身无 payload，②③ 由 CAPS 承担

---

## 6. 环境（新机器重放见 ENVIRONMENT.md）

- SDK：全路径 `C:\tools\dotnet\dotnet.exe`（8.0.428）；PATH 里的 Program Files\dotnet 只有 runtime 无 SDK
- `DOTNET_ROOT=C:\tools\dotnet`
- NuGet：华为云主 + nuget.org fallback；`add package` 必须显式 `--version` 指定 8.x（否则拉 11.0.0）
- WPF 项目 implicit usings **不含** `System.IO` / `System.Text`，用到必须显式 `using`
- UI：HTML 本体为 `VDD工具箱\GUI原型.html`（381 行），WebView2 承载，`SetVirtualHostNameToFolderMapping("toolbox.local", root)`，不能用 `file://`
- JS 只发纯字符串 `ready` / `act:按钮名`，C# 用 `JsonSerializer.Deserialize<string>` 解析
- 提权：C# 自己判断管理员 + `ProcessStartInfo.Verb="runas"`，不要 bat 壳；UAC 后当前目录可能变 System32，**所有相对路径必须用 `AppContext.BaseDirectory` 拼绝对路径**

---

## 7. 约定来源

- 本文件按用户 2026-12-07 “Rust 边界约定——写进 CODEBUDDY.md，长期生效” 指令建立
- 前面几节的勘误与实测结论同步记录在 `ENVIRONMENT.md` 第 6/7 节
