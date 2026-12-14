# Windows 上把 OpenGL 指定到某张显卡：机制、官方依据与实操

> 本文分三部分：
> 1. **官方机制与路径**（微软官方文档逐字核对）
> 2. **官方键值全名单**（含 Wow 版本）
> 3. **实操方案**：官方路子（`OpenGLDriverName` + `MSOGL`）与 undocumented 旁路（`OpenGLVendorName`）对照
>
> 核心结论先给出：**路径层、机制层与微软官方文档完全一致；值名层分叉——官方名单是 `OpenGLDriverName`，`OpenGLVendorName` 不在官方名单内，属 undocumented 用法，靠本机实测。**
> 补充：第四部分后附「官方接口里同一个东西的四个名字」——把 `OpenGLDriverName` / `D3DKMT_OPENGLINFO` / `UmdOpenGlIcdFileName` / `KMTQAITYPE_UMOPENGLINFO` 连同微软逐字引文钉死，回答"你那个键值在官方叫啥"。

---

## 第一部分 · 官方机制与路径（微软一手文档）

### 1.1 加载流程（四步）

微软《加载 OpenGL 可安装客户端驱动程序》原文所述，OpenGL 运行时确定并加载 ICD 的步骤：

1. 调用 `D3DKMTQueryAdapterInfo` 函数，在 `D3DKMT_QUERYADAPTERINFO` 结构的 `Type` 成员中设置 `KMTQAITYPE_UMOPENGLINFO` 值，以此确定与 OpenGL ICD 关联的**名称、版本和标志**；
2. 检查返回的 OpenGL ICD **版本号**，验证其版本；
3. 使用 OpenGL ICD 的**名称**加载该 ICD；
4. 初始化对 OpenGL ICD **函数的访问权**（函数表）。

`KMTQUERYADAPTERINFOTYPE` 枚举页对 `KMTQAITYPE_UMOPENGLINFO` 的官方说明：`pPrivateDriverData` 指向一个 `D3DKMT_OPENGLINFO` 结构，其中包含 OpenGL ICD 的信息；非 DirectX 应用可用此名称直接调用 OpenGL ICD（但不推荐这样用）。

### 1.2 注册表查找位置（逐字原文）

> 若要找出 OpenGL ICD 的名称，`D3DKMTQueryAdapterInfo` 会在下列项中搜寻登录档：
> **`HKLM\System\CurrentControlSet\Control\Class\{Adapter GUID}\0000\`**
> 此机码也包含 Microsoft Direct3D 使用者模式显示驱动程序的名称。

要点：

- 路径骨架：`HKLM` → `System` → `CurrentControlSet` → `Control` → `Class` → `{Adapter GUID}` → `0000`
- `0000` 是**显示适配器的实例子键**，不同机器 / 不同卡可能是 `0001`、`0003` 等
- 把 `{Adapter GUID}` 换成显示适配器类 GUID 即真实路径：`{4d36e968-e325-11ce-bfc1-08002be10318}`
- "此机码也包含 D3D 用户模式显示驱动程序的名称"——即 **per-adapter 槽位架构**的官方原话：同一 `0000` 子键既放 OpenGL ICD 信息，也放 D3D UMD 信息

### 1.3 机制原理（社区权威解读）

Khronos 论坛中 NVIDIA 的 Detlef Roettger 的讲法：

> opengl32.dll 与 opengl32.lib 来自 Microsoft……该 DLL 包含 Microsoft 的软件 OpenGL 1.1 实现，**以及加载"可安装客户端驱动（ICD）"的机制**；这些厂商专用 ICD 随显卡驱动一起安装，为你的 GPU 实现更新的 OpenGL 版本。应用链接 Microsoft 的 opengl32.lib，它加载 opengl32.dll，opengl32.dll 再在运行时加载 GPU 厂商的 ICD。

一句话概括：**`opengl32.dll` 是微软的转发层，真正干活的 OpenGL 实现在厂商 ICD DLL 里（`nvoglv64.dll` / `nvoglv32.dll` / `atio6axx.dll` / `atioglxx.dll` / `ig75icd64.dll` 等）。改注册表让 opengl32.dll 指向某张卡的 ICD，就等于把 OpenGL 指定到那张卡。**

---

## 第二部分 · 官方键值全名单

微软在 `...\Class\{Adapter GUID}\0000\` 下记载的条目（32 位 Windows Vista 显示驱动）：

| 条目 | 类型 | 官方说明 |
|---|---|---|
| `UserModeDriverName` | REG_SZ | Direct3D 用户模式显示驱动程序的名称（无论是否支持 OpenGL ICD，D3D 呈现都需要） |
| `OpenGLDriverName` | REG_SZ | **OpenGL ICD 的名称**。例如 ICD 为 `Mydriver.dll`，则此项值为 `Mydriver.dll` |
| `OpenGLVersion` | REG_DWORD | OpenGL 运行时用于验证 ICD 版本的版本号 |
| `OpenGLFlags` | REG_DWORD | 标志位掩码。bit0（0x1）= 兼容性；bit1（0x2）= 调用 ICD 交换缓冲区函数前不调用其 finish |

64 位 Windows 上 32 位显示驱动的对应版本（Wow）：

| 条目 | 类型 |
|---|---|
| `UserModeDriverNameWow` | REG_SZ |
| `OpenGLDriverNameWow` | REG_SZ |
| `OpenGLVersionWow` | REG_DWORD |
| `OpenGLFlagsWow` | REG_DWORD |

**这八个键就是官方全名单。名单里没有 `OpenGLVendorName`，也没有 `OpenGLVendorNameWow`。**

---

## 第三部分 · 实操方案（两条路子对照）

### 3.1 官方路子：`OpenGLDriverName` + `MSOGL`

- 位置：各显卡槽 `...\Class\{4d36e968-...}\0000` / `0001`…，以及全局回退键 `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\OpenGLDrivers\MSOGL`
- 做法：备份 / 删除各卡的 `OpenGLDriverName`，只把目标 N 卡槽的值保留指向 `nvoglv64.dll`；同时写 `MSOGL\DLL`、`MSOGL\Flags=3`、`MSOGL\Version=2`
- 代表实现：`select_default_GPU`（开源）
- 代价（该项目官方自述）：需管理员权限；**首次使用需重启**；**GLOn12（OpenCL™ and OpenGL® Compatibility Pack）优先级更高，装了它本方法失效**；Intel 核显不支持
- 优点：走官方文档记载的键，有背书

### 3.2 undocumented 旁路：`OpenGLVendorName`

- 位置：仅目标亮机卡的单个实例子键
  ```
  HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000
  ```
- 键值：
  ```
  "OpenGLVendorName" = ...\nvoglv64.dll    类型：REG_MULTI_SZ (hex(7))
  "OpenGLFlags"      = dword:00000003       类型：REG_DWORD
  "OpenGLVersion"    = dword:00000001       类型：REG_DWORD
  ```
- 作用：让 opengl32.dll 加载器把 OpenGL 上下文路由到目标 N 卡（如 V100 计算卡），即使画面最终仍由亮机卡输出——算的地方和显示的地方可以不是同一张卡
- 特点：**只动一个槽、不建全局键、不重启、可逆、单槽生效**
- 证据性质：**微软官方文档无记载（undocumented）**；公开实例仅 2012 年 Rush-Zone 论坛帖（修 Win8 error 126）、2023 年巴哈姆特论坛帖（修 AMD 多屏 OpenGL 闪烁，注明"不须重新开机"）两条；其余靠本机唯一变量 A/B 实测
- ⚠️ 类型必须是 REG_MULTI_SZ，写错类型会触发 error 126，导致整机 OpenGL 失效

### 3.3 三者对照

| 注册表键 | 官方路子 | 旁路（VendorName） |
|---|---|---|
| `OpenGLVendorName` | 不使用 | ✅ 修改，指向 nvoglv64.dll |
| `OpenGLDriverName` | ✅ 删除/备份后指向 N 卡 | 不修改，保持原值 |
| `MSOGL`（全局键） | ✅ 创建并修改，全局生效 | 不创建，保持不存在 |
| 作用范围 | 全系统，需重启 | 仅单槽，可逆，不重启 |
| 官方文档支持 | ✅ 有记载 | ❌ 无记载（undocumented） |

---

## 第四部分 · 口径校准（关键：官方到底有没有"这套"）

一句话钉死：

> **路径层、机制层：与微软官方文档完全一致，逐字可查。**
> `HKLM\System\CurrentControlSet\Control\Class\{Adapter GUID}\0000\` 是微软原文写死的 opengl32.dll 查 ICD 的位置，"按显卡实例槽放 ICD 信息、opengl32.dll 按槽加载"也是官方机制。
>
> **值名层：分叉。**
> 官方同页列的是 `OpenGLDriverName`（REG_SZ）等八键；`OpenGLVendorName`（REG_MULTI_SZ）不在官方名单内，是"同一扇门上的另一把钥匙"——门是官方的，钥匙齿形不是官方发的。

- ✅ 能说：路径同源、机制同源、效果同归，官方逐字背书
- ❌ 不能说：`OpenGLVendorName` 是官方键（它不是）
- ✅ 准确说法：**官方机制覆盖路径层，官方键名不覆盖值名层；值名层靠本机实测 + 两条社区实例**

---

## 第四部分补充 · 官方接口里同一个东西的四个名字（你那个键值在官方叫啥）

前面说"值名层分叉"是散着的一句话。这一节把它钉死：**"这张卡的 OpenGL 厨师叫啥名"这件事，官方在不同层用四个不同名字描述它。**

| 层级 | 官方名字 | 官方逐字描述 | 出处 |
|---|---|---|---|
| 注册表值名 | `OpenGLDriverName` | "The name of the OpenGL ICD. For example, if the OpenGL ICD is Mydriver.dll, the value of this entry is Mydriver.dll."（REG_SZ） | 微软《Loading an OpenGL Installable Client Driver》ff568203 |
| 查询结果结构 | `D3DKMT_OPENGLINFO` | "The D3DKMT_OPENGLINFO structure describes OpenGL installable client driver (ICD) information." | Microsoft Learn《D3DKMT_OPENGLINFO structure》(d3dkmthk.h) |
| 结构体字段 | `UmdOpenGlIcdFileName[MAX_PATH]` | "An array of wide characters that contains the file name of the OpenGL ICD." | 同上 |
| 查询常量 | `KMTQAITYPE_UMOPENGLINFO` | "pPrivateDriverData points to a D3DKMT_OPENGLINFO structure that contains information about the OpenGL ICD. Non-DirectX applications can use this name to call the OpenGL ICD directly, although such usage is not recommended." | Microsoft Learn《KMTQUERYADAPTERINFOTYPE enumeration》 |

官方结构体原文（逐字）：

```cpp
typedef struct _D3DKMT_OPENGLINFO {
        WCHAR UmdOpenGlIcdFileName[MAX_PATH];
  [out] ULONG Version;
  [in]  ULONG Flags;
} D3DKMT_OPENGLINFO;
```
（`Version` 官方描述 "The version of the OpenGL ICD."；要求：Windows Vista 起，头文件 d3dkmthk.h）

> ⚠️ **纠错**：有说法称结构体里的 `Flags` 是"当前未使用"——**这不是微软原文**。Microsoft Learn 的 D3DKMT_OPENGLINFO 页在 `[in] Flags` 后**没有给出任何描述**，直接跳到 Requirements 段。"未使用"是把"页面没写"脑补成了"无用"。`OpenGLFlags` 的位含义实际写在注册表那一页：bit0 `0x1`=兼容性、bit1 `0x2`=调用 ICD 交换缓冲区函数前不调其 finish（见本文件第二部分）。两者同名但不是同一层，勿混。

### 那 `OpenGLVendorName` 到底算什么——一句话钉死

- **它扮演的角色，在官方接口里就是 `UmdOpenGlIcdFileName`**（对应注册表官方值 `OpenGLDriverName`）——即"OpenGL ICD 的文件名"。
- **它用的名字 `OpenGLVendorName`，在微软官方文档、官方结构体、官方查询常量里一次都没出现**。
- 换句话说：**东西是同一样东西（一个 ICD 的 DLL 路径），官方是打算从 `OpenGLDriverName` 这个格子读到它，我们是从 `OpenGLVendorName` 这个格子喂给它的。角色是官方角色，格子不是官方格子。**

餐厅比喻版（讲给别人听不用背术语）：官方说"厨师名字写在『姓名』栏"，你把名字写在了『绰号』栏，接线员居然也照着绰号把人叫来了。门是官方的门，钥匙齿形是自己磨的。

### 官方名字速查（谁追问就甩哪条）

- 注册表值 → MSDN / Learn《加载 OpenGL 可安装客户端驱动程序》（ff568203）
- 结构体与字段 → Microsoft Learn《D3DKMT_OPENGLINFO structure》
- 查询常量 → Microsoft Learn《KMTQUERYADAPTERINFOTYPE enumeration》

---

## 第五部分 · 证据清单（可查来源）

| # | 来源 | 类型 | 路径层 | 值名 |
|---|---|---|---|---|
| 1 | 微软《加载 OpenGL 可安装客户端驱动程序》（MSDN 简/繁/港版、Microsoft Learn） | 一手官方 | ✅ 逐字原文 | `OpenGLDriverName` 等八键 |
| 2 | Microsoft Learn《KMTQUERYADAPTERINFOTYPE enumeration》 | 一手官方 | 机制印证 | `KMTQAITYPE_UMOPENGLINFO` |
| 3 | Khronos 论坛《OpenGL on Windows》（Detlef Roettger） | 官方社区 | 机制解读 | opengl32.dll + ICD |
| 4 | Khronos 论坛《glGetString(GL_DRIVER_VERSION)》2008 | 官方社区 | ✅ 真实 GUID | 读 DriverVersion |
| 5 | Khronos 论坛《Retrieve Video Driver Version》2010 | 官方社区 | ✅ 真实 GUID | 读 DriverVersion |
| 6 | NVIDIA 开发者论坛《Checking driver version》2018 | 官方社区 | ✅ 真实 GUID | 读 DriverVersion |
| 7 | VirtualBox Ticket #12048 附件 `AddOGLW8and10x*.reg` | 官方开源 .reg | ✅ 写入该路径 | `OpenGLDriverName` 等 |
| 8 | Khronos OpenCL-ICD-Loader PR #20 | 官方开源 | ✅ 真实 GUID | `OpenCLDriverName`（类比） |
| 9 | select_default_GPU（开源） | 开源 | ✅ 扫描该路径 | `OpenGLDriverName` + `MSOGL` |
| 10 | Rush-Zone 论坛 2012 / 巴哈姆特论坛 2023 | 社区 | ✅ 该路径 | **`OpenGLVendorName`** |

**结论：路径层全网一致、有微软一手背书；值名 `OpenGLVendorName` 仅第 10 条两条社区实例与你本机实测对得上，无官方背书。**

---

## 第六部分 · 风险与回退

- `OpenGLVendorName` 无官方承诺，Windows 大版本更新 / opengl32 加载逻辑重写 / N 卡驱动改注册表策略，都可能使其失效
- 类型必须 REG_MULTI_SZ，写错 = error 126 = 整机 OpenGL 报废
- `0000` 不一定是目标卡，动手前先核对 `DriverDesc`
- **回退路线写死**：一旦失效，退回官方 `OpenGLDriverName` + `MSOGL`（select_default_GPU 那套）
- 动手前务必导出备份该 `000n` 子键

---

### 30 秒讲给别人听

Windows 里 opengl32.dll 是个转发员，程序要画图时它翻注册表通讯录，决定把 OpenGL 转给哪张卡的驱动。通讯录位置 `Class\{4d36e968-...}\0000`，微软官方文档逐字写着，全网都一样。官方那行通讯录叫 `OpenGLDriverName`，改它要重启、影响全局；还有一行文档没写的 `OpenGLVendorName`，只改一个槽、不重启、能还原——只有 2012、2023 两条社区实例提过，剩下靠本机实测。算的地方和显示的地方可以不是同一张卡，所以画面照旧在原屏输出、不黑屏。它不是官方键，失效了就退回官方那套。

---

*本文档整合自公开资料（微软官方文档、Khronos、NVIDIA、VirtualBox、开源项目、社区论坛）与本机实测，仅供学习与排障参考。注册表操作有风险，动手前务必备份、逐项核对目标槽位。微软官方文档仅记载 `OpenGLDriverName` 等八键，`OpenGLVendorName` 属 undocumented 技巧、无官方背书，请以本机实测为准，并保留官方路子作为回退。*
