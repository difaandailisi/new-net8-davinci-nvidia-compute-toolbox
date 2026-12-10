using System.Management;
using Wbh.Core.Detect;
using Wbh.Core.State;

namespace Wbh.Core.Clean;

/// <summary>
/// 一键全禁 / 恢复所有虚拟显示设备（2026-12-09 用户拍板）。
///
/// 边界（必须说清，别后来人踩坑）：
///   · 禁的是「设备实例」，不是驱动包。本机 pnputil 没有 /disable-driver，
///     真正禁驱动包只剩 /delete-driver（删包、需重启、不可逆），项目约定明令禁止：
///     实测禁虚拟显示驱动会让 HnTrustCircleService 崩溃、系统硬卡死只能强重启。
///   · 设备实例禁用是 WMI 可逆操作：写状态文件后随时能一键恢复，重启也不会卡死。
///   · 绝不杀达芬奇（用户明确要求）。达芬奇若正跑在虚拟屏上，禁屏后可能黑屏，
///     这是用户拍板「照禁、风险自担」的结果，代码不替用户做这个决定。
///   · 覆盖范围：Zako(Root\ZakoVDD) / MTT(Root\MttVDD) / UU(Root\GameViewerIddDriver)
///     / Honor(INDIRECTDSP)。**按硬件 ID 认身份，不按 ROOT\DISPLAY\000N 编号**——
///     编号是枚举顺序，重装驱动/重启/换机器都会变，拿它当身份迟早静默认错屏
///     （2026-12-10 用户提出，同日实测确认旧判据在本机已出错）。
///   · 禁用前把每个设备的实例 ID 写入状态文件，恢复时按记录逐个 Enable。
/// </summary>
public static class VirtualDisplaySwitch
{
    /// <summary>状态文件：记录被本功能禁掉的设备实例，供恢复用。</summary>
    public const string DisabledStateFile = "virtual-disabled.json";

    /// <summary>被禁设备的一条记录。</summary>
    public sealed class DisabledDevice
    {
        public string InstanceId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public string DisabledAt { get; set; } = "";
    }

    /// <summary>判据：实例 ID 是否属于虚拟显示设备（四类全覆盖），不误伤物理卡。</summary>
    public static bool IsVirtualDisplay(string instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return false;
        string id = instanceId.ToUpperInvariant();
        // Zako / MTT：ROOT\DISPLAY 系列；UU：ROOT\DISPLAY\0000；物理卡走 PCI\VEN_，不会命中
        if (id.StartsWith("ROOT\\DISPLAY\\", StringComparison.Ordinal)) return true;
        // Honor / IddCx 虚拟显示
        if (id.Contains("INDIRECTDSP\\VIRTUALDISPLAYDRIVER", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 设备身份（稳定），区别于实例编号（不稳定）。
    ///
    /// 2026-12-10 用户提问："重新安装加载就变序列号，别人的机器会不会出错" —— 已实测确认：
    /// 实例 ID 里的 ROOT\DISPLAY\000N 只是枚举顺序，重装驱动 / 重启都可能变；
    /// 而 HardwareID 是驱动 INF 声明的，跨重装、跨机器都稳定。本机实测：
    ///   ROOT\DISPLAY\0000 → Root\GameViewerIddDriver
    ///   ROOT\DISPLAY\0001 → Root\MttVDD
    ///   ROOT\DISPLAY\0002 → Root\ZakoVDD
    /// </summary>
    public static string IdentityOf(string instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return "";
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\" + instanceId);
            if (k is null) return "";
            if (k.GetValue("HardwareID") is string[] ids && ids.Length > 0 && !string.IsNullOrWhiteSpace(ids[0]))
                return ids[0];
            return k.GetValue("DeviceDesc") as string ?? "";
        }
        catch { return ""; }
    }

    private static readonly List<string> _drift = new();

    /// <summary>
    /// 取走"序号与身份不一致"的记录（取后清空）。只用于打印，不参与任何动作判定。
    /// 用途：编号漂移不再静默 —— 谁的机器上 000N 换了含义，日志里能直接看见。
    /// </summary>
    public static IReadOnlyList<string> TakeDriftNotes()
    {
        var copy = _drift.ToList();
        _drift.Clear();
        return copy;
    }

    private static void Note(string s)
    {
        if (!_drift.Contains(s)) _drift.Add(s);
    }

    /// <summary>按硬件 ID 认身份（权威判据）。GameViewer 与历史 Kind 名 UU 同族，沿用 "UU"。</summary>
    private static string KindByHardwareId(string hardwareId)
    {
        string h = (hardwareId ?? "").ToUpperInvariant();
        if (h.Contains("ZAKOVDD", StringComparison.Ordinal)) return "Zako";
        if (h.Contains("MTTVDD", StringComparison.Ordinal)) return "MTT";
        if (h.Contains("GAMEVIEWER", StringComparison.Ordinal)) return "UU";
        if (h.Contains("INDIRECTDSP", StringComparison.Ordinal)) return "Honor";
        if (h.Contains("VIRTUALDISPLAYDRIVER", StringComparison.Ordinal)) return "Honor";
        return "";
    }

    /// <summary>按实例编号猜身份（旧判据，仅兜底；会记录漂移）。</summary>
    private static string KindBySequence(string upperId)
    {
        if (upperId.EndsWith("\\0000", StringComparison.Ordinal)) return "UU";
        if (upperId.EndsWith("\\0002", StringComparison.Ordinal)) return "Zako";
        if (upperId.StartsWith("ROOT\\DISPLAY\\", StringComparison.Ordinal)) return "MTT";
        return "";
    }

    /// <summary>
    /// 判定设备种类：先读硬件 ID（稳定身份），读不到才退回序号，并把不一致写进漂移记录。
    /// 2026-12-10 之前的实现在本机就已经在错：\0000 被硬判成 UU，实际是 GameViewer，
    /// 一旦 Zako 被重装/重启排到别的号，就会出现"该留的留错、该禁的禁错"且不报错。
    /// </summary>
    private static string KindOf(string instanceId)
    {
        string id = instanceId.ToUpperInvariant();
        string hw = IdentityOf(instanceId);

        string byId = KindByHardwareId(hw);
        if (byId.Length > 0)
        {
            string bySeq = KindBySequence(id);
            if (bySeq.Length > 0 && bySeq != byId)
                Note($"{instanceId}：按序号会判成 {bySeq}，硬件ID({hw})实为 {byId}；已按硬件ID判定");
            return byId;
        }

        string fallback = KindBySequence(id);
        if (fallback.Length > 0)
            Note($"{instanceId}：读不到硬件ID，只能按序号推断 {fallback}（重装后可能失效）");
        return fallback.Length > 0 ? fallback : "Other";
    }

    /// <summary>对外只读入口：给定设备实例，返回种类（Honor/UU/MTT/Zako/Other）。</summary>
    public static string DetectKind(string instanceId) => KindOf(instanceId);

    /// <summary>L 热键切换用：当前是否处于「本功能全禁」状态（状态文件非空）。</summary>
    public static bool IsDisabled => WbhState.Exists(DisabledStateFile);

    /// <summary>只读：某类虚拟屏设备是否存在（Kind 取 KindOf 的返回值，如 Honor/UU/MTT/Zako）。</summary>
    public static bool HasVirtualDisplay(string kind)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID FROM Win32_PnPEntity WHERE ClassGuid='{4d36e968-e325-11ce-bfc1-08002be10318}'");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    string? id = obj["DeviceID"] as string;
                    if (!string.IsNullOrEmpty(id) && IsVirtualDisplay(id) && KindOf(id) == kind) return true;
                }
            }
        }
        catch { /* 读不到就按"没有"处理，只影响提示不影响动作 */ }
        return false;
    }

    /// <summary>
    /// 判据：Zako 是否正在被 Sunshine 的「虚拟屏串流」使用。
    /// 关键：必须用会话的 use_vdd，不能用笼统的"串流中"——Sunshine 物理屏串流时
    /// Zako 根本没在用，那时留着没意义。
    /// 保守策略：读不到会话（令牌失效/Sunshine版本不符/未运行）时返回 true 留 Zako，
    /// 宁可少禁一个，绝不误断正在进行的 Zako 串流（与 DisplaySafety 保守策略一致）。
    /// </summary>
    public static (bool KeepZako, string Reason) ShouldKeepZako()
    {
        StreamSafety safety = DisplaySafety.Check();
        if (!safety.Streaming)
            return (false, "Sunshine 未在串流，Zako 可禁");

        (bool ok, List<Sunshine.SunshineApi.SessionInfo> sessions, string err) =
            Sunshine.SunshineApi.ReadSessionInfo();
        if (!ok)
            return (true, $"Sunshine 串流中但会话读不到（{err}），保守保留 Zako");

        var live = sessions.FirstOrDefault(s =>
            s.State?.Equals("ACTIVE", StringComparison.OrdinalIgnoreCase) == true) ?? sessions.FirstOrDefault();
        if (live is null)
            return (true, "Sunshine 串流中但无会话明细，保守保留 Zako");

        return live.UseVdd
            ? (true, $"Zako 虚拟屏串流中（{live.Width}x{live.Height}@{live.Fps}fps，客户端 {live.ClientName}），保留 Zako")
            : (false, "Sunshine 走物理屏串流（use_vdd=false），Zako 未用于串流，可禁");
    }

    /// <summary>
    /// 一键全禁：枚举所有虚拟显示设备实例，逐个禁用（不杀达芬奇、不动驱动包）。
    /// keepZakoIfStreaming=true 时保留正在被 Sunshine 虚拟屏串流用的 Zako（L 热键用）。
    /// </summary>
    public static CleanResult DisableAll(bool keepZakoIfStreaming = false)
    {
        var result = new CleanResult { Ok = true };
        var records = new List<DisabledDevice>();
        string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        bool keepZako = false;

        if (keepZakoIfStreaming)
        {
            (keepZako, string reason) = ShouldKeepZako();
            result.Steps.Add("Zako 保留判定：" + reason);
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Name FROM Win32_PnPEntity WHERE ClassGuid='{4d36e968-e325-11ce-bfc1-08002be10318}'");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    string? id = obj["DeviceID"] as string;
                    if (string.IsNullOrEmpty(id) || !IsVirtualDisplay(id)) continue;
                    string kind = KindOf(id);
                    string name = obj["Name"] as string ?? "";
                    if (keepZako && kind == "Zako")
                    {
                        result.Steps.Add($"保留 Zako 虚拟屏（串流中使用）：{name}（{id}）");
                        continue;
                    }
                    try
                    {
                        obj.InvokeMethod("Disable", null, null);
                        result.Steps.Add($"已禁用 {kind} 虚拟屏：{name}（{id}）");
                        records.Add(new DisabledDevice
                        {
                            InstanceId = id, Name = name, Kind = kind, DisabledAt = now,
                        });
                    }
                    catch (Exception ex)
                    {
                        result.Ok = false;
                        result.Failures++;
                        result.Steps.Add($"禁用失败 {name}（{id}）：{ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Failures++;
            result.Steps.Add("枚举显示设备失败：" + ex.Message);
        }

        WbhState.WriteJson(DisabledStateFile, records);
        result.Steps.Add(records.Count == 0
            ? "未发现可禁用的虚拟显示设备（可能已全禁，或设备实例不存在）"
            : $"共禁用 {records.Count} 个虚拟屏；已写状态文件，可按恢复热键还原");
        result.Message = result.Ok
            ? $"已禁 {records.Count} 个虚拟屏{(keepZako ? "（保留串流中的 Zako）" : "")}（未杀达芬奇、未动驱动包）"
            : $"禁用完成但有 {result.Failures} 项失败，详见步骤";
        return result;
    }

    /// <summary>
    /// 一键恢复：按状态文件把之前禁用的设备逐个启用。
    /// 不启用「从未被本功能禁过」的设备，避免误开别人的屏。
    /// </summary>
    public static CleanResult RestoreAll()
    {
        var result = new CleanResult { Ok = true };
        List<DisabledDevice>? records = WbhState.ReadJson<List<DisabledDevice>>(DisabledStateFile);
        if (records is null || records.Count == 0)
        {
            result.Message = "没有本功能禁用的虚拟屏记录，无需恢复";
            return result;
        }

        foreach (DisabledDevice d in records)
        {
            try
            {
                result.Steps.Add(DisplayCore.EnableDevice(d.InstanceId));
            }
            catch (Exception ex)
            {
                result.Ok = false;
                result.Failures++;
                result.Steps.Add($"恢复失败 {d.Name}（{d.InstanceId}）：{ex.Message}");
            }
        }
        WbhState.Remove(DisabledStateFile);
        result.Message = result.Ok
            ? $"已恢复 {records.Count} 个虚拟屏"
            : $"恢复完成但有 {result.Failures} 项失败，详见步骤";
        return result;
    }
}
