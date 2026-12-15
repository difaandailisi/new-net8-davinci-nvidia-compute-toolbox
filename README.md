<div align="center">

# 达芬奇 NVIDIA 计算卡工具箱（C# .NET 8 新版）
**DaVinci Resolve NVIDIA Compute-GPU Toolbox (C# .NET 8 Edition)**

**Tesla V100 + DaVinci Resolve GPU memory is full / fake FULL / black preview fix** · headless NVIDIA compute card · OpenGL ICD · nvoglv64 · Main Display GPU · CUDA/OpenGL interop on one GPU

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

> **两条路线的时间差**：12-06 19:07 那次成功走的是路线 A（日志 `gl=cuda=V100 / interopFails=0`，当时尚未写 ICD）；ICD 路线 B 是 12-10 才发现、代价更小的另一条路。两者是先后发现的独立机制，详见 §2.9 时间线。

---

## 2. OpenGL ICD 技术说明（从官方机制到本机实测，完整可复核）

> 本工具箱开源。这一章把「OpenGL ICD 是什么 / 官方怎么设计 / 为什么无头卡会选错卡 / 我们查明了什么 / 与旧版选卡 BAT 的区别 / 怎么自己复现」全部写清楚。所有结论标注来源：【官方】微软一手文档、【第三方】公开原帖、【实测】本机对照实验、【推断】未实测的推测。目标是让任何人和后续 AI **搜到就能懂、照着就能验**。
>
> 📖 **深度阅读（中英双语）**：[《Windows 上把 OpenGL 指定到某张显卡：机制、官方依据与实操》](Windows_OpenGL_ICD_选卡完整说明.md) —— 官方四步加载流程、官方八键全名单（含 Wow）、两条路线逐键对照、10 条可查证据清单、风险与回退。本章是速查版，那份是完整版。

### 2.1 先搞懂 ICD：OpenGL 是怎么找到"该用哪张卡的驱动"的

**ICD = Installable Client Driver（可安装客户端驱动）**。Windows 上的 OpenGL 本身只是一层转发门面 `opengl32.dll`，真正的渲染实现在显卡厂商提供的 ICD 动态库里：

- AMD 的 ICD：`atio6axx.dll` / `atig6pxx.dll`
- NVIDIA 的 ICD：`nvoglv64.dll`（64 位）/ `nvoglv32.dll`（32 位）

应用调用 `glBegin()` 之类函数时，流程是：

```
应用 → opengl32.dll（系统转发层）
     → 读注册表，确定"当前该加载哪个 ICD"
     → LoadLibrary(那个 DLL) → 真正的 OpenGL 驱动渲染
```

**关键：这台机器有两张显卡，就有两套 ICD。** 选了 AMD 的 ICD，OpenGL 就画在 RX580 上；选了 NVIDIA 的 ICD，就画在 V100 上。所谓"选卡"，本质就是**决定加载哪个 ICD**。

**这就是无头卡假 FULL 的根源**（详见 §9）：CUDA 用 V100 算帧、OpenGL 若被解析到 RX580 画预览，跨卡 interop 失败 → 达芬奇误报 `GPU memory is full`。所以整个工具箱的核心问题可以归结为一句话——**怎么让 OpenGL 去加载 V100 的 ICD**。

### 2.2 官方路径与键值（微软一手文档，逐字）

- 出处：微软《Loading an OpenGL Installable Client Driver》
  <https://learn.microsoft.com/zh-cn/windows-hardware/drivers/display/loading-an-opengl-installable-client-driver>（文档标识 `ff568203`）
- 原文：「若要查找 OpenGL ICD 的名称，`D3DKMTQueryAdapterInfo` 在以下项中搜索注册表：
  `HKLM\System\CurrentControlSet\Control\Class\{Adapter GUID}\0000\`」
- 官方列出的值：`OpenGLDriverName`（REG_SZ，ICD 的文件名）、`OpenGLVersion`（REG_DWORD）、`OpenGLFlags`（REG_DWORD），另有 64 位系统跑 32 位驱动的 `*_Wow` 对应四项。
- 显示适配器类 GUID（Khronos / NVIDIA 官方社区交叉印证）：`{4D36E968-E325-11CE-BFC1-08002BE10318}`。每张显卡占一个槽 `\0000`、`\0001`、`\0002`……

**官方推荐的做法**是：显卡驱动安装程序**自动**往自己的槽位注册 ICD（VirtualBox 等软件 ICD 也照此办理），并明确建议**不要手工改注册表**——重装驱动是它给的通用排障方案。

**一条必须说清的事实**：微软这篇文档里 **`OpenGLVendorName` 出现 0 次**（我用 curl 抓了 zh-cn 与 en-us 两个版本、去标签后逐字计数，不是看摘要）。也就是说——官方记载的是 **per-adapter 槽位架构 + `OpenGLDriverName` 这条正门**；`OpenGLVendorName` 是一个**未被文档记载（undocumented）**的键。本工具箱从未声称"官方写了这个键"，我们走的是**同架构下实测撞出来的一条侧门**。

### 2.2b 官方加载四步流程 + 八键全名单（含 Wow）

微软文档描述的 OpenGL 运行时确定并加载 ICD 的**四步流程**（`D3DKMTQueryAdapterInfo` 配 `KMTQAITYPE_UMOPENGLINFO`）：

1. 调 `D3DKMTQueryAdapterInfo`，在 `D3DKMT_QUERYADAPTERINFO.Type` 设 `KMTQAITYPE_UMOPENGLINFO`，取得 ICD 的**名称 / 版本 / 标志**；
2. 检查返回的 ICD **版本号**，验证其版本；
3. 用 ICD 的**名称**加载该 ICD；
4. 初始化对 ICD **函数表**的访问权。

`KMTQUERYADAPTERINFOTYPE` 枚举页说明：`pPrivateDriverData` 指向 `D3DKMT_OPENGLINFO`，非 DirectX 应用可用此名称直接调 ICD（但不推荐）。

**官方在 `...\Class\{Adapter GUID}\0000\` 下记载的八个键**（32 位 Vista 显示驱动为例）：

| 条目 | 类型 | 官方说明 |
|---|---|---|
| `UserModeDriverName` | REG_SZ | D3D 用户模式显示驱动名（D3D 呈现必需，无论是否支持 OpenGL ICD） |
| `OpenGLDriverName` | REG_SZ | **OpenGL ICD 的名称**（如 `Mydriver.dll`） |
| `OpenGLVersion` | REG_DWORD | 运行时用于验证 ICD 的版本号 |
| `OpenGLFlags` | REG_DWORD | 位掩码：bit0 `0x1`=兼容性；bit1 `0x2`=调 ICD 交换缓冲区前不调 finish |
| `UserModeDriverNameWow` | REG_SZ | 64 位机上 32 位驱动对应项 |
| `OpenGLDriverNameWow` | REG_SZ | 同上 |
| `OpenGLVersionWow` | REG_DWORD | 同上 |
| `OpenGLFlagsWow` | REG_DWORD | 同上 |

**这八键是官方全名单——里面没有 `OpenGLVendorName`，也没有 `OpenGLVendorNameWow`。** 这是 §2.2 "0 次命中"的更精确版本：官方名单是封闭的八键，我们用的第九个键（VendorName）在名单之外。

Khronos 论坛 NVIDIA 的 Detlef Roettger 对机制的解读：「`opengl32.dll` 来自微软，含软件 OpenGL 1.1 实现**以及加载 ICD 的机制**；厂商 ICD 随驱动安装，应用链接 `opengl32.lib`→加载 `opengl32.dll`→它在运行时加载 GPU 厂商的 ICD。」一句话：**opengl32.dll 是转发层，真正干活的是厂商 ICD DLL**——这就是 §2.1 流程图的官方出处。

### 2.3 公开世界里"选 OpenGL 用哪张卡"的八类办法（全网调研）

Windows 的 WGL / OpenGL **没有一个官方的选卡 API**。所以所有办法都是绕开它或改写它的输入。调研汇总：

| # | 方法 | 层次 | 官方? | 跨厂商? |
|---|---|---|---|---|
| 1 | NVIDIA 控制面板「首选 GPU / OpenGL 渲染 GPU」 | 驱动面板 | ✅ | 否（同厂） |
| 2 | Windows 设置→图形→高性能 | D3D12 调度 | ✅ | 对 OpenGL 基本无效 |
| 3 | 导出 `NvOptimusEnablement` / `AmdPowerXpressRequestHighPerformance` | exe 导出表 | 半官方 | 否 |
| 4 | `WGL_NV_gpu_affinity` / `WGL_AMD_gpu_association` | WGL 扩展 | 厂商规范 | 否（同厂） |
| 5 | `CreateDCA("\\.\DISPLAYn")` + `SetPixelFormat` 骗 ICD | 未文档化 hack | ❌ | 是 |
| 6 | Hook `GetMonitorInfo` 改主屏判定 | 未文档化 hack | ❌ | 是 |
| 7 | 改 `OpenGLDriverName` + MSOGL 回退（旧 BAT 走这条） | 注册表破坏 | ❌ | 是 |
| 8 | GLOn12 / Mesa 替换 `opengl32.dll` | 兼容层 | 微软/开源 | — |

**认知**：方法 5、6、7 全是未文档化 hack，却被广泛使用——**"undocumented 但有效"在这个领域是常态，不是例外**。本工具箱的方法属于同一类：不动全局、只改一个槽的侧门。

### 2.4 本工具箱实际写的路径与键值（源码 `src/Wbh.Core/Route/IcdApplier.cs`）

| 项 | 值 |
|---|---|
| 路径 | `HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\00N\` |
| 槽位 `N` | 亮机卡（AMD RX580）槽位，**动态解析**：从 `HKLM\SYSTEM\CurrentControlSet\Enum\<实例ID>\Driver` 末段由 `ResolveClassKey` 得出，不写死 |
| 写入键 | `OpenGLVendorName` = `nvoglv64.dll`（把亮机卡的 OpenGL 调用转交 NVIDIA ICD） |
| 类型 | **REG_MULTI_SZ**（两条重复路径，见下方铁律） |
| 配套值 | `OpenGLFlags=3`、`OpenGLVersion=1` |
| 安全措施 | 写前备份原值 → 写后回读校验 → 六道门禁 → **注册后保持**（不在每次启动时重写） |

> ⚠️ **类型铁律**：`OpenGLVendorName` 原厂就是 REG_MULTI_SZ（两条重复路径）。若用 `-Type String` 去写，PowerShell 会用空格把两条路径拼成一个不存在的路径 → `opengl32.dll` 拿它 `LoadLibrary` 时报 **`LoadLibrary failed with error 126 (ERROR_MOD_NOT_FOUND)`**，整机 OpenGL 报废。这是 12-10 踩过的真实事故，已固化进回归测试。**写它必须 `-Type MultiString`。**

### 2.5 唯一变量 A/B 证据 + 事故反证（为什么确定是它起作用）

**【实测】唯一变量对照实验**：让 `OpenGLDriverName` **全程保持 AMD 原值不动**（`atig6pxx.dll`）、全局 `MSOGL` 键**全程不存在**，**唯一变量只有 `OpenGLVendorName`**：

| 把 `OpenGLVendorName` 设为 | `GL_RENDERER`（新建进程读） |
|---|---|
| AMD 原值 `atio6axx.dll` | `AMD Radeon RX 580 2048SP` |
| `nvoglv64.dll` | `Tesla V100-SXM2-16GB/PCIe/SSE2` |

改后达芬奇日志：`Initialized OpenGL 4.5 on device 'NVIDIA Tesla V100'`、`Let There Be CUDA Light!`、三条失败标志全无。因变量（GL 落点）的变化只能归因于这个唯一变量。若 `OpenGLDriverName` 才是唯一开关，这个结果无法解释——它还指着 AMD，GL 却落在 V100。

**【实测】事故反证（独立的第二条证据）**：前面 error 126 事故说明——如果 `opengl32` 根本不读 `OpenGLVendorName`，把它写成什么类型、什么内容都不会触发 `opengl32` 的 `LoadLibrary` 错误。它报错，正说明**它拿这个值去加载 DLL 了**。A/B 对照 + error 126 反证互相独立、互相印证。

**【第三方】2012 年 rush-zone 原帖**（sT0n3r，Win8 Consumer Preview 时代）逐字：

> "whenever an application requests OpenGL access, AMDs atig6pxx.dll kicks in. It then peeks inside `HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-...}\0000` and loads the OpenGL component as specified by **`OpenGLVendorName`** (64-bit)... the 64-bit registry entry is missing completely —— 修复就是写一条 `.reg`：`"OpenGLVendorName"=hex(7):...atio6axx.dll...`，**no need to restart**."

这条 2012 年公开原帖把三件事一次钉死：① **机制**——ICD 加载时确实读 `OpenGLVendorName` 决定加载哪个组件；② **类型**——`hex(7)` 就是 REG_MULTI_SZ、两条重复路径，与我方原厂基线一字不差；③ **免重启**。它填 `atio6axx.dll` 修 AMD，我们填 `nvoglv64.dll` 选 N 卡——**同一个键、同一个动作，只是 DLL 名不同，"修加载失败"和"指定用哪张卡"是同一机制的两面**。

**【第三方】2023 年巴哈姆特帖**（RX6000 OpenGL 多屏闪烁）也描述"向下找到 `OpenGLVendorName` 和 `OpenGLVendorNameWOW`，不须重新开机即可生效"，机制同源。

### 2.6 路径层的六源交叉验证（"路是官方修的"）

有人可能会说："你这个注册表路径是不是自己编的？"——不是。把六个独立来源的路径逐段核对，与我方代码**一字不差**：

| # | 来源 | 证明了什么 |
|---|---|---|
| 1 | 微软 ff568203（一手官方） | 路径模板 `HKLM\...\Control\Class\{Adapter GUID}\0000\` 逐字写死 |
| 2 | Khronos 论坛 2008 / 2010 两帖 | 真实 GUID `{4D36E968-...}` + `\0000` |
| 3 | NVIDIA 开发者论坛 2018 | 同 GUID + `\000N` 在 NVIDIA 官方生态被当查询入口 |
| 4 | Oracle VirtualBox 官方 `AddOGLW8and10x86.reg` | 官方安装包往 `\0000` 写值注册自己的软件 ICD（`VBoxOGL.dll`） |
| 5 | Khronos OpenCL-ICD-Loader PR #20 | 官方项目拿"OpenGL ICD 就这么查"当类比，复制同一路径结构 |
| 6 | select_default_GPU + 巴哈姆特 2023 | 开源大规模使用 + 论坛实测命中 `OpenGLVendorName` |

**结论**：`HKLM\...\Control\Class\{4d36e968-...}\000N\` 是微软一手文档 + 五源旁证的**官方路径**，我们逐字符一致，槽号还是从系统动态解析的（不是写死）——**路是官方修的**。但六条里没有一条描述"把计算卡 ICD 填进亮机卡槽、让 GL 跨卡落到 V100"这个用法；官方写的都是各卡注册自己的 ICD 或读版本号——**在路上做的这个转向是自己的**。

### 2.7 与旧版「手动强行选择调用显卡.bat」（SELECT 显卡）对比

旧 BAT（`H:\DOWN\手动强行选择调用显卡.bat`，源自 nethe-GitHub/select_default_GPU）走的是**官方正门 + 全局改法**，与本工具箱**不同**：

| 对比项 | 旧 BAT（select_default_GPU） | 本工具箱 ICD 方法 |
|---|---|---|
| OpenGL 键 | `OpenGLDriverName` + 全局 `MSOGL\DLL` | 亮机卡槽 `OpenGLVendorName` |
| 作用域 | 全局（删所有卡的 `OpenGLDriverName`，写全局 MSOGL） | 只改一个亮机卡槽，不动全局、不删键 |
| 生效时机 | 首次使用需**重启** | 免重启；注册后保持 |
| 备份 / 回读 | 无（另存 `_OpenGLDriverName` 备份键） | 写前备份到文件 + 写后回读校验 + 六道门禁 |
| DirectX 选卡 | 写 `HKCU\Software\Microsoft\DirectX\UserGpuPreferences` | 不碰 DirectX；靠屏在线状态 + ICD 决定 GL 落点 |

**我们相对旧 BAT 更新了什么**：① 从"全局破坏 + 删所有卡的键"改成"**只动亮机卡一个槽**"（影响面从整机缩到一张卡）；② 从"**必须重启**"改成"**免重启、注册后保持**"；③ 从"无备份"改成"**写前备份文件 + 写后回读校验 + 六道门禁**"；④ 明确并固化了 **REG_MULTI_SZ 类型铁律**（旧 BAT 用 `OpenGLDriverName` REG_SZ，不会踩这个坑；我们这个键踩过，已写进测试）。

**官方路子（旧 BAT）自身有两个硬限制**（select_default_GPU 项目自述）：① 装了 **GLOn12（OpenCL™ and OpenGL® Compatibility Pack）优先级更高，官方路子失效**；② **Intel 核显不支持**。这正是本工具选择单槽 `OpenGLVendorName` 旁路的原因之一。至于"官方路子能不能修 FULL"——机制上它同样是把 GL 指向 N 卡，理论上可行，代价是全局+重启+上述限制，且本机未实测，详见深度阅读文件（§2.6 证据表第 9 条）。

GitHub 上四个同类开源项目（select_default_GPU / gpu-selector / TeslaCMP / GLGpuSelect）**没有一个**用 `OpenGLVendorName`——"没人用"不等于"不生效"，只说明这条路冷门（见 §2.3：这一领域 undocumented hack 本就是常态）。

### 2.8 被证伪的说法 + 可复现实验 + 风险回退

**已证伪（保留以便检索，勿再重复走）**：

- ❌「V100 没有 DisplayPort、GL 只能落 AMD」——12-10 17:00 实测：屏全在 AMD、V100 output=0，GL 照样落 V100。
- ❌「nvoglv64 会拒绝 AMD 的 DC」——12-10 17:00：DC 在 AMD，nvoglv64 照样给出 V100 上下文。
- ❌「GPUDetect 认谁为主 GPU 就决定 GL」——认 V100 为主时 GL 照样落 RX580。
- ⚠️「opengl32 按适配器读 `OpenGLVendorName`」——表述需修正：官方写的是 `OpenGLDriverName`；`OpenGLVendorName` 无官方记载。但本机实测确实由它决定 GL 落点（§2.5）。

**可复现实验（自己验，不靠嘴）**：

```
实验A（只读、无风险）：管理员运行 VddCtl.exe gltest，新进程建 GL 上下文读 GL_RENDERER。
实验B（可逆，需备份）：备份 [0000] 槽 OpenGLVendorName（记 ValueKind=MultiString）
  → gltest（预期 V100）→ 改回原厂 atio6axx.dll（保持 MultiString）→ 新进程 gltest（预期 AMD RX580）
  → 用备份还原 nvoglv64.dll → gltest（预期变回 V100）。全程 OpenGLDriverName 不动、MSOGL 不建。
若第4步变 AMD、第5步变回 V100，唯一变量实验成立。
实验C（勿主动做）：把 OpenGLVendorName 用 -Type String 写数组 → 预期 error 126（12-10 已踩，仅作历史证据）。
```

**风险与回退（诚实面）**：

- 【推断，非实测】`OpenGLVendorName` 是 undocumented 键，微软未承诺稳定；未来 Windows 更新理论上可能改变其行为。截至本版本本机实测稳定。
- **回退路线**：若失效，退回公开项目的官方记载路子——把各槽 `OpenGLDriverName` 改名/删成 `_OpenGLDriverName`、在 `MSOGL\DLL` 写 nvoglv64 路径、重启生效（旧 BAT 就是这条）。代价：全局、要重启、影响所有 OpenGL 程序。

### 2.8b 通用性：这条键不止服务达芬奇，也不止 V100

**核心事实**：我们改的不是达芬奇的配置，而是**显示适配器类键下的 OpenGL 加载信息**。读它的是微软 `opengl32.dll`（经 `D3DKMTQueryAdapterInfo` + `KMTQAITYPE_UMOPENGLINFO`，见 §2.2b），**任何进程调用 OpenGL 都走这条路，没有进程白名单**。因此设上之后，作用范围是**整机所有 OpenGL 程序**，不限于达芬奇；把值换成任何其他厂商的 ICD DLL（如 AMD 的 `atio6axx.dll`），同样适用于那家显卡——**机制与具体程序、具体卡型号无关**。V100 只是本项目的目标场景，不是这条键的适用边界。

**按程序类型分档（哪些能蹭到、哪些完全无关）**：

| 程序类型 | 这条键是否生效 | 说明 |
|---|---|---|
| OpenGL 应用（Blender、Fusion 独立版、OBS 的 GL 路径、MuMu/雷电等模拟器、MATLAB、科研可视化、部分 CAD） | ✅ 生效 | 直接复用，无需改动任何东西；GL 会一并落到你指定的 ICD |
| D3D11 / D3D12 游戏（绝大多数 3A） | ❌ 完全不生效 | 走 D3D 用户模式驱动（UMD），不读这条 OpenGL 键 |
| Vulkan 游戏/应用 | ❌ 不生效 | 走 Vulkan loader 自己的 ICD 机制，与 OpenGL ICD 是两套 |
| 32 位程序 / 老游戏 | ⚠️ 需注意位数 | 64 位进程读 `OpenGLVendorName`；32 位进程在官方架构里对应 `OpenGLDriverNameWow` 一组（§2.2b）。但**本工具箱用的 `OpenGLVendorName` 及其 Wow 对应键均无官方记载**，32 位是否同样吃这条侧门未经本机验证——不要直接照搬"写Wow版就成"的说法 |

> **对游戏场景的准确说法**：只有 **OpenGL 那一支**的游戏/模拟器能蹭到这条键（老 OpenGL 游戏、模拟器、部分独立游戏）；**D3D / Vulkan 游戏一点用都没有**。D3D 选卡是另一套机制——每程序走 `HKCU\Software\Microsoft\DirectX\UserGpuPreferences`（或"设置→系统→显示→图形"给单个 exe 指定高性能），全局走 NVIDIA 控制面板的首选图形处理器，与本键无关。

**四个必须知道的坑**：

1. **类型必须是 REG_MULTI_SZ**（§2.4 铁律）：用 REG_SZ 写会让 `opengl32.dll` 拿拼错的路径去 `LoadLibrary`，报 **error 126**，**整机** OpenGL 报废——不只达芬奇，桌面、浏览器、任何 GL 程序一起挂。正因为作用域是全系统，这个坑的破坏面被放大。
2. **32/64 位分开**：官方架构里 64 位读 `OpenGLDriverName`、32 位读 `OpenGLDriverNameWow` 一组；本文用的 Vendor 侧门无官方 Wow 记载，32 位程序能否通吃**未验证**，别假设。
3. **作用域是全局，不能只给一个程序**：这是它相对旧 BAT 的改进（只动亮机卡一个槽、不删全局键、免重启），但本质仍是"整机 OpenGL 都改道"，**不是 per-app**。想只让某个程序生效，官方路子是 NVIDIA 控制面板 → 管理 3D 设置 → 程序设置 → 指定 OpenGL 渲染 GPU；但 **Tesla 数据中心驱动通常不带 NVCP**，这条路在 V100 上走不通，可行的只剩全局注册表，或往程序目录塞 `opengl32.dll` 代理这类更脏的做法。
4. **TCC vs WDDM**：V100 若处于 **TCC 模式**，D3D/图形栈不可用、GL 也起不来。本方案能跑通的前提是卡在 **WDDM 模式**；换机器或换驱动模式后须重新确认。

**游戏想真跑在 V100 上，还差一步**：即使 GL 落到 V100，画面总要有个地方呈现。**独占全屏 + 无显示输出的卡**需要虚拟显示器（本项目 VDD 那条线），或跨适配器拷贝到亮机卡输出（WDDM 支持，但有额外带宽开销与掉帧）。这也是为什么这套方案对"游戏"的实际价值集中在**无头 / 串流 / 模拟器**场景，而不是替代游戏本。

**想自己验，别先改**：先只读跑一次 GL 上下文读 `GL_RENDERER`（项目自测见 §2.8 实验 A `VddCtl.exe gltest`，或第三方 GPU Caps Viewer / `wglinfo`）：
- 显示 `Tesla V100` → 该程序吃到了这条键；
- 显示 `Radeon RX 580` → 它没走 OpenGL（或走的是 D3D/Vulkan），改键对它没意义；
- 报 **error 126** → 类型写错，立刻还原备份。

**一句话**：路径与键值是**系统级、与具体程序无关的**，任何 OpenGL 程序都能蹭；但游戏里只有 OpenGL 那一支能蹭，D3D/Vulkan 游戏要用完全不同的选卡机制；它的作用域是整机，踩错类型会连带全系统 GL 报废。

### 2.8c 开放邀请：欢迎所有计算卡来用这条键

> **先把话说透**：我们用的 `OpenGLVendorName` **不在 NVIDIA 官方记载的八个键里**（§2.2b）——它不是官方键，是一条同架构下实测撞出来的侧门。我们不藏这一点，反而逐字写清楚：正因为不是官方的，才更该把证据、边界和坑全摊开，让谁都能复核、谁都能用。

**这条键不属于 V100，也不属于达芬奇。** 它位于 Windows 显示适配器类键下，读它的是系统 `opengl32.dll`，与具体哪张卡、哪个程序无关。所以——

- **欢迎所有 NVIDIA 计算卡**：Tesla（V100 / P100 / T4 / A100 / H100 …）、Quadro / RTX 专业卡，以及任何你希望把 OpenGL 调用交给 NVIDIA 驱动的卡。**V100 只是我们踩坑的起点，不是适用边界。**
- **欢迎所有用途**：达芬奇的「假 FULL / 黑预览」只是最初的场景。模拟器（MuMu / 雷电）、老 OpenGL 游戏、Blender / Fusion、MATLAB / 科研可视化、无头串流机——**任何「想让 OpenGL 落到计算卡、而不是亮机卡」的场景**都欢迎来试。
- **欢迎你来验、来报、来改**：键值和路径来自实测，不是玄学。你用不一样的卡、不一样的程序，跑通了或跑崩了，都欢迎开 issue / PR 告诉我们——**每多一张卡的实测，这条侧门的通用性就多一分底气**。

**三条边界照旧，先读再动手**（对每位新用户都一样诚实）：

1. 只有 **OpenGL** 那一支生效；**D3D / Vulkan 游戏不读这条键**，别指望 3A 大作因此变快。
2. 卡必须在 **WDDM 模式**；TCC 下图形栈不可用、GL 起不来。
3. 类型必须是 **REG_MULTI_SZ**，写错会让**整机** OpenGL 报废——本工具箱先备份、可一键恢复，**别手工用 `reg add /t REG_SZ` 去试**。

**一句话：键不是官方的，但门是敞开的。** 所有计算卡、所有 OpenGL 场景，都欢迎来用、来验、来一起把它变扎实。

---

### 2.8e 同类受害软件：判据是「实时 CUDA-GL interop」，不只是达芬奇

> **先立判据，再列名字**：不是「用了 OpenGL + CUDA」就会中招，必须三条同时成立——① 显示/预览走 OpenGL；② 计算走 CUDA；③ **逐帧把 CUDA 结果注册成 GL 纹理显示（实时 interop）**。第三条是分水岭：Blender Cycles 那种「离线渲染出图，存文件」不算；每一帧都要把算出来的纹理交给屏幕才算。

**有实证的同类（按证据强度排）**：

| 软件 / 项目 | 证据 | 判据命中 |
|---|---|---|
| **DaVinci Resolve** | 本机实测 + [niri-wm/niri #3511](https://github.com/niri-wm/niri/issues/3511) 逐字三条日志 | ✅ `cudaErrorUnknown`，教科书级 |
| **moreViz**（科研 / CAVE 立体可视化） | [官方手册原文](https://www.more3d.com/wp-content/uploads/moreViz-Manual-1.pdf)："Transfer of captured OpenGL data between a low-power Intel GPU and a high-power NVIDIA GPU **can cause the moreViz client to show a black screen**"，要求设高性能 GPU 或禁核显 | ✅ 第三方厂商自己承认 |
| **3D Gaussian Splatting · SIBR viewer** | [GitHub issue](https://gitmemories.com/graphdeco-inria/gaussian-splatting/issues/12?page=2)：Intel 做 display + CUDA 在 RTX 2080 → 黑屏，「CUDA context and OpenGL context are not on the same GPU」；把 viewer 设成 2080 后 105fps | ✅ 逐帧实时渲染 |
| **cuda-python 图形互操作测试** | [NVIDIA issue #2985](https://gitmemories.com/NVIDIA/cuda-python/issues/2985)：GL context 在非 N 卡上时 `cuGraphicsGLRegisterImage` 返回 **`CUDA_ERROR_UNKNOWN`** | ✅ 与达芬奇日志同一个错误码 |
| **OptiX SDK 示例 / 多卡 GL 纹理更新程序** | [NVIDIA 开发者论坛](https://forums.developer.nvidia.com/t/exception-caught-when-running-samples-with-two-devices-installed/67903)："Only single CUDA device for GL context supported"；[另一帖](https://forums.developer.nvidia.com/t/update-opengl-texture-on-multi-card-system/347725)：改了 OpenGL rendering GPU 后纹理变黑 | ✅ 双卡 interop 经典翻车 |
| **ALIEN 科学计算可视化** | [部署记录](https://blog.gitcode.com/385826b281dd42357f2ec6314a813b05.html)：「显示输出与 CUDA 计算使用不同 GPU」→ 注册 OpenGL 图像失败 | ✅ 无头计算卡 + 可视化 |

**最权威的机制佐证（NVIDIA 官方）**：[CUDA Developer Guide for Optimus Platforms](https://docs.nvidia.com/cuda/archive/12.2.1/pdf/Optimus_Developer_Guide.pdf) 原文——

> "If a Direct3D or OpenGL graphics context is created before any CUDA API calls or initialized, the Graphics context may be created on the Intel IGP. **The Intel IGP does not allow Graphics interoperability with CUDA running on the NVIDIA GPU.** If the Graphics context is created on the NVIDIA GPU, then everything will work."

这就是「假 FULL」的官方版表述。NVIDIA 给的解法是建 **NVIDIA 控制面板 application profile**：**笔记本 Optimus 有 NVCP 可用（见上一节对比），数据中心卡（V100）通常没有 NVCP，只剩我们这条键补位**（呼应 §2.8b 坑 3）。

**必须划清的边界**：不是所有「双卡黑屏」都算。[Adobe Bridge 双 2080ti + 4090 全屏预览黑屏](https://community.adobe.com/bug-reports-557/fullscreen-preview-just-black-1501512/index2.html)的 bug 报告**没有 interop 日志佐证**，官方回复是「Adobe 应用不同时用多 GPU」，更像驱动/多卡配置问题——**「看着像」不算，有日志逐字匹配才算**（这也是我们对 niri #3511 措辞降级的原因）。

**结论**：真正中招的是一个软件家族——**实时 CUDA-GL interop 类**：影视调色（达芬奇）、科研 / 医学可视化（moreViz、3DGS viewer、ALIEN）、OptiX 示例等「算完立刻画、逐帧交接」的程序。离线渲染、D3D/Vulkan 程序都不在此列。因此 §2.8c 的「欢迎所有 OpenGL 场景」可以更精准地收窄为：**最该欢迎的是这批实时 interop 软件——和达芬奇同病，也同治。**

---

### 2.9 时间线（精确到分，区分实测 / 推断）

| 时间 | 事件 | 性质 |
|---|---|---|
| 12-06 19:07 | 屏离线成功：`gl=cuda=V100 / interopFails=0`，**当时未写 ICD**（路线 A，代价是物理屏黑约 40 秒） | 实测 |
| 12-10 16:37 | 原厂干净基线：`GL_RENDERER=AMD Radeon RX 580`；备份 AMD 槽 `OpenGLVendorName=atio6axx.dll`（REG_MULTI_SZ、两条重复） | 实测 |
| 12-10 17:00 | 改 `OpenGLVendorName→nvoglv64.dll` 后 GL 落 V100、达芬奇跑通（路线 B 诞生：屏在线也能选卡） | 实测 |
| 12-10 某次 | rollback 用错 `-Type String` 触发 error 126 事故（整机 OpenGL 报废） | 实测事故 |
| 12-11 03:15 | ICD 改为"注册后保持"，不再每次启动重写 | 设计决策 |
| 12-11 04:53–05:08 | 全网调研：微软文档逐字计数（0 次命中）、四个 GPU 选择项目 clone、2012/2023 原帖核实 | 实测核对 |
| 12-12 14:55–14:58 | 六源交叉验证路径层，逐字符一致（路是官方的） | 实测核对 |
| 12-14 14:1x | 时序核实：19:07 成功与 ICD 无关，确认路线 A / B 是两条独立机制 | 实测核对 |

**两条路线并存、互不顶替**：路线 A（屏离线）与路线 B（ICD）都能让 GL 落 V100，是先后发现的两种独立办法。12-06 那次成功走的是 A，不是 B；B 是 12-10 才找到的、代价更小的路。本工具箱当前主线是 B。

完整证据档案（含被推翻结论与谁推翻）：源码目录 `辨析-OpenGLVendorName是不是选卡开关-证据链-2026-12-11.md`。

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

## 9. 原理图解（为什么报 FULL，以及现在怎么解决）

> 四张图把 §1、§2 的机制画成图，便于快速理解。注意：这些图讲的是**当前完整认知**——两条路线并存、ICD 是主线。旧的"四条失败路"是历史演进（视频里会讲到），主线结论以本节和 §2 为准。

### 9.1 假 FULL 的根因：算与显握不上手

**先给结论**：这个 FULL 不是显存真满了（16G 显存往往只用 3G），而是达芬奇把另一个失败**错误翻译**成了这句话。

无头计算卡（V100 / Tesla / SXM2）没有 HDMI/DVI，只能算不能画；物理屏挂在显示卡（如 RX580）上。达芬奇播放一帧要走两条流水线——**CUDA 算帧**（解码/调色/降噪）+ **OpenGL 画进预览窗**——两者交接叫 **interop**（底层 `cuGraphicsGLRegisterImage`）。

**铁律：算和显必须是同一张卡，interop 才握手成功。** 工厂（CUDA）在 V100、画师（OpenGL）在 RX580，跨了厂商，Windows 返回 `cudaErrorOperatingSystem`，达芬奇误译成 "GPU memory is full"。于是你看到 FULL、黑屏、停播，显存却没满。

**图1 · 假 FULL 的真实原因**：

![图1 · 假 FULL 的真实原因](video-handoff/diagram-1-fake-full.svg)

> **独立第三方佐证（非本仓库自述）**：[niri-wm/niri #3511](https://github.com/niri-wm/niri/issues/3511) 由无关开发者在 Arch + Wayland + GTX 1650 上独立复现同一假 FULL：`nvidia-smi` 仅占 ~300MiB/4096MiB 却报 "Your GPU memory is full"、预览黑屏；`ResolveDebug.txt` 逐字出现本仓库 §9.4 的三条判据——`OpenGL context is not running on the GPU marked as Main Display GPU`、`Failed to register OpenGL object for CUDA interop: cudaErrorUnknown`、`Packer OpenGL interop failed`。用 `__NV_PRIME_RENDER_OFFLOAD=1` + `__GLX_VENDOR_LIBRARY_NAME=nvidia` 等环境变量把 GL 钉回 N 卡后消失。这从侧面印证：**假 FULL 的根因是 GL/CUDA 落点不一、interop 握手失败，而非显存真的填满**——Windows 计算卡场景与 Linux PRIME 场景只是把 GL 引回算卡的手段不同。[NVIDIA/open-gpu-kernel-modules #1035](https://github.com/NVIDIA/open-gpu-kernel-modules/issues/1035) 亦记录了 590.48 驱动下的同类假 FULL（至今 open、官方未定性）。
>
> **Independent third-party corroboration (not this repo's own claim)**: [niri-wm/niri #3511](https://github.com/niri-wm/niri/issues/3511) reproduced the same fake FULL independently on Arch + Wayland + GTX 1650 — `nvidia-smi` showed only ~300MiB/4096MiB yet Resolve reported "Your GPU memory is full" with a black preview. Its `ResolveDebug.txt` contains verbatim the three criteria from §9.4: `OpenGL context is not running on the GPU marked as Main Display GPU`, `Failed to register OpenGL object for CUDA interop: cudaErrorUnknown`, and `Packer OpenGL interop failed`. Forcing GL back onto the NVIDIA card via `__NV_PRIME_RENDER_OFFLOAD=1` + `__GLX_VENDOR_LIBRARY_NAME=nvidia` made it disappear. This corroborates that **fake FULL stems from GL/CUDA landing on different GPUs and interop failing — not from genuinely full VRAM**; the Windows compute-card case and the Linux PRIME case differ only in how GL is steered back to the card. [NVIDIA/open-gpu-kernel-modules #1035](https://github.com/NVIDIA/open-gpu-kernel-modules/issues/1035) likewise records the same fake FULL on driver 590.48 (still open, no official root cause).

### 9.2 破局：两条独立路线，都能让算与显同卡

决定 GL 落点的，是**启动那一刻 OpenGL 被解析到哪张卡的 ICD**，不在窗口位置（搬窗口已证伪），也不在 GPUDetect 的主 GPU 标记（认 V100 为主时 GL 照样落 RX580）。先后发现两条独立机制：

| 路线 | 发现时间 | 机制 | 代价 / 优点 | 本工具地位 |
|---|---|---|---|---|
| **A · 屏离线** | 12-06 | `DisplaySwitch /external` 让物理屏离线 → 无主显示 GPU → 达芬奇 fallback 到 V100 | 物理屏黑约 40 秒、顺序严格 | 历史路线，视频主角 |
| **B · OpenGL ICD** | 12-10 | 亮机卡槽写 `nvoglv64.dll` → OpenGL 调用转交 NVIDIA ICD → GL 落 V100 | 屏全程在线、免重启、可恢复 | **当前主线** |

**图2 · 两条独立路线**（都能让 GL 落 V100，机制不同、互不顶替）：

![图2 · 两条独立路线](video-handoff/diagram-2-branch.svg)

12-06 19:07 那次成功走的是路线 A（日志 `gl=cuda=V100 / interopFails=0`，当时尚未写 ICD）；路线 B 是 12-10 才找到的、代价更小的另一条路。两者并存，B 不是对 A 的"纠错"，而是更优解。

### 9.3 ICD 路线的机制链（对应 §2）

**图3 · ICD 是怎么把 OpenGL 引到 V100 的**：

![图3 · ICD 选卡机制](video-handoff/diagram-3-timeline.svg)

链路：`应用调 glBegin() → opengl32.dll 转发 → 读注册表亮机卡槽的 OpenGLVendorName=nvoglv64.dll → 加载 NVIDIA ICD → GL 落 V100 与 CUDA 同卡`。三条独立证据确认这个键真的被读：唯一变量 A/B（只改它 GL 落点就变）、error 126 事故（写错类型 opengl32 报模块找不到）、2012/2023 第三方原帖逐字描述同一机制。详见 §2.5。

### 9.4 怎么判断"真的成功了"——别被假 SUCCESS 骗了

**图4 · 真成功判据与常见误判**：

![图4 · 真成功判据](video-handoff/diagram-4-failures.svg)

- **真判据（两条都要）**：达芬奇日志出现 `Initialized OpenGL 4.5 on ... Tesla V100`，且**没有** `OpenGL context is not running on the GPU marked as Main Display GPU` 警告。
- **不可信的自报**：工具箱自报 SUCCESS、`interop was initialized`、"找到主 GPU 了"——这些曾出现但 GL 仍在 AMD（假 GL）。
- **慢启动别误判**：主界面可能 73 秒才起，固化等待若只有 60 秒会误报 MANAGER-TIMEOUT；GL 健康时给 90 秒宽限。
- **成/败分界线**：在启动那一秒、不在播放时。context 一旦建好不再变——路线 A 等第 4 个 context，路线 B 靠 ICD 一开始就对。

### 9.5 文档与素材（video-handoff/）

| 文件 | 内容 |
|---|---|
| [START-HERE.md](video-handoff/START-HERE.md) | 启动卡：阅读顺序、素材路径、别重踩的坑、工具状态 |
| [HANDOFF.md](video-handoff/HANDOFF.md) | 交接状态：任务目标、完成工作、关键决策、未决问题 |
| [VIDEO-CONTENT.md](video-handoff/VIDEO-CONTENT.md) | 内容本体：逐字稿、表达红线、边界问答、日志原文 |
| [SCRIPT-STORYBOARD.md](video-handoff/SCRIPT-STORYBOARD.md) | 深度版逐字稿 + 分镜表（历史路线 A 叙事） |
| [SCRIPT-FINAL-三层反转版.md](video-handoff/SCRIPT-FINAL-三层反转版.md) | 三层反转版定稿候选（视频讲法基于历史路线 A，时序差见 §2.9） |
| [HANDOFF-DELTA-2026-12-13.md](video-handoff/HANDOFF-DELTA-2026-12-13.md) | 交接缺口补全：十处会踩空的地方 + 优先级 |
| [Windows_OpenGL_ICD_选卡完整说明.md](Windows_OpenGL_ICD_选卡完整说明.md) | ★ 深度阅读（中英双语）：官方四步流程、八键全名单、10 条证据清单、GLOn12/Intel 限制与回退 |
| [diagram-1-fake-full.svg](video-handoff/diagram-1-fake-full.svg) | 图1：假 FULL 的真实原因 |
| [diagram-2-branch.svg](video-handoff/diagram-2-branch.svg) | 图2：两条独立路线 A/B |
| [diagram-3-timeline.svg](video-handoff/diagram-3-timeline.svg) | 图3：ICD 选卡机制链 |
| [diagram-4-failures.svg](video-handoff/diagram-4-failures.svg) | 图4：真成功判据与常见误判 |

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

## 2. OpenGL ICD technical disclosure (from official mechanism to local verification)

> This project is open source. This chapter explains **what an OpenGL ICD is / how Microsoft designed it / why a headless card picks the wrong one / what we verified / how it differs from the legacy select-GPU BAT / how to reproduce it**. Every claim is tagged: 【Official】Microsoft docs, 【Third-party】public posts, 【Measured】local A/B tests, 【Inferred】untested. Goal: anyone (or any AI) can search this, understand it, and verify it.
>
> 📖 **Deep read (bilingual CN/EN)**: [Windows OpenGL GPU selection: mechanism, official basis and practice](Windows_OpenGL_ICD_选卡完整说明.md) — the official 4-step loading flow, the full eight-key list (incl. Wow), a key-by-key two-route comparison, a 10-source evidence table, risks and fallback. This chapter is the quick reference; that file is the complete version.

### 2.1 What an ICD is and how OpenGL picks a GPU

**ICD = Installable Client Driver.** On Windows, `opengl32.dll` is only a forwarding shim; the real renderer lives in the GPU vendor's ICD DLL (AMD `atio6axx.dll`/`atig6pxx.dll`, NVIDIA `nvoglv64.dll`).

```
app → opengl32.dll (shim) → read registry: which ICD? → LoadLibrary(that DLL) → real GL driver
```

**Two GPUs means two ICDs.** Loading AMD's ICD draws on the RX580; loading NVIDIA's draws on the V100. "Selecting a GPU" is really **choosing which ICD gets loaded**. That is the root of the fake FULL (§9): CUDA computes on the V100 while OpenGL draws on the RX580, cross-GPU interop fails → Resolve misreports `GPU memory is full`.

### 2.2 Official path and values (Microsoft, verbatim)

- Source: Microsoft, *Loading an OpenGL Installable Client Driver* — <https://learn.microsoft.com/en-us/windows-hardware/drivers/display/loading-an-opengl-installable-client-driver> (doc `ff568203`).
- Verbatim: "To find the name of the OpenGL ICD, `D3DKMTQueryAdapterInfo` searches the registry under `HKLM\System\CurrentControlSet\Control\Class\{Adapter GUID}\0000\`."
- Values: `OpenGLDriverName` (REG_SZ), `OpenGLVersion` (REG_DWORD), `OpenGLFlags` (REG_DWORD), plus `*_Wow` for 32-bit. Display adapter class GUID: `{4D36E968-E325-11CE-BFC1-08002BE10318}`; each GPU gets a slot `\0000`, `\0001`, …
- **Official recommendation**: the driver installer registers its own ICD automatically; do **not** hand-edit the registry; reinstalling the driver is their generic fix.
- **Key fact**: `OpenGLVendorName` appears **0 times** in that document (counted verbatim in zh-cn and en-us). Official docs describe the **per-adapter slot architecture + `OpenGLDriverName` (the front door)**; `OpenGLVendorName` is **undocumented**. We never claimed Microsoft wrote it — we use a side door in the same architecture, found by experiment.

### 2.2b Official four-step loading flow + full eight-key list (incl. Wow)

Microsoft's described flow by which the OpenGL runtime locates and loads an ICD (`D3DKMTQueryAdapterInfo` with `KMTQAITYPE_UMOPENGLINFO`):

1. Call `D3DKMTQueryAdapterInfo` with `KMTQAITYPE_UMOPENGLINFO` in `D3DKMT_QUERYADAPTERINFO.Type` to obtain the ICD's **name / version / flags**;
2. Check the returned ICD **version**;
3. Load the ICD using its **name**;
4. Initialize access to the ICD's **function table**.

The `KMTQUERYADAPTERINFOTYPE` page notes `pPrivateDriverData` points to a `D3DKMT_OPENGLINFO`; non-DirectX apps may call the ICD directly by this name (not recommended).

**The eight keys Microsoft documents under `...\Class\{Adapter GUID}\0000\`** (32-bit Vista display driver example): `UserModeDriverName` (REG_SZ, D3D UMD name), `OpenGLDriverName` (REG_SZ, ICD filename), `OpenGLVersion` (REG_DWORD), `OpenGLFlags` (REG_DWORD: bit0 `0x1` compatibility; bit1 `0x2` skip ICD finish before swapbuffers), plus the Wow counterparts `UserModeDriverNameWow` / `OpenGLDriverNameWow` / `OpenGLVersionWow` / `OpenGLFlagsWow` (for 32-bit drivers on 64-bit Windows).

**These eight are the official full list — `OpenGLVendorName` and `OpenGLVendorNameWow` are not in it.** That is the precise version of §2.2's "0 hits": the official list is a closed set of eight keys; the ninth key we use (VendorName) is outside it.

Khronos forum (NVIDIA's Detlef Roettger): "`opengl32.dll` comes from Microsoft and contains the software OpenGL 1.1 implementation **plus the mechanism to load ICDs**; vendor ICDs ship with drivers, apps link `opengl32.lib` → load `opengl32.dll` → it loads the GPU vendor's ICD at runtime." In short: **opengl32.dll is the shim; the vendor ICD DLL does the real work** — the official source of the §2.1 flow.

### 2.3 Eight public ways to pick the OpenGL GPU (literature survey)

Windows has **no official OpenGL GPU-selection API**. Every method works around it:

| # | Method | Layer | Official? | Cross-vendor? |
|---|---|---|---|---|
| 1 | NVIDIA control panel "preferred GPU / OpenGL renderer" | driver panel | ✅ | no |
| 2 | Windows Settings → Graphics → High performance | D3D12 scheduling | ✅ | basically no for OpenGL |
| 3 | Export `NvOptimusEnablement` / `AmdPowerXpressRequestHighPerformance` | exe exports | semi | no |
| 4 | `WGL_NV_gpu_affinity` / `WGL_AMD_gpu_association` | WGL extensions | vendor | no |
| 5 | `CreateDCA("\\.\DISPLAYn")` + `SetPixelFormat` to fool the ICD | undocumented hack | ❌ | yes |
| 6 | Hook `GetMonitorInfo` to alter primary-display detection | undocumented hack | ❌ | yes |
| 7 | Rewrite `OpenGLDriverName` + MSOGL fallback (legacy BAT) | registry hack | ❌ | yes |
| 8 | GLOn12 / Mesa replacing `opengl32.dll` | compatibility layer | MS/open | — |

**Takeaway**: methods 5–7 are undocumented hacks in wide use — "undocumented but works" is normal here, not an exception. Our method is the same class: one slot only, no global change.

### 2.4 What this toolbox writes (`src/Wbh.Core/Route/IcdApplier.cs`)

| Item | Value |
|---|---|
| Path | `HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\00N\` |
| Slot `N` | Display card (AMD RX580) slot, **dynamically resolved** from `HKLM\...\Enum\<instance>\Driver` (not hardcoded) |
| Key written | `OpenGLVendorName` = `nvoglv64.dll` (routes the display card's OpenGL to NVIDIA's ICD) |
| Type | **REG_MULTI_SZ** (two duplicate paths, see the rule below) |
| Companion values | `OpenGLFlags=3`, `OpenGLVersion=1` |
| Safety | backup before write → read-back verification → six gates → **kept after registration** |

> ⚠️ **Type rule**: `OpenGLVendorName` is REG_MULTI_SZ at stock (two duplicate paths). Writing it with `-Type String` makes PowerShell join the two paths with a space into a nonexistent name → `opengl32.dll` calls `LoadLibrary` → **`LoadLibrary failed with error 126 (ERROR_MOD_NOT_FOUND)`**, OpenGL broken system-wide. A real 12-10 incident, now locked into regression tests. **Always use `-Type MultiString`.**

### 2.5 Single-variable A/B + incident counter-evidence

**【Measured】A/B**: `OpenGLDriverName` kept at its AMD original (`atig6pxx.dll`) throughout, global `MSOGL` absent throughout, **only `OpenGLVendorName` varies**:

| `OpenGLVendorName` set to | `GL_RENDERER` (fresh process) |
|---|---|
| AMD original `atio6axx.dll` | `AMD Radeon RX 580 2048SP` |
| `nvoglv64.dll` | `Tesla V100-SXM2-16GB/PCIe/SSE2` |

After the change Resolve logs `Initialized OpenGL 4.5 on device 'NVIDIA Tesla V100'`, `Let There Be CUDA Light!`, no failure flags. Since `OpenGLDriverName` still points at AMD yet GL lands on V100, it cannot be the sole switch.

**【Measured】incident counter-evidence**: if `opengl32` did not read `OpenGLVendorName` at all, writing it with the wrong type could not trigger `opengl32`'s `LoadLibrary` error. That it errored proves **`opengl32` loads a DLL from this value**. A/B and error 126 corroborate independently.

**【Third-party】2012 rush-zone post** (sT0n3r, Win8 CP), verbatim:

> "whenever an application requests OpenGL access, AMDs atig6pxx.dll kicks in. It then peeks inside `HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-...}\0000` and loads the OpenGL component as specified by **`OpenGLVendorName`** (64-bit)... the 64-bit registry entry is missing completely — fix by writing a `.reg`: `"OpenGLVendorName"=hex(7):...atio6axx.dll...`, **no need to restart**."

This nails three things: ① **mechanism** — the ICD loader reads this key to pick a component; ② **type** — `hex(7)` = REG_MULTI_SZ, two duplicate paths, matching our stock baseline; ③ **no reboot**. It fills `atio6axx.dll` to fix AMD; we fill `nvoglv64.dll` to select NVIDIA — same key, same action, different DLL. A 2023 Bahamut post describes the same mechanism for RX6000 multi-monitor flicker.

### 2.6 Six-source cross-check of the path ("the road is Microsoft's")

Six independent sources confirm the path character-for-character, so it is not invented:

| # | Source | Proves |
|---|---|---|
| 1 | Microsoft ff568203 (official) | path template `HKLM\...\Control\Class\{Adapter GUID}\0000\` verbatim |
| 2 | Khronos forums 2008 / 2010 | real GUID `{4D36E968-...}` + `\0000` |
| 3 | NVIDIA developer forum 2018 | same GUID + `\000N` used as a query entry |
| 4 | Oracle VirtualBox `AddOGLW8and10x86.reg` | official installer writes its software ICD into `\0000` (`VBoxOGL.dll`) |
| 5 | Khronos OpenCL-ICD-Loader PR #20 | official project uses "OpenGL ICD is detected this way" as the analogy |
| 6 | select_default_GPU + Bahamut 2023 | wide open-source use + forum test hitting `OpenGLVendorName` |

**Conclusion**: `HKLM\...\Control\Class\{4d36e968-...}\000N\` is an **official path**, we match it character-for-character and resolve the slot dynamically — **the road was built by Microsoft**. But none of the six describes "putting the compute card's ICD into the display card's slot to land GL cross-GPU on V100" — **the turn on that road is ours**.

### 2.7 vs the legacy `手动强行选择调用显卡.bat` (select-GPU BAT)

| Item | Legacy BAT (select_default_GPU) | This toolbox |
|---|---|---|
| OpenGL key | `OpenGLDriverName` + global `MSOGL\DLL` | display-card slot `OpenGLVendorName` |
| Scope | global (renames/removes all cards' `OpenGLDriverName`, writes global MSOGL) | one display-card slot only |
| Effect | requires **reboot** on first use | no reboot; kept after registration |
| Backup / read-back | none (saves a `_OpenGLDriverName` copy) | file backup + read-back verification + six gates |
| DirectX selection | writes `HKCU\...\DirectX\UserGpuPreferences` | untouched; GL landing set by screen state + ICD |

**The official route has two hard limits** (per the select_default_GPU project): ① if **GLOn12 (OpenCL™ and OpenGL® Compatibility Pack)** is installed it takes priority and the official route fails; ② **Intel integrated GPUs are unsupported**. These are part of why this toolbox uses the single-slot `OpenGLVendorName` side door. Whether the official route can fix FULL: mechanically it also points GL at the NVIDIA card so it should work in principle, but it costs global changes + reboot + the limits above, and has not been measured on this machine — see evidence item 9 in the deep-read file.

**What we changed vs the old BAT**: ① global breakage → **one slot**; ② **reboot required** → **no reboot, persistent**; ③ no backup → **backup file + read-back + six gates**; ④ codified the **REG_MULTI_SZ type rule** (the old BAT uses REG_SZ `OpenGLDriverName`, so it never hit this pitfall; ours did and now tests for it). Four similar projects (select_default_GPU / gpu-selector / TeslaCMP / GLGpuSelect) use none of them `OpenGLVendorName` — "nobody uses it" ≠ "it doesn't work".

### 2.8 Falsified claims + reproducible experiments + fallback

**Falsified (kept for search)**: "V100 has no DP so GL must land on AMD" ❌ (12-10 17:00: screens all on AMD, GL still V100); "nvoglv64 rejects AMD's DC" ❌; "GPUDetect's primary flag decides GL" ❌ (GL landed on RX580 even when V100 was marked primary). A wording fix: official docs write `OpenGLDriverName`; `OpenGLVendorName` is undocumented — but our A/B shows it decides GL here.

**Reproduce it**: (A) admin `VddCtl.exe gltest` reads `GL_RENDERER` (read-only). (B) back up the slot's `OpenGLVendorName` (note `ValueKind=MultiString`) → gltest (V100) → set stock `atio6axx.dll` (keep MultiString) → fresh gltest (AMD RX580) → restore `nvoglv64.dll` → gltest (V100), with `OpenGLDriverName` and MSOGL untouched. (C) writing it with `-Type String` → error 126 (12-10 incident; do not repeat).

**Risk & fallback**【Inferred, not measured】: `OpenGLVendorName` is undocumented; a future Windows update could change its behavior — stable on this machine as of this version. Fallback if it fails: the documented route the old BAT uses — rename/remove each slot's `OpenGLDriverName` to `_OpenGLDriverName`, put nvoglv64's path in `MSOGL\DLL`, reboot. Cost: global, reboot required, affects all OpenGL apps.

### 2.8b Generality: not just DaVinci, not just V100

**Core fact**: what we change is not a DaVinci setting but the **OpenGL loading information under the display-adapter class key**. It is read by Microsoft's `opengl32.dll` (via `D3DKMTQueryAdapterInfo` + `KMTQAITYPE_UMOPENGLINFO`, §2.2b); **every process calling OpenGL goes through this path — there is no per-process whitelist**. So once set, the scope is **every OpenGL program on the machine**, not just DaVinci. Swap the value to any other vendor's ICD DLL (e.g. AMD's `atio6axx.dll`) and it applies to that vendor's cards too — **the mechanism is independent of the specific program and card model**. V100 is this project's target, not the key's boundary.

| Program type | Does this key apply? | Notes |
|---|---|---|
| OpenGL apps (Blender, standalone Fusion, OBS GL paths, MuMu/LDPlayer emulators, MATLAB, scientific viz, some CAD) | ✅ Yes | Reuse as-is; GL lands on the chosen ICD too |
| D3D11 / D3D12 games (most AAA) | ❌ No | Go through the D3D UMD, never read this OpenGL key |
| Vulkan games/apps | ❌ No | Go through the Vulkan loader's own ICD — a separate mechanism |
| 32-bit programs / old games | ⚠️ Watch bitness | 64-bit reads `OpenGLVendorName`; in the official layout 32-bit maps to the `OpenGLDriverNameWow` group (§2.2b). **Our `OpenGLVendorName` and its Wow counterpart are undocumented**, and 32-bit support for this side door is **unverified** — don't assume "just write the Wow key" works |

> **Precise statement for games**: only the **OpenGL branch** of games/emulators benefits (old OpenGL games, emulators, some indie titles); **D3D / Vulkan games get nothing**. D3D GPU selection is a separate mechanism — per-app via `HKCU\Software\Microsoft\DirectX\UserGpuPreferences` (or Settings → System → Display → Graphics → assign high performance to an exe), globally via NVIDIA Control Panel's preferred graphics processor. None of that touches this key.

**Four traps**:
1. **Type must be REG_MULTI_SZ** (§2.4): writing REG_SZ makes `opengl32.dll` `LoadLibrary` a mangled path → **error 126**, and **all** OpenGL on the machine dies — desktop, browsers, every GL app. The system-wide scope amplifies this trap.
2. **32/64 split**: official layout has 64-bit `OpenGLDriverName` / 32-bit `OpenGLDriverNameWow`; the Vendor side door has no documented Wow key, so 32-bit coverage is **unverified** — don't assume.
3. **Global, not per-app**: better than the old BAT (one display-card slot, no global delete, no reboot), but still "all OpenGL on the machine rerouted", **not per-app**. For per-app, the official route is NVIDIA Control Panel → Manage 3D Settings → Program Settings → OpenGL rendering GPU; but **Tesla datacenter drivers usually ship without NVCP**, so on V100 that route is unavailable — left with the global registry or a dirtier `opengl32.dll` proxy dropped into the program folder.
4. **TCC vs WDDM**: a V100 in **TCC mode** has no D3D/graphics stack and GL won't start. This whole scheme assumes **WDDM mode**; re-confirm after switching machines or driver modes.

**Games need one more step**: even with GL on the V100, frames must be presented somewhere. **Exclusive fullscreen on a card with no display output** needs a virtual display (the VDD line of this project) or cross-adapter copy to the display card (WDDM supports it, with extra bandwidth and dropped frames). That's why the practical value for games is in **headless / streaming / emulator** scenarios, not as a gaming-laptop replacement.

**Verify before changing**: first read-only — create a GL context and read `GL_RENDERER` (project self-test §2.8 experiment A `VddCtl.exe gltest`, or GPU Caps Viewer / `wglinfo`):
- shows `Tesla V100` → the program picked up this key;
- shows `Radeon RX 580` → it isn't using OpenGL (or uses D3D/Vulkan), the key is irrelevant to it;
- **error 126** → wrong type; restore the backup immediately.

**In one line**: the path/value is **system-wide and program-agnostic** — any OpenGL app can use it; but among games only the OpenGL branch benefits, D3D/Vulkan need a totally different mechanism, and its scope is the whole machine, so a wrong type kills GL system-wide.

### 2.8c Open invitation: all compute cards welcome

> **Plain first**: the `OpenGLVendorName` key we use **is not among NVIDIA's documented eight keys** (§2.2b) — it is not an official key, but a side door found by experiment inside the same architecture. We don't hide that; we spell it out. Precisely because it is undocumented, the evidence, boundaries and traps are all laid open so anyone can verify it and anyone can use it.

**This key belongs neither to the V100 nor to DaVinci.** It lives under the Windows display-adapter class key and is read by the system `opengl32.dll` — independent of the specific card or program. So:

- **All NVIDIA compute cards are welcome**: Tesla (V100 / P100 / T4 / A100 / H100 …), Quadro / RTX professional cards, and any card whose OpenGL calls you want routed to the NVIDIA driver. **The V100 is where we fell in, not a boundary.**
- **All use cases are welcome**: DaVinci's "fake FULL / black preview" was only the starting point. Emulators (MuMu / LDPlayer), older OpenGL games, Blender / Fusion, MATLAB / scientific visualization, headless streaming boxes — **any scenario where you want OpenGL to land on the compute card instead of the display card**.
- **Come verify, report, improve**: the value and path came from measurement, not magic. Different card, different program — if it works or breaks, open an issue / PR and tell us. **Every extra card tested adds weight to how far this side door generalizes.**

**The same three boundaries apply — read before you touch anything** (equally honest for every newcomer):

1. Only the **OpenGL** branch benefits; **D3D / Vulkan games never read this key** — don't expect AAA titles to get faster.
2. The card must be in **WDDM mode**; under TCC the graphics stack is unavailable and GL won't start.
3. The type must be **REG_MULTI_SZ** — a wrong type kills **system-wide** OpenGL. This toolbox backs up first and restores in one click, so **don't hand-test with `reg add /t REG_SZ`**.

**In one line: the key isn't official, but the door is open.** All compute cards, all OpenGL scenarios — come use it, verify it, help make it solid.

---

### 2.8e Fellow victims: the criterion is "real-time CUDA-GL interop", not just DaVinci

> **Criterion first, names second**: merely "using OpenGL + CUDA" is not enough — three conditions must hold at once: ① display/preview runs on OpenGL; ② compute runs on CUDA; ③ **CUDA results are registered as GL textures for display frame by frame (real-time interop)**. Condition ③ is the dividing line: Blender Cycles ("render offline, save a file") does **not** count; handing computed textures to the screen every frame does.

**Documented cases (by evidence strength)**:

| Software / project | Evidence | Criterion |
|---|---|---|
| **DaVinci Resolve** | Measured here + [niri-wm/niri #3511](https://github.com/niri-wm/niri/issues/3511) with three verbatim log lines | ✅ `cudaErrorUnknown`, textbook case |
| **moreViz** (scientific / CAVE stereo visualization) | [Official manual](https://www.more3d.com/wp-content/uploads/moreViz-Manual-1.pdf): "Transfer of captured OpenGL data between a low-power Intel GPU and a high-power NVIDIA GPU **can cause the moreViz client to show a black screen**"; recommends high-performance GPU or disabling the iGPU | ✅ a vendor admitting it themselves |
| **3D Gaussian Splatting · SIBR viewer** | [GitHub issue](https://gitmemories.com/graphdeco-inria/gaussian-splatting/issues/12?page=2): Intel display + CUDA on RTX 2080 → black; "CUDA context and OpenGL context are not on the same GPU"; 105 fps after setting the viewer to the 2080 | ✅ real-time frame-by-frame |
| **cuda-python graphics interop tests** | [NVIDIA issue #2985](https://gitmemories.com/NVIDIA/cuda-python/issues/2985): with a non-NVIDIA GL context, `cuGraphicsGLRegisterImage` returns **`CUDA_ERROR_UNKNOWN`** | ✅ same error code as Resolve |
| **OptiX SDK samples / multi-card GL texture program** | [NVIDIA developer forum](https://forums.developer.nvidia.com/t/exception-caught-when-running-samples-with-two-devices-installed/67903): "Only single CUDA device for GL context supported"; [another thread](https://forums.developer.nvidia.com/t/update-opengl-texture-on-multi-card-system/347725): texture goes black after changing the OpenGL rendering GPU | ✅ classic dual-GPU interop failure |
| **ALIEN scientific visualization** | [Deployment notes](https://blog.gitcode.com/385826b281dd42357f2ec6314a813b05.html): display output and CUDA compute on different GPUs → OpenGL image registration fails | ✅ headless compute card + visualization |

**Most authoritative mechanism evidence (NVIDIA official)**: [CUDA Developer Guide for Optimus Platforms](https://docs.nvidia.com/cuda/archive/12.2.1/pdf/Optimus_Developer_Guide.pdf) —

> "If a Direct3D or OpenGL graphics context is created before any CUDA API calls are used or initialized, the Graphics context may be created on the Intel IGP. **The Intel IGP does not allow Graphics interoperability with CUDA running on the NVIDIA GPU.** If the Graphics context is created on the NVIDIA GPU, then everything will work."

That is the official version of "fake FULL". NVIDIA's fix is an **NVIDIA Control Panel application profile**: **Optimus laptops have NVCP (see previous section), datacenter cards (V100) usually do not — leaving only our key to fill the gap** (cf. §2.8b trap 3).

**A boundary that must stay sharp**: not every "dual-GPU black screen" belongs here. The [Adobe Bridge black fullscreen preview with dual 2080ti + 4090](https://community.adobe.com/bug-reports-557/fullscreen-preview-just-black-1501512/index2.html) report has **no interop log evidence**, and the official reply was that Adobe apps don't use more than one GPU — more like a driver/multi-GPU config issue. **"Looks similar" doesn't count; verbatim log matching does** (the same reason we toned down the #3511 wording).

**Conclusion**: the real victims form one software family — **real-time CUDA-GL interop apps**: color grading (DaVinci), scientific/medical visualization (moreViz, 3DGS viewer, ALIEN), OptiX samples — anything that "computes then immediately draws, handing off every frame". Offline renderers and D3D/Vulkan programs are out. So §2.8c's "all OpenGL scenarios welcome" can be sharpened to: **the ones most worth welcoming are these real-time interop apps — same disease as DaVinci, same cure.**

---

### 2.9 Timeline (to the minute; measured vs inferred)

| Time | Event | Kind |
|---|---|---|
| 12-06 19:07 | Screen-offline success `gl=cuda=V100 / interopFails=0`, **no ICD written yet** (route A, physical screen black ~40 s) | measured |
| 12-10 16:37 | Stock baseline `GL_RENDERER=AMD Radeon RX 580`; backup AMD slot `OpenGLVendorName=atio6axx.dll` (REG_MULTI_SZ, 2 duplicates) | measured |
| 12-10 17:00 | Set `OpenGLVendorName→nvoglv64.dll` → GL on V100, Resolve runs (route B: select GPU with screen online) | measured |
| 12-10 (later) | rollback with wrong `-Type String` → error 126 incident | measured |
| 12-11 03:15 | ICD changed to "keep after registration" | design decision |
| 12-11 04:53–05:08 | survey: verbatim doc count (0 hits), four GPU-select projects cloned, 2012/2023 posts verified | measured |
| 12-12 14:55–14:58 | six-source path cross-check, character-for-character (road is official) | measured |
| 12-14 14:1x | timeline verification: 19:07 unrelated to ICD; routes A/B are two independent mechanisms | measured |

**Two routes coexist** — A (screen offline) and B (ICD) both land GL on V100; B was found later and is cheaper. The 12-06 win used A, not B. The toolbox's main line today is B.

Full evidence archive (including falsified claims): `辨析-OpenGLVendorName是不是选卡开关-证据链-2026-12-11.md`.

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

### 7.1 Why FULL happens, in diagrams

- **Fake FULL root cause** — CUDA computes on the V100, OpenGL draws on the RX580; cross-GPU interop fails (`cudaErrorOperatingSystem`) and Resolve misreports "GPU memory is full". [Diagram 1](video-handoff/diagram-1-fake-full.svg)
> **Independent third-party corroboration**: [niri-wm/niri #3511](https://github.com/niri-wm/niri/issues/3511) independently reproduced the same fake FULL (Arch + Wayland + GTX 1650): `nvidia-smi` showed ~300MiB/4096MiB yet Resolve reported "Your GPU memory is full" with a black preview, and `ResolveDebug.txt` contained verbatim the three criteria in §7.1/§9.4 — `OpenGL context is not running on the GPU marked as Main Display GPU`, `Failed to register OpenGL object for CUDA interop: cudaErrorUnknown`, `Packer OpenGL interop failed`. Forcing GL back onto the NVIDIA GPU with `__NV_PRIME_RENDER_OFFLOAD=1` + `__GLX_VENDOR_LIBRARY_NAME=nvidia` resolved it — confirming the GL/CUDA interop root cause rather than real VRAM exhaustion. See also [NVIDIA/open-gpu-kernel-modules #1035](https://github.com/NVIDIA/open-gpu-kernel-modules/issues/1035).
- **Two independent routes** — A (screen offline, 12-06) and B (OpenGL ICD, 12-10) both land GL on V100; B is now the main line and keeps the screen online. [Diagram 2](video-handoff/diagram-2-branch.svg)
- **How ICD selects the GPU** — app → `opengl32.dll` → registry slot `OpenGLVendorName=nvoglv64.dll` → NVIDIA ICD → GL on V100. [Diagram 3](video-handoff/diagram-3-timeline.svg)
- **Real success criteria** — trust only Resolve's log (`Initialized OpenGL ... Tesla V100` + no Main-Display-GPU warning), not the toolbox's self-reported SUCCESS. [Diagram 4](video-handoff/diagram-4-failures.svg)

The Chinese §7–§9 has the full FAQ, clean-machine checklist and asset table. The video/storyboard describes the **historical** 12-06 screen-offline route; the current tool's main line is the **ICD route** (§2).

## 8. CLI

The CLI only prints Core results. Full commands in **[CLI_COMMAND_GUIDE-new.md](CLI_COMMAND_GUIDE-new.md)** (display-cache commands in §11a).

## 9. Credits

- **Fork track**: Zako VDD — [qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd); Foundation Sunshine — [qiin2333/Sunshine-Foundation](https://github.com/qiin2333/Sunshine-Foundation)
- **Official track**: MTT VDD — [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver); upstream Sunshine — [LizardByte/Sunshine](https://github.com/LizardByte/Sunshine)
- ICD corroboration: 2012 rush-zone post, 2023 Bahamut post
- Author and community: 水芙的达芬奇 (Bilibili), [difaandailisi/new-net8-davinci-nvidia-compute-toolbox](https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox)

## 10. License

MIT — see [LICENSE](LICENSE).
