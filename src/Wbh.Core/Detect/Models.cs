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

    /// <summary>总判定，等价 $report.Verdict。</summary>
    public string Verdict { get; set; } = "";
    public string VerdictText { get; set; } = "";
    /// <summary>NONE / MTT-ONLY / ZAKO-ONLY / BOTH</summary>
    public string InstallCombo { get; set; } = "";
    /// <summary>缺什么，顺序与 detect.ps1 的 Warn 一致。</summary>
    public List<string> Missing { get; set; } = new();
}
