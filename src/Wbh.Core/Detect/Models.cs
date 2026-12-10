namespace Wbh.Core.Detect;

/// <summary>NVIDIA 卡。IsCompute 等价旧脚本 Get-ComputeGpu 的同名属性。</summary>
public sealed class GpuInfo
{
    public string Name { get; set; } = "";
    public string InstanceId { get; set; } = "";
    public bool IsCompute { get; set; }
    public string DriverVersion { get; set; } = "";
    public string DriverDate { get; set; } = "";
    public string Status { get; set; } = "";
    public uint Problem { get; set; }
    public bool Enabled => Problem == 0;
    public string NameSource { get; set; } = "";
    /// <summary>NVIDIA 驱动模式 WDDM / TCC / 未知（nvidia-smi -q 实测，不靠 GDI 反推）。</summary>
    public string DriverMode { get; set; } = "";
    /// <summary>是否支持 TCC（注册表 TCCSupported）。</summary>
    public bool TccSupported { get; set; }
    /// <summary>是否有 VGA 输出口（注册表 VgaCompatible）。</summary>
    public bool VgaCompatible { get; set; }
    public string DriverModeSource { get; set; } = "";
}

public sealed class DisplayGpuInfo
{
    public string Name { get; set; } = "";
    public string DriverVersion { get; set; } = "";
    public string InstanceId { get; set; } = "";
    public string NameSource { get; set; } = "";
    /// <summary>设备状态（WMI Status / ConfigManagerErrorCode），供实体显卡精细操作只读检测用。</summary>
    public string Status { get; set; } = "";
    public uint Problem { get; set; }
    public bool Enabled => Problem == 0;
}

/// <summary>
/// 适配器级 OpenGL ICD 只读快照（2026-12-11 用户要求主页环境检测显示）。
/// ICD 写在显示适配器的 class 槽位（000N），opengl32 按适配器读取；这里只如实呈现，不改。
/// </summary>
public sealed class IcdEntry
{
    public string Name { get; set; } = "";
    public string ClassKey { get; set; } = "";
    public string IcdPath { get; set; } = "";
    public bool IcdExists { get; set; }
    /// <summary>ICD 是否指向 NVIDIA 驱动（nvoglv64.dll）。达芬奇要的就是这个。</summary>
    public bool PointsToNvidia => !string.IsNullOrEmpty(IcdPath)
        && IcdPath.Contains("nvoglv64", StringComparison.OrdinalIgnoreCase);
    /// <summary>是否为空（该槽位没写 ICD）。</summary>
    public bool IsEmpty => string.IsNullOrEmpty(IcdPath);
}

public sealed class VirtualDeviceInfo
{
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string DriverVersion { get; set; } = "";
    public string InstanceId { get; set; } = "";
    public string Status { get; set; } = "";
    public uint Problem { get; set; }
    public bool Enabled => Problem == 0;
    /// <summary>是否为微软基础显示适配器（非本方案的 VDD，需明确标注避免误认）。</summary>
    public bool IsMicrosoftBasic { get; set; }
    /// <summary>设备性质标注：MTT / Zako / MicrosoftBasic / ThirdParty / Unknown。</summary>
    public string Role { get; set; } = "";
}

public sealed class Resolution
{
    public string Adapter { get; set; } = "";
    public uint Width { get; set; }
    public uint Height { get; set; }
    public uint Refresh { get; set; }
}

/// <summary>
/// Sunshine / 串流现状：主界面「环境状态」直接显示的五项。
/// 判据来自 DisplaySafety（已有）与 sunshine_state.json（配对客户端），
/// 黑屏耗时来自 LaunchTiming 实测固化值。全部只读。
/// </summary>
public sealed class SunshineSnapshot
{
    /// <summary>Sunshine 进程是否在运行。</summary>
    public bool Running { get; set; }
    /// <summary>是否正在串流（日志尾部会话事件判定，不是只看进程）。</summary>
    public bool Streaming { get; set; }
    public string StreamingReason { get; set; } = "";
    public string StreamingClient { get; set; } = "";
    /// <summary>已配对客户端（有 cert 的 named_devices）。</summary>
    public List<string> PairedClients { get; set; } = new();
    /// <summary>实测黑屏耗时（秒），null=尚无实测。</summary>
    public double? BlackSeconds { get; set; }
    public string TimingSource { get; set; } = "";

    /// <summary>
    /// 串流现场快照（2026-12-08 新增，供通用模式恢复串流参数用）。
    /// 来自 /api/runtime/sessions，必须在停流前抓取；无会话时全为默认零值。
    /// </summary>
    public bool SessionInfoRead { get; set; }
    public int SessionWidth { get; set; }
    public int SessionHeight { get; set; }
    public int SessionFps { get; set; }
    public long SessionBitrate { get; set; }
    public string SessionCodec { get; set; } = "";
    public string SessionClient { get; set; } = "";
    /// <summary>
    /// 本次串流是否走虚拟屏（use_vdd=true=Zako 虚拟屏；false=物理屏抓屏）。
    /// 2026-12-09 新增：仅用于主页提示"正在用物理屏串流"，不改变 CanTouchZako 安全门。
    /// </summary>
    public bool SessionUseVdd { get; set; }

    /// <summary>
    /// OpenGL 落点（2026-12-09）：与 DetectReport.GlContext 同源同判据，
    /// 让主页状态卡不必再单独跑一次 Status() 就有 GL 行。
    /// </summary>
    public bool GlHasRecord { get; set; }
    public bool GlOnCompute { get; set; }
    public string GlHuman { get; set; } = "达芬奇未运行 / 无记录";
    public string GlDevice { get; set; } = "";
    public string GlMeasuredAt { get; set; } = "";

    /// <summary>
    /// 当前会话实时快照（2026-12-09）：与上面的历史落点区分开。
    /// 手动启动的达芬奇照样给数据，但 Reliability=observe-only，前端必须标注。
    /// </summary>
    public ResolveHealthInfo Health { get; set; } = new();
}

/// <summary>
/// 达芬奇 OpenGL 落点快照（只读）。判据是唯一实现 DetectCore.JudgeGl，
/// 数据来自 LaunchTiming 实测固化值（每次启动都记，成功/失败都记）。
/// 两处环境检测（主页状态 + 检测中心概览）共用这一份，不各自读日志。
/// </summary>
public sealed class GlContextInfo
{
    /// <summary>是否有实测记录。</summary>
    public bool HasRecord { get; set; }
    /// <summary>日志解析出的设备名（如 NVIDIA Corporation Tesla V100.../PCIe/SSE2）。</summary>
    public string Device { get; set; } = "";
    /// <summary>是否落在算卡上。</summary>
    public bool OnCompute { get; set; }
    /// <summary>人话结论（绿✓/红⚠）。</summary>
    public string Human { get; set; } = "";
    /// <summary>这条记录的启动时间。</summary>
    public string MeasuredAt { get; set; } = "";
}

/// <summary>
/// 达芬奇当前会话的实时健康快照（2026-12-09）。与 GlContextInfo 的区别：
/// GlContextInfo 是"上次工具箱启动的历史固化值"，这个是"此刻日志里最后一段会话的现场"，
/// 并带启动归属（本工具箱 / 手动启动仅供观察）。判据唯一实现 ResolveHealthCore.Snapshot。
/// </summary>
public sealed class ResolveHealthInfo
{
    public bool ProcessRunning { get; set; }
    public int[] Pids { get; set; } = Array.Empty<int>();
    /// <summary>当前 Resolve 进程是否由本工具箱启动（zako/mtt PID flag 匹配）。</summary>
    public bool StartedByToolbox { get; set; }
    /// <summary>trusted-toolbox / observe-only —— 前端据此决定文案可信度。</summary>
    public string Reliability { get; set; } = "";
    public string OwnershipEvidence { get; set; } = "";
    /// <summary>是否用 BMD_BUILD_UUID 成功切出本次会话。false=退回尾部原文，不可信。</summary>
    public bool SessionAnchorFound { get; set; }
    /// <summary>本次会话起点时间（日志时间戳）。</summary>
    public string SessionStart { get; set; } = "";
    public string LogLastWrite { get; set; } = "";
    public string ObservedAt { get; set; } = "";

    public bool HasGl { get; set; }
    public string GlDevice { get; set; } = "";
    public bool GlOnCompute { get; set; }
    public string GlHuman { get; set; } = "";

    /// <summary>本次会话内是否出现统一 FULL 错误标记。</summary>
    public bool FullError { get; set; }
    /// <summary>命中的错误行（最多 3 条，含时间戳），供日志依据展示。</summary>
    public List<string> FullEvidence { get; set; } = new();
    public bool ProjectManagerReady { get; set; }

    /// <summary>综合人话结论，含可信度标注。</summary>
    public string Human { get; set; } = "达芬奇未运行 —— 没有可判定的会话";
}

/// <summary>
/// 达芬奇 Studio 订阅激活状态（两级判据，照搬 Rust 版 license.rs / 用户规范）。
/// 强判：127.0.0.1:1144 脚本 API 端口（仅 Studio + External scripting=Local 才监听）。
/// 弱判：Resolve_License.txt / 加密狗服务与驱动 / Resolve.exe ProductName。
/// </summary>
public sealed class LicenseInfo
{
    public string Edition { get; set; } = "";       // Studio / Free / Unknown
    public string Level { get; set; } = "";         // strong / weak / none
    public bool StudioConfirmed { get; set; }
    public bool Detected { get; set; }
    public string Evidence { get; set; } = "";      // script_api / license_file+usb_dongle / ...
    public string Note { get; set; } = "";
    public bool LicenseFile { get; set; }
    public string LicenseFilePath { get; set; } = "";
    public bool UsbDongle { get; set; }
    public bool ResolveRunning { get; set; }
    public bool ScriptApiOpen { get; set; }
    public string ProductName { get; set; } = "";
    /// <summary>多显卡 Startup 门禁提示（多卡且 Studio 未实锤时非空）。</summary>
    public string MultiGpuGate { get; set; } = "";
}

public sealed class TopologyInfo
{
    public bool Ready { get; set; }
    public List<string> ComputeGpus { get; set; } = new();
    public List<string> DisplayGpus { get; set; } = new();
    public List<string> Reasons { get; set; } = new();
}

/// <summary>
/// 第三方远程串流栈（网易 UU / 荣耀智慧互联）的只读检测。
/// 2026-12-08 用户要求四类：安装 / 进程 / 驱动启用 / 创建虚拟屏窗口。
/// 本次只实现前三类（驱动启用+安装+进程）；出屏（monitor）判据待荣耀实测后再补——
/// 荣耀走 IddCx（INDIRECTDSP），出屏时是否进 GDI 活动列表尚无证据，不猜。
/// </summary>
public sealed class RemoteStackInfo
{
    /// <summary>UU / Honor。</summary>
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>是否检测到安装（注册表卸载项或安装目录）。</summary>
    public bool Installed { get; set; }
    public string InstallEvidence { get; set; } = "";
    /// <summary>是否有相关进程在跑（列表为空=没跑）。</summary>
    public List<string> Processes { get; set; } = new();
    public bool ProcessRunning => Processes.Count > 0;
    /// <summary>虚拟屏驱动是否已安装并启用（Enable-OK）。</summary>
    public bool DriverEnabled { get; set; }
    public string DriverEvidence { get; set; } = "";
    /// <summary>判定说明/限制（如"出屏判据未实测"）。</summary>
    public string Note { get; set; } = "";
}

/// <summary>vdd_settings.xml 的读取结果。</summary>
public sealed class VddConfig
{
    public string Path { get; set; } = "";
    public string Count { get; set; } = "";
    public string FriendlyName { get; set; } = "";
}

/// <summary>
/// 完整检测报告。字段名对齐 detect.ps1 的 $report，
/// 便于 compare 脚本把四项结论逐项比对。
/// </summary>
public sealed class DetectReport
{
    public List<string> Resolve { get; set; } = new();
    public List<GpuInfo> ComputeGpu { get; set; } = new();
    public List<DisplayGpuInfo> DisplayGpus { get; set; } = new();
    /// <summary>适配器级 OpenGL ICD 只读快照（主页与检测中心共用这一份）。</summary>
    public List<IcdEntry> Icd { get; set; } = new();
    public TopologyInfo Topology { get; set; } = new();
    public Resolution? PhysRes { get; set; }
    public List<VirtualDeviceInfo> VirtualDevs { get; set; } = new();
    /// <summary>第三方远程串流栈检测（UU / 荣耀），只读。</summary>
    public List<RemoteStackInfo> RemoteStacks { get; set; } = new();
    public VddConfig? MttConfig { get; set; }
    public VddConfig? ZakoConfig { get; set; }
    public string? Python { get; set; }
    public bool IsAdmin { get; set; }
    /// <summary>达芬奇订阅激活状态（两级判据）。</summary>
    public LicenseInfo License { get; set; } = new();
    /// <summary>达芬奇 OpenGL 落点（上次工具箱启动的历史固化值 + 唯一判据 JudgeGl）。</summary>
    public GlContextInfo GlContext { get; set; } = new();
    /// <summary>达芬奇当前会话实时健康快照（2026-12-09，含启动归属标注）。</summary>
    public ResolveHealthInfo Health { get; set; } = new();

    /// <summary>总判定，等价 $report.Verdict。</summary>
    public string Verdict { get; set; } = "";
    public string VerdictText { get; set; } = "";
    /// <summary>NONE / MTT-ONLY / ZAKO-ONLY / BOTH</summary>
    public string InstallCombo { get; set; } = "";
    /// <summary>缺什么，顺序与 detect.ps1 的 Warn 一致。</summary>
    public List<string> Missing { get; set; } = new();
}
