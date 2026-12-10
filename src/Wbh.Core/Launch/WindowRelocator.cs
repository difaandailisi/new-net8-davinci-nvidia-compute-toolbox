using System.Runtime.InteropServices;
using System.Text;

namespace Wbh.Core.Launch;

/// <summary>
/// 达芬奇窗口归位：/extend 恢复物理屏后，把 Resolve 的所有可见窗口搬到物理屏。
///
/// 移植自老板本 VDD工具箱/lib/window.ps1（用户明确要求补回这个逻辑）。
/// 关键事实：DisplaySwitch /extend 只把物理屏接回来，不会自动搬已打开的窗口——
/// 所以达芬奇会留在虚拟屏上，用户看到"达芬奇还在虚拟屏幕"。
///
/// 只搬窗口位置，不碰 GL context：context 在启动瞬间已固化，之后搬回仍稳定（18:25 实测）。
/// 物理屏识别不靠"主/副屏"猜，靠 EDID 硬件 ID + 适配器描述里的虚拟屏特征排除。
/// </summary>
public static class WindowRelocator
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    private delegate bool EnumMonitorProc(IntPtr hMonitor, IntPtr hdc, ref RECT rc, IntPtr data);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, EnumMonitorProc cb, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFOEX mi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
    private static extern bool EnumDisplayDevicesPtr(IntPtr device, uint index, ref DISPLAY_DEVICE dd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevices(string device, uint index, ref DISPLAY_DEVICE dd, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int X, int Y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);

    private const uint MonitorDefaultToNearest = 0x00000002;
    private const uint SwpNoZorder = 0x0004;
    private const uint SwpShowWindow = 0x0040;
    private const int SwRestore = 9;

    private sealed class Monitor
    {
        public IntPtr Handle;
        public string Device = "";
        public string Adapter = "";
        public string MonitorId = "";
        public bool IsVirtual;
        public bool Primary;
        public int WorkX, WorkY, WorkW, WorkH;
    }

    private sealed class Win
    {
        public IntPtr Handle;
        public IntPtr MonitorH;
        public int X, Y, W, H;
        public bool Maximized, Minimized;
        public string Title = "";
    }

    public sealed record Result(bool Ok, int Moved, int Total, int Already, string Monitor, string Adapter, string Reason);

    /// <summary>
    /// 方法二判据③④（2026-12-10 用户拍板）的只读现场诊断：
    ///   · 达芬奇可见窗口现在落在虚拟屏还是物理屏（判据③：窗口在虚拟屏才该搬）
    ///   · 主屏是否被虚拟屏占着（判据④：用户说的"主页在虚拟屏"错误状态）
    /// 纯只读：只枚举显示器与窗口，不搬、不切屏、不碰 GL context。
    /// 复用 MoveToPhysical 同一套 EnumMonitors/EnumResolveWindows 与虚拟屏识别，判据只有一份。
    /// </summary>
    public sealed record RelocProbe(bool Ok, int VisibleWindows, int OnVirtual, int OnPhysical,
        bool PrimaryIsVirtual, string PrimaryDevice, string Reason);

    public static RelocProbe Probe()
    {
        try
        {
            var monitors = EnumMonitors();
            if (monitors.Count == 0)
                return new RelocProbe(false, 0, 0, 0, false, "", "没枚举到任何显示器");

            Monitor primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
            var windows = EnumResolveWindows();
            int onVirtual = 0, onPhysical = 0;
            foreach (Win w in windows)
            {
                Monitor? m = monitors.FirstOrDefault(x => x.Handle == w.MonitorH);
                if (m is null) continue;
                if (m.IsVirtual) onVirtual++; else onPhysical++;
            }
            return new RelocProbe(true, windows.Count, onVirtual, onPhysical,
                primary.IsVirtual, primary.Device, "");
        }
        catch (Exception ex)
        {
            return new RelocProbe(false, 0, 0, 0, false, "", "探测异常：" + ex.Message);
        }
    }

    private static readonly string[] VirtualMonitorPattern =
        { "MTT", "ZAKO", "VDD", "IDDCX", "MIKE", "VIRTUAL", "USERMODE", "UMDF", "GENERIC" };
    private static readonly string[] VirtualAdapterPattern =
        { "VIRTUAL", "VDD", "ZAKO", "IDDCX", "MIKE", "GAMEVIEWER", "TODESK", "SUNLOGIN",
          "ANYDESK", "RUSTDESK", "HONOR", "MIRACAST", "MIRROR", "PARSEC", "RTX" };

    private static bool ContainsAny(string text, string[] patterns)
    {
        foreach (string p in patterns)
            if (text.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static List<Monitor> EnumMonitors()
    {
        var adapters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (uint i = 0; i < 32; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevicesPtr(IntPtr.Zero, i, ref dd, 0)) break;
            if (!string.IsNullOrEmpty(dd.DeviceName)) adapters[dd.DeviceName] = dd.DeviceString ?? "";
        }

        var list = new List<Monitor>();
        EnumMonitorProc cb = (IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                string dev = mi.szDevice ?? "";
                string monId = "";
                var mdd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (EnumDisplayDevices(dev, 0, ref mdd, 0)) monId = mdd.DeviceID ?? "";
                string adapter = adapters.TryGetValue(dev, out string? a) ? a : "";
                list.Add(new Monitor
                {
                    Handle = hMon,
                    Device = dev,
                    Adapter = adapter,
                    MonitorId = monId,
                    IsVirtual = ContainsAny(monId, VirtualMonitorPattern) || ContainsAny(adapter, VirtualAdapterPattern),
                    Primary = (mi.dwFlags & 1) != 0,
                    WorkX = mi.rcWork.Left, WorkY = mi.rcWork.Top,
                    WorkW = mi.rcWork.Right - mi.rcWork.Left,
                    WorkH = mi.rcWork.Bottom - mi.rcWork.Top,
                });
            }
            return true;
        };
        EnumMonitorProc keep = cb; // 防 GC 回收委托
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(keep);
        return list;
    }

    private static List<Win> EnumResolveWindows()
    {
        uint[] pids = System.Diagnostics.Process.GetProcessesByName("Resolve").Select(p => (uint)p.Id).ToArray();
        if (pids.Length == 0) return new List<Win>();

        var list = new List<Win>();
        EnumWindowsProc cb = (hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (!pids.Contains(pid)) return true;
            var sb = new StringBuilder(512);
            GetWindowText(hWnd, sb, sb.Capacity);
            if (GetWindowRect(hWnd, out RECT r))
            {
                list.Add(new Win
                {
                    Handle = hWnd,
                    Title = sb.ToString(),
                    MonitorH = MonitorFromWindow(hWnd, MonitorDefaultToNearest),
                    X = r.Left, Y = r.Top, W = r.Right - r.Left, H = r.Bottom - r.Top,
                    Maximized = IsZoomed(hWnd), Minimized = IsIconic(hWnd),
                });
            }
            return true;
        };
        EnumWindowsProc keep = cb;
        EnumWindows(cb, IntPtr.Zero);
        GC.KeepAlive(keep);
        return list;
    }

    /// <summary>把 Resolve 的所有可见窗口搬到物理屏（识别失败时返回明确原因，不抛异常）。</summary>
    public static Result MoveToPhysical(string processName = "Resolve")
    {
        try
        {
            var monitors = EnumMonitors();
            if (monitors.Count == 0) return new Result(false, 0, 0, 0, "", "", "没识别出任何显示器");

            // 物理屏 = 不是虚拟屏的显示器；按"非主屏优先、左边优先"排序（主屏有时是虚拟屏）
            var physical = monitors.Where(m => !m.IsVirtual)
                .OrderBy(m => m.Primary).ThenBy(m => m.WorkX).ToList();
            if (physical.Count == 0) return new Result(false, 0, 0, 0, "", "", "没识别出物理屏（全是虚拟屏）");
            Monitor dst = physical[0];

            var windows = EnumResolveWindows();
            if (windows.Count == 0) return new Result(false, 0, 0, 0, dst.Device, dst.Adapter, "未找到达芬奇窗口");

            int moved = 0, already = 0;
            foreach (Win w in windows)
            {
                if (w.MonitorH == dst.Handle) { already++; continue; }
                if (w.Minimized || w.Maximized) { ShowWindow(w.Handle, SwRestore); Thread.Sleep(120); }
                int ww = Math.Min(w.W > 0 ? w.W : dst.WorkW, dst.WorkW);
                int hh = Math.Min(w.H > 0 ? w.H : dst.WorkH, dst.WorkH);
                int nx = dst.WorkX + (dst.WorkW - ww) / 2;
                int ny = dst.WorkY + (dst.WorkH - hh) / 2;
                SetWindowPos(w.Handle, IntPtr.Zero, nx, ny, ww, hh, SwpNoZorder | SwpShowWindow);
                Thread.Sleep(200);
                if (MonitorFromWindow(w.Handle, MonitorDefaultToNearest) == dst.Handle) moved++;
            }
            return new Result(moved == windows.Count - already && moved + already == windows.Count,
                moved, windows.Count, already, dst.Device, dst.Adapter, "");
        }
        catch (Exception ex)
        {
            return new Result(false, 0, 0, 0, "", "", "窗口归位异常：" + ex.Message);
        }
    }
}
