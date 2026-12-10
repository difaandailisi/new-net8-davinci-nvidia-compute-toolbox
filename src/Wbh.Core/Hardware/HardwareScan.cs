using System.Management;
using System.Runtime.InteropServices;

namespace Wbh.Core.Hardware;

/// <summary>SetupAPI 枚举到的显示适配器（含无接口的算卡）。</summary>
public sealed record SetupAdapter(
    string Name,
    string FriendlyName,
    string InstanceId,
    string DriverVersion,
    string Manufacturer);

/// <summary>GDI 视图里的一个活动显示输出。</summary>
public sealed record ActiveOutput(
    string DeviceName,
    string DeviceString,
    string DeviceId,
    uint Width,
    uint Height,
    uint Refresh);

/// <summary>
/// 一块在线屏（GDI 视角），带坐标与主屏标记。
/// 2026-12-10 新增：之前只有 DescribeScreens() 的字符串版本，判据拿不到"谁是主屏"，
/// 现在结构化出来，DescribeScreens 只负责格式化（一处实现，两个用途）。
/// </summary>
public sealed record ScreenInfo(
    string DeviceName,
    string DeviceString,
    string DeviceId,
    int Width,
    int Height,
    uint Refresh,
    int PositionX,
    int PositionY,
    bool IsPrimary);

/// <summary>WMI 辅助信息，只补状态与问题码，不参与拓扑判据。</summary>
public sealed record WmiDeviceInfo(string Name, string PnpDeviceId, uint Problem, string Status);

/// <summary>
/// 硬件取数：SetupAPI 认卡 + GDI 判出屏 + WMI 仅补状态。
/// 全部只读，不改系统状态。
/// </summary>
public static class HardwareScan
{
    /// <summary>
    /// 虚拟适配器名称特征。逐字照搬 common.ps1 的 $VirtualAdapterPattern。
    /// PowerShell -match 是正则，这里各段都是字面词，逐段 contains 即可等价。
    /// </summary>
    public const string VirtualAdapterPattern =
        "Virtual|VDD|Zako|IddCx|Mike|GameViewer|ToDesk|Sunlogin|AnyDesk|RustDesk|Honor|Miracast|Mirror";

    /// <summary>
    /// 在线屏清单（带坐标与主屏标记），只读。
    ///
    /// 2026-12-10 为什么要它：旧版成功那次与新版失败那次，达芬奇 GPUDetect 输出逐字相同
    /// （V100=Main Display GPU、1 个 monitor 1920x1080 挂 V100、CUDA、Manual GPU 空），
    /// 唯一差别只是 GL 落点。原来日志只记屏名+分辨率，缺「坐标」和「谁是主屏」，
    /// 无法判断 /external 之后桌面原点 (0,0) 到底归谁 —— 而 GL 大概率跟 (0,0) 所属输出走。
    /// 一处实现：LaunchCore 的切屏快照与 tools/dev/VddCtl screens 共用。
    /// </summary>
    public static string DescribeScreens()
    {
        var screens = EnumerateScreens();
        if (screens.Count == 0) return "0 块（一块都没枚举到）";

        var parts = new List<string>();
        foreach (ScreenInfo s in screens)
        {
            parts.Add(s.DeviceString + "｜" + s.DeviceName + "｜" +
                      s.Width + "x" + s.Height + "@" + s.Refresh +
                      "｜坐标(" + s.PositionX + "," + s.PositionY + ")" +
                      (s.IsPrimary ? "｜★主屏" : ""));
        }
        return parts.Count + " 块：" + string.Join("；", parts);
    }

    /// <summary>在线屏结构化清单（只读）。判据用它，别再自己拼 EnumDisplayDevices。</summary>
    public static List<ScreenInfo> EnumerateScreens()
    {
        var list = new List<ScreenInfo>();
        uint i = 0;
        while (true)
        {
            var dd = new NativeHardware.DISPLAY_DEVICEW
            {
                cb = (uint)Marshal.SizeOf<NativeHardware.DISPLAY_DEVICEW>(),
            };
            if (!NativeHardware.EnumDisplayDevices(null, i, ref dd, 0)) break;
            i++;
            if ((dd.StateFlags & NativeHardware.DisplayDeviceActive) == 0) continue;

            var dm = new NativeHardware.DEVMODEW
            {
                dmDeviceName = "",
                dmFormName = "",
                dmSize = (short)Marshal.SizeOf<NativeHardware.DEVMODEW>(),
            };
            if (!NativeHardware.EnumDisplaySettingsEx(
                    dd.DeviceName, NativeHardware.EnumCurrentSettings, ref dm, 0)) continue;

            list.Add(new ScreenInfo(
                dd.DeviceName,
                dd.DeviceString,
                dd.DeviceID,
                (int)dm.dmPelsWidth,
                (int)dm.dmPelsHeight,
                (uint)Math.Max(0, dm.dmDisplayFrequency),
                (int)dm.dmPositionX,
                (int)dm.dmPositionY,
                (dd.StateFlags & 0x00000004) != 0));   // DISPLAY_DEVICE_PRIMARY_DEVICE
        }
        return list;
    }

    /// <summary>
    /// 屏幕上是否有物理输出（非虚拟名）在线。清理前必须问一句：
    /// 2026-12-10 教训 —— 物理屏还没回来就禁用虚拟设备，桌面会变成 0 块屏，
    /// 用户点不了、看不见，只能重启电脑。
    /// </summary>
    public static bool HasPhysicalOutput() =>
        EnumerateScreens().Any(s => s.Width > 0 && s.Height > 0 && !IsVirtualName(s.DeviceString));

    public static bool IsVirtualName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return VirtualAdapterPattern.Split('|')
            .Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>枚举显示类设备（DIGCF_PRESENT），含 TCC / 无输出口的算卡。</summary>
    public static List<SetupAdapter> EnumerateDisplayAdapters()
    {
        var result = new List<SetupAdapter>();
        Guid guid = NativeHardware.DisplayClassGuid;

        IntPtr set = NativeHardware.SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x2);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return result;

        try
        {
            uint index = 0;
            while (true)
            {
                var dev = new NativeHardware.SP_DEVINFO_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<NativeHardware.SP_DEVINFO_DATA>(),
                };

                if (!NativeHardware.SetupDiEnumDeviceInfo(set, index, ref dev)) break;
                index++;

                string friendly = NativeHardware.ReadProp(set, ref dev, NativeHardware.FriendlyName);
                // DeviceDesc 通常是完整型号（NVIDIA Tesla V100-SXM2-16GB），FriendlyName 常是泛化 "NVIDIA"
                string desc = NativeHardware.ReadProp(set, ref dev, NativeHardware.DeviceDesc);
                string instanceId = NativeHardware.ReadProp(set, ref dev, NativeHardware.InstanceId);
                string driverVersion = NativeHardware.ReadProp(set, ref dev, NativeHardware.DriverVersion);
                string manufacturer = NativeHardware.ReadProp(set, ref dev, NativeHardware.Manufacturer);

                string name = !string.IsNullOrEmpty(desc)
                    ? desc
                    : !string.IsNullOrEmpty(friendly)
                        ? friendly
                        : RegistryDriverDesc(instanceId);

                if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(instanceId)) continue;

                result.Add(new SetupAdapter(name, friendly, instanceId, driverVersion, manufacturer));
            }
        }
        finally
        {
            NativeHardware.SetupDiDestroyDeviceInfoList(set);
        }

        return result;
    }

    /// <summary>
    /// 型号补全第三级：HKLM\SYSTEM\CurrentControlSet\Control\Class\{display-guid}\000N\DriverDesc，
    /// 用 MatchingDeviceId（VEN+DEV+SUBSYS）匹配。注册表原生读，零 reg.exe 文本胶水。
    /// </summary>
    public static string RegistryDriverDesc(string instanceId)
    {
        string hw = HardwareKey(instanceId);
        if (string.IsNullOrEmpty(hw)) return "";
        hw = hw.ToLowerInvariant();

        const string path = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
        if (root is null) return "";

        foreach (string subName in root.GetSubKeyNames())
        {
            if (!subName.All(char.IsAsciiDigit)) continue;
            using var sub = root.OpenSubKey(subName);
            if (sub is null) continue;

            string mid = (sub.GetValue("MatchingDeviceId") as string ?? "").ToLowerInvariant();
            if (mid.StartsWith("pci\\")) mid = mid[4..];
            if (mid.Length == 0) continue;

            if (mid.Contains(hw) || hw.Contains(mid))
            {
                return sub.GetValue("DriverDesc") as string ?? "";
            }
        }
        return "";
    }

    /// <summary>
    /// 从实例 ID 提取 VEN_xxxx&amp;DEV_xxxx[&amp;SUBSYS_xxxxxxxx] 硬件标识。
    ///
    /// 2026-12-10 改为 public：EnvFingerprint 要用它当「卡的身份」。
    /// 这是全项目唯一一份硬件 ID 归一化实现，别在别处复制第二份。
    /// 注意它**不含** PCI 位置段（形如 4&amp;2b8f9c0&amp;0&amp;0008），所以"同型号换插槽"认不出来——
    /// 那种情况要靠 EnvFingerprint 的 PciLocation 一起判。
    /// </summary>
    public static string HardwareKey(string instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return "";
        string upper = instanceId.ToUpperInvariant();
        int v = upper.IndexOf("VEN_", StringComparison.Ordinal);
        int d = upper.IndexOf("DEV_", StringComparison.Ordinal);
        if (v < 0 || d < 0) return "";

        int devEnd = upper.IndexOf('&', d);
        if (devEnd < 0) devEnd = upper.Length;
        string key = upper[v..devEnd];

        int sub = upper.IndexOf("SUBSYS_", StringComparison.Ordinal);
        if (sub > devEnd && sub < devEnd + 40)
        {
            int subEnd = upper.IndexOf('&', sub);
            if (subEnd < 0) subEnd = upper.Length;
            return key + "&" + upper[sub..subEnd];
        }
        return key;
    }

    /// <summary>
    /// GDI 活动输出。EnumDisplaySettingsEx 读当前分辨率，
    /// 等价脚本版 CurrentHorizontalResolution &gt; 0。
    /// </summary>
    public static List<ActiveOutput> EnumerateActiveOutputs()
    {
        var result = new List<ActiveOutput>();
        uint i = 0;

        while (true)
        {
            var dd = new NativeHardware.DISPLAY_DEVICEW
            {
                cb = (uint)Marshal.SizeOf<NativeHardware.DISPLAY_DEVICEW>(),
            };

            if (!NativeHardware.EnumDisplayDevices(null, i, ref dd, 0)) break;
            i++;

            if ((dd.StateFlags & NativeHardware.DisplayDeviceActive) == 0) continue;

            var dm = new NativeHardware.DEVMODEW
            {
                dmDeviceName = "",
                dmFormName = "",
                dmSize = (short)Marshal.SizeOf<NativeHardware.DEVMODEW>(),
            };

            if (!NativeHardware.EnumDisplaySettingsEx(dd.DeviceName, NativeHardware.EnumCurrentSettings, ref dm, 0))
                continue;

            result.Add(new ActiveOutput(
                dd.DeviceName,
                dd.DeviceString,
                dd.DeviceID,
                (uint)Math.Max(0, dm.dmPelsWidth),
                (uint)Math.Max(0, dm.dmPelsHeight),
                (uint)Math.Max(0, dm.dmDisplayFrequency)));
        }

        return result;
    }

    /// <summary>SetupAPI InstanceId 与 GDI DeviceID 匹配：GDI 给的是前缀。</summary>
    public static bool DeviceIdsMatch(string setupId, string gdiId)
    {
        if (string.IsNullOrEmpty(setupId) || string.IsNullOrEmpty(gdiId)) return false;

        var parts = setupId.Split('\\');
        string prefix = parts.Length >= 2 ? parts[0] + "\\" + parts[1] : setupId;

        return string.Equals(prefix, gdiId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(setupId, gdiId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// WMI 只作辅助：补 ConfigManagerErrorCode（22=已禁用）与 Status。
    /// 查询失败不阻断检测——返回空表，上层按 problem=0 处理并在报告里标注。
    /// </summary>
    public static List<WmiDeviceInfo> QueryWmiStatus()
    {
        var result = new List<WmiDeviceInfo>();
        try
        {
            // 必须用 Win32_PnPEntity，不能用 Win32_VideoController：
            // 被禁用的设备（ConfigManagerErrorCode=22）根本不在 VideoController 里，
            // 用它查会漏掉禁用设备 → 上层误判 problem=0 → 界面显示"已启用"而虚拟屏其实已收回。
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID, ConfigManagerErrorCode, Status FROM Win32_PnPEntity WHERE PNPClass='Display'");
            using var collection = searcher.Get();

            foreach (ManagementObject obj in collection)
            {
                using (obj)
                {
                    string name = obj["Name"]?.ToString() ?? "";
                    string pnp = obj["PNPDeviceID"]?.ToString() ?? "";
                    uint problem = 0;
                    try { problem = Convert.ToUInt32(obj["ConfigManagerErrorCode"] ?? 0); }
                    catch { /* NULL / 非数值按 0 处理 */ }
                    string status = obj["Status"]?.ToString() ?? "";
                    result.Add(new WmiDeviceInfo(name, pnp, problem, status));
                }
            }
        }
        catch
        {
            // WMI 只是辅助，失败不阻断主判据
        }
        return result;
    }
}
