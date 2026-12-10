// =====================================================================================
// DxgiScan —— DXGI 只读探针（2026-12-10 21:25 从 tools/dev/VddCtl/DxgiProbe.cs 搬入 Core）
//
// 为什么必须在 Core（CODEBUDDY.md「每个能力只有一个实现」）：
//   达芬奇 GPUDetect 的 "Detected N monitors" 来自 DXGI EnumOutputs，
//   而我们的旧屏门用的是 GDI EnumDisplayDevices。实测同一次启动 GDI 说有 1 块屏、
//   DXGI 却说 0 output —— 两套 API 结论相反，门就漏了（20:58 / 21:15 两次假 SUCCESS + FULL）。
//   启动前的屏门必须与达芬奇同一套 API，所以这份实现必须在 Core，供 LaunchCore 与 VddCtl 共用。
//
// 只读：不改设备状态、不建窗口、不切屏。
// vtable 序号以 Windows SDK dxgi.h 为准，改动前必查头文件（见下方常量注释的踩坑记录）。
// =====================================================================================

using System.Runtime.InteropServices;
using System.Text;

namespace Wbh.Core.Hardware;

public static class DxgiScan
{
    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    private static readonly Guid IID_IDXGIFactory1 =
        new Guid("770aae78-f26f-4dba-a829-253c83d1b387");

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128, ArraySubType = UnmanagedType.U2)]
        public ushort[] Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public LUID AdapterLuid;
        public uint Flags;   // bit1 = software adapter
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32, ArraySubType = UnmanagedType.U2)]
        public ushort[] DeviceName;
        public RECT DesktopCoordinates;
        [MarshalAs(UnmanagedType.Bool)] public bool AttachedToDesktop;
        public uint Rotation;
        public IntPtr Monitor;
    }

    private delegate int EnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);
    private delegate int EnumOutputsFn(IntPtr self, uint index, out IntPtr output);
    private delegate int GetDesc1Fn(IntPtr self, out DXGI_ADAPTER_DESC1 desc);
    private delegate int GetOutputDescFn(IntPtr self, out DXGI_OUTPUT_DESC desc);
    private delegate uint ReleaseFn(IntPtr self);

    // 以 E:\Windows Kits\10\Include\10.0.22621.0\shared\dxgi.h 为准：
    //   IDXGIAdapter  = IUnknown(0-2) + IDXGIObject(3-6) + EnumOutputs(7) + GetDesc(8) + CheckInterfaceSupport(9)
    //   IDXGIAdapter1 = 上面 10 个 + GetDesc1(10)
    //   IDXGIOutput   = IUnknown(0-2) + IDXGIObject(3-6) + GetDesc(7)
    //   IDXGIFactory1 = IUnknown(0-2) + IDXGIObject(3-6) + Factory(7-11) + EnumAdapters1(12) + IsCurrent(13)
    // 踩坑：曾按"IDXGIAdapter 继承 IDXGIDeviceSubObject"多算一个 GetDevice，
    // EnumOutputs 打到 CheckInterfaceSupport 上恒返回 E_INVALIDARG，正常桌面也报 0 output。序号不许凭记忆。
    private const int VT_Release = 2;
    private const int VT_EnumAdapters1 = 12;
    private const int VT_EnumOutputs = 7;
    private const int VT_GetDesc1 = 10;
    private const int VT_OutputGetDesc = 7;

    private static T Vt<T>(IntPtr obj, int index) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(obj);
        IntPtr fn = Marshal.ReadIntPtr(vtable, index * IntPtr.Size);
        return (T)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
    }

    private static string Str(ushort[] raw)
    {
        if (raw is null) return "";
        int n = Array.IndexOf(raw, (ushort)0);
        if (n < 0) n = raw.Length;
        return new string(raw.Take(n).Select(c => (char)c).ToArray());
    }

    private static void Release(IntPtr p)
    {
        if (p == IntPtr.Zero) return;
        try { Vt<ReleaseFn>(p, VT_Release)(p); } catch { }
    }

    private static string VendorName(uint ven) => ven switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x1022 => "AMD(CPU)",
        0x8086 => "Intel",
        0x1414 => "Microsoft",
        0x1AB8 => "Parsec",
        0x5333 => "S3",
        _ => "0x" + ven.ToString("X4"),
    };

    /// <summary>一次采样的结果。判据看 AttachedOutputs（达芬奇看得见的屏）。</summary>
    public sealed class Snapshot
    {
        public int HardwareAdapters { get; set; }
        public int TotalOutputs { get; set; }
        public int AttachedOutputs { get; set; }
        public List<string> Lines { get; } = new();
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
    }

    /// <summary>
    /// 只读采样一次。返回 AttachedOutputs = 已连桌面的 DXGI output 数——
    /// 这就是达芬奇 "Detected N monitors" 的来源。0 表示此刻启动达芬奇必然 Detected 0 monitors。
    /// 不抛异常：失败时 Ok=false，由调用方决定保守放行还是拦。
    /// </summary>
    public static Snapshot Capture()
    {
        var snap = new Snapshot();
        IntPtr factory = IntPtr.Zero;
        Guid iid = IID_IDXGIFactory1;
        int hr;
        try
        {
            hr = CreateDXGIFactory1(ref iid, out factory);
        }
        catch (Exception ex)
        {
            snap.Error = "CreateDXGIFactory1 异常：" + ex.Message;
            return snap;
        }
        if (hr != 0 || factory == IntPtr.Zero)
        {
            snap.Error = $"CreateDXGIFactory1 失败 hr=0x{hr:X8}";
            return snap;
        }

        try
        {
            var enumAdapters1 = Vt<EnumAdapters1Fn>(factory, VT_EnumAdapters1);
            for (uint i = 0; ; i++)
            {
                IntPtr adapter;
                if (enumAdapters1(factory, i, out adapter) != 0 || adapter == IntPtr.Zero) break;

                try
                {
                    DXGI_ADAPTER_DESC1 desc;
                    int dh = Vt<GetDesc1Fn>(adapter, VT_GetDesc1)(adapter, out desc);
                    string name = dh == 0 ? Str(desc.Description) : "(读不到描述)";
                    bool software = dh == 0 && (desc.Flags & 0x2) != 0;
                    if (!software) snap.HardwareAdapters++;

                    var outs = new List<string>();
                    var enumOutputs = Vt<EnumOutputsFn>(adapter, VT_EnumOutputs);
                    for (uint j = 0; ; j++)
                    {
                        IntPtr output;
                        int ehr = enumOutputs(adapter, j, out output);
                        if (ehr != 0 || output == IntPtr.Zero) break;
                        snap.TotalOutputs++;
                        try
                        {
                            DXGI_OUTPUT_DESC od;
                            int oh = Vt<GetOutputDescFn>(output, VT_OutputGetDesc)(output, out od);
                            if (oh == 0)
                            {
                                if (od.AttachedToDesktop) snap.AttachedOutputs++;
                                string dn = Str(od.DeviceName);
                                string geom = od.DesktopCoordinates.right > 0
                                    ? $"{od.DesktopCoordinates.left},{od.DesktopCoordinates.top} {od.DesktopCoordinates.right - od.DesktopCoordinates.left}x{od.DesktopCoordinates.bottom - od.DesktopCoordinates.top}"
                                    : "(无有效几何)";
                                outs.Add($"{dn}｜{geom}｜{(od.AttachedToDesktop ? "已连桌面" : "未连桌面")}");
                            }
                        }
                        finally { Release(output); }
                    }

                    string head = $"[{i:D2}] {name}"
                                + (dh == 0 ? $"｜Vendor={VendorName(desc.VendorId)} Device=0x{desc.DeviceId:X4}"
                                           + $"｜LUID=0x{desc.AdapterLuid.HighPart:X}-{desc.AdapterLuid.LowPart:X}"
                                           + $"｜显存={desc.DedicatedVideoMemory.ToUInt64() / 1024 / 1024} MiB"
                                           + $"｜Flags=0x{desc.Flags:X}" : "")
                                + (software ? "｜软件适配器" : "");
                    snap.Lines.Add(head);
                    snap.Lines.Add($"     output 数 = {outs.Count}");
                    foreach (string o in outs) snap.Lines.Add("       - " + o);
                    if (outs.Count == 0) snap.Lines.Add("       （这块 adapter 在 DXGI 里没有任何 display output）");
                }
                finally { Release(adapter); }
            }
            snap.Ok = true;
        }
        catch (Exception ex)
        {
            snap.Error = "枚举过程异常：" + ex.Message;
        }
        finally
        {
            Release(factory);
        }
        return snap;
    }

    /// <summary>
    /// 判据纯函数：一串采样里是否**连续** tailCount 次都是 0 个已连桌面 output。
    /// 串流中虚拟屏会波动（20:58 那种"启动前 GDI 有屏、DXGI 0 output"），单次 0 不能判死；
    /// 连续多次 0 才说明屏真的塌了，此时启动达芬奇必然 Detected 0 monitors → 真 FULL。
    /// 抽成纯函数供启动前门与离线正反用例共用（CODEBUDDY.md 判据唯一实现铁律）。
    /// </summary>
    public static bool IsStableZero(IReadOnlyList<int> attachedOutputsPerSample, int tailCount)
    {
        if (tailCount < 1) tailCount = 1;
        if (attachedOutputsPerSample is null || attachedOutputsPerSample.Count < tailCount) return false;
        for (int i = attachedOutputsPerSample.Count - tailCount; i < attachedOutputsPerSample.Count; i++)
        {
            if (attachedOutputsPerSample[i] != 0) return false;
        }
        return true;
    }

    /// <summary>一行结论，供日志/GUI 显示。</summary>
    public static string Verdict(Snapshot s) => !s.Ok
        ? "DXGI 采样失败：" + s.Error
        : s.AttachedOutputs == 0
            ? "DXGI 侧 0 个可用显示器 —— 达芬奇此刻会得到 Detected 0 monitors，绝不可启动它"
            : $"DXGI 侧 {s.AttachedOutputs} 个可用显示器 —— 达芬奇能建出有效几何";
}
