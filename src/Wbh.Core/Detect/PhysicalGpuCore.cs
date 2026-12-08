using System.Management;
using Wbh.Core.Launch;

namespace Wbh.Core.Detect;

/// <summary>
/// 实体显卡（亮机卡 / 算卡）的只读检测与启停。2026-12-08 用户拍板 B 方案。
///
/// 与 DisplayCore 的虚拟屏启停严格隔离：
///   · 本类只操作 PCI\VEN_ 物理显卡设备；
///   · DisplayCore.EnableDevice / RestartDisableOnly 只操作 ROOT\DISPLAY 虚拟屏。
///   两者绝不互相调用——把物理卡 ID 塞进虚拟屏方法会绕过全部安全门。
///
/// 安全门（用户 11:30 拍板）：
///   · 只认 PCI\VEN_，非物理卡直接拒绝；
///   · 必须管理员；
///   · 达芬奇运行中禁止禁用（防播放中途断卡）；
///   · 禁用失败自动回滚启用，不让卡卡在半死不活状态；
///   · 串流中禁用是允许的——2026-12-08 用户明确不同意"串流中禁止"这条门，
///     因 UU/荣耀方案本就是串流中禁用亮机卡。断不断流留给用户实测。
/// </summary>
public static class PhysicalGpuCore
{
    public sealed class GpuOpResult
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = "";
        public List<string> Steps { get; set; } = new();
        public bool BlockedByResolve { get; set; }
    }

    /// <summary>角色：display = 亮机卡（带物理屏）；compute = 算卡（无物理输出）。</summary>
    private const string RoleDisplay = "display";
    private const string RoleCompute = "compute";

    private static bool IsRole(string role) =>
        role.Equals(RoleDisplay, StringComparison.OrdinalIgnoreCase) ||
        role.Equals(RoleCompute, StringComparison.OrdinalIgnoreCase);

    /// <summary>只读检测：复用 DetectCore.Status()，不重写判据。</summary>
    public static GpuOpResult Status(string role)
    {
        var result = new GpuOpResult();
        if (!IsRole(role))
        {
            result.Message = "未知角色：" + role + "（应为 display / compute）";
            return result;
        }

        DetectReport report = DetectCore.Status();
        if (role.Equals(RoleDisplay, StringComparison.OrdinalIgnoreCase))
        {
            var gpus = report.DisplayGpus;
            if (gpus.Count == 0)
            {
                result.Message = "未检测到带物理屏的显示卡（亮机卡）";
                return result;
            }
            result.Ok = true;
            foreach (DisplayGpuInfo g in gpus)
            {
                result.Steps.Add($"亮机卡：{g.Name}");
                result.Steps.Add($"  InstanceId：{g.InstanceId}");
                result.Steps.Add($"  驱动：{g.DriverVersion}（来源：{g.NameSource}）");
                result.Steps.Add($"  当前状态：{GpuStateText(g.Status, g.Problem)}");
            }
            result.Message = $"亮机卡 {gpus.Count} 块（只读检测完成）";
        }
        else
        {
            var gpus = report.ComputeGpu.Where(g => g.IsCompute).ToList();
            if (gpus.Count == 0)
            {
                result.Message = "未检测到无物理输出的算力卡";
                return result;
            }
            result.Ok = true;
            foreach (GpuInfo g in gpus)
            {
                result.Steps.Add($"算卡：{g.Name}");
                result.Steps.Add($"  InstanceId：{g.InstanceId}");
                result.Steps.Add($"  驱动：{g.DriverVersion}（{g.DriverMode}）");
                result.Steps.Add($"  当前状态：{GpuStateText(g.Status, g.Problem)}");
            }
            result.Message = $"算卡 {gpus.Count} 块（只读检测完成）";
        }
        return result;
    }

    private static string GpuStateText(string status, uint problem)
    {
        if (problem != 0) return $"异常/禁用（ConfigManagerErrorCode={problem}）";
        if (string.IsNullOrEmpty(status)) return "未知";
        return status;
    }

    /// <summary>按角色取物理卡的 InstanceId（PCI\VEN_），取不到就明确报错。</summary>
    private static (string Id, string Name, string Err) ResolvePhysical(string role)
    {
        DetectReport report = DetectCore.Status();
        string id, name;
        if (role.Equals(RoleDisplay, StringComparison.OrdinalIgnoreCase))
        {
            // 2026-12-08 11:50 修：即便检测层已过滤虚拟屏，这里再按 PCI\VEN_ 硬筛一次。
            // 防止荣耀 INDIRECTDSP 虚拟屏因名字/ID 变化再次混进 DisplayGpus 被当成亮机卡。
            var g = report.DisplayGpus.FirstOrDefault(x =>
                x.InstanceId.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase));
            id = g?.InstanceId ?? "";
            name = g?.Name ?? "亮机卡";
        }
        else
        {
            var g = report.ComputeGpu.FirstOrDefault(x => x.IsCompute
                && x.InstanceId.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase));
            id = g?.InstanceId ?? "";
            name = g?.Name ?? "算卡";
        }
        if (string.IsNullOrEmpty(id)) return ("", name, "未检测到目标物理卡");
        // 硬门：只认 PCI\VEN_ 物理设备，绝不误伤 ROOT\DISPLAY 虚拟屏。
        if (!id.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase))
            return ("", name, "拒绝：目标设备不是 PCI 物理显卡（" + id + "）");
        return (id, name, "");
    }

    /// <summary>启用目标物理卡。启用是安全方向，不加达芬奇运行门。</summary>
    public static GpuOpResult Enable(string role)
    {
        var result = new GpuOpResult();
        if (!IsRole(role)) { result.Message = "未知角色：" + role; return result; }
        if (!ConfigFinder.IsAdmin()) { result.Message = "需要管理员权限（改设备状态）"; return result; }

        (string id, string name, string err) = ResolvePhysical(role);
        if (!string.IsNullOrEmpty(err)) { result.Message = err; return result; }

        result.Steps.Add($"目标：{name}（{id}）");
        string msg = InvokeOnPhysical(id, "Enable");
        result.Steps.Add(msg);
        // 2026-12-08 13:09 修：InvokeOnPhysical 统一返回中文「已启用/已禁用设备」，
        // 不再拼英文 method 名（"已Enable设备"），与这里及 Disable 的 StartsWith 判断对齐。
        // 之前中英文不匹配 → 启用/禁用实际成功却判失败，禁用还误触发回滚把卡重新启用。
        result.Ok = msg.StartsWith("已启用设备", StringComparison.Ordinal)
                 || msg.StartsWith("已启用", StringComparison.Ordinal);
        result.Message = result.Ok ? $"已启用 {name}" : $"启用 {name} 失败：{msg}";
        return result;
    }

    /// <summary>
    /// 禁用目标物理卡。安全门：达芬奇运行中拒绝；禁用失败自动回滚启用。
    /// 串流中允许（用户 11:30 明确要求），断不断流留给用户实测。
    /// </summary>
    public static GpuOpResult Disable(string role)
    {
        var result = new GpuOpResult();
        if (!IsRole(role)) { result.Message = "未知角色：" + role; return result; }
        if (!ConfigFinder.IsAdmin()) { result.Message = "需要管理员权限（改设备状态）"; return result; }

        LaunchCore.ResolveStateInfo state = LaunchCore.CheckResolveState();
        if (state.State is LaunchCore.ResolveState.Starting or LaunchCore.ResolveState.RunningHealthy)
        {
            result.BlockedByResolve = true;
            result.Message = "达芬奇正在运行，拒绝禁用物理显卡（防止播放中途断卡）。请先关闭达芬奇再操作。";
            return result;
        }

        (string id, string name, string err) = ResolvePhysical(role);
        if (!string.IsNullOrEmpty(err)) { result.Message = err; return result; }

        result.Steps.Add($"目标：{name}（{id}）");
        string msg = InvokeOnPhysical(id, "Disable");
        result.Steps.Add(msg);
        // 2026-12-08 13:09 修：与 Enable 同步，返回值是中文「已禁用设备」。
        result.Ok = msg.StartsWith("已禁用设备", StringComparison.Ordinal)
                 || msg.StartsWith("已禁用", StringComparison.Ordinal);

        if (!result.Ok)
        {
            // 回滚兜底：禁用失败时尝试启用回来，避免卡卡在半禁用状态。
            result.Steps.Add("禁用失败，尝试回滚启用…");
            string rollback = InvokeOnPhysical(id, "Enable");
            result.Steps.Add("回滚：" + rollback);
            result.Message = $"禁用 {name} 失败，已尝试回滚（{rollback}）。原错误：{msg}";
        }
        else
        {
            result.Message = $"已禁用 {name}（物理卡）。注意：屏幕/串流影响请实测确认。";
        }
        return result;
    }

    /// <summary>
    /// WMI 全表遍历 + DeviceID 字符串比对，避开 WQL 里反斜杠"无效查询"。
    /// 与 DisplayCore.InvokeOnDevice 同思路但独立实现——物理卡必须走自己的安全门，
    /// 不复用虚拟屏方法（复用会绕过 PCI\VEN_ 校验等物理卡专属保护）。
    /// </summary>
    private static string InvokeOnPhysical(string instanceId, string method)
    {
        if (string.IsNullOrEmpty(instanceId)) return $"找不到设备实例 ID，跳过 {method}";
        // 2026-12-08 13:09 修：WMI 调用仍用英文 method（Enable/Disable），
        // 但返回给上报层统一中文「已启用设备/已禁用设备」，与 Enable()/Disable() 的
        // StartsWith("已启用"/"已禁用") 判断一致。之前返回「已Enable设备」中英不匹配，
        // 导致实际成功被判失败、禁用还误触发回滚重新启用。
        string doneWord = method.Equals("Enable", StringComparison.OrdinalIgnoreCase) ? "已启用" : "已禁用";
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_PnPEntity");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    string? id = obj["DeviceID"] as string;
                    if (!string.Equals(id, instanceId, StringComparison.OrdinalIgnoreCase)) continue;
                    obj.InvokeMethod(method, null, null);
                    return $"{doneWord}设备 {instanceId}";
                }
            }
            return $"WMI 找不到设备 {instanceId}";
        }
        catch (Exception ex)
        {
            return $"{doneWord}设备失败：{ex.Message}";
        }
    }
}
