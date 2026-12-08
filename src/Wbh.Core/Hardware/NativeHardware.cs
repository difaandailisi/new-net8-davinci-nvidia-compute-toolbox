using System.Runtime.InteropServices;

namespace Wbh.Core.Hardware;

/// <summary>
/// 硬件枚举相关的原生声明。
/// 职责分工（继承旧实现的踩坑经验）：
///   SetupAPI 管"机器上有哪张卡"（含无物理接口的 NVIDIA 算卡，毫秒级）
///   GDI     管"哪张卡当前在出屏"（EnumDisplaySettingsEx，等价分辨率>0）
///   WMI     只补状态/问题码，不参与拓扑判据
/// </summary>
internal static class NativeHardware
{
    // ---- SetupAPI ----

    /// <summary>GUID_DEVCLASS_DISPLAY {4d36e968-e325-11ce-bfc1-08002be10318}</summary>
    public static readonly Guid DisplayClassGuid = new("4d36e968-e325-11ce-bfc1-08002be10318");

    private const uint DigcfPresent = 0x00000002;
    private const uint DevpropTypeString = 0x00000012;

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    /// <summary>DEVPROPKEY：fmtid(GUID) + pid，不是单个 GUID。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DEVPROPKEY
    {
        public Guid FmtId;
        public uint Pid;

        public DEVPROPKEY(string fmtId, uint pid)
        {
            FmtId = new Guid(fmtId);
            Pid = pid;
        }
    }

    // devpkey.h 标准定义
    public static readonly DEVPROPKEY DeviceDesc =
        new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 2);
    public static readonly DEVPROPKEY FriendlyName =
        new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 14);
    public static readonly DEVPROPKEY Manufacturer =
        new("A45C254E-DF1C-4EFD-8020-67D146A850E0", 13);
    public static readonly DEVPROPKEY InstanceId =
        new("78C34FC8-104A-4ACA-9EA4-524D52996E57", 256);
    public static readonly DEVPROPKEY DriverVersion =
        new("A8B865DD-2E3D-4094-AD97-E593A70C75D6", 3);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevs(
        ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiEnumDeviceInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDevicePropertyW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiGetDeviceProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        IntPtr propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize,
        uint flags);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiDestroyDeviceInfoList", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    /// <summary>
    /// 两次调用读写属性：先取长度，再取 UTF-16 字节。
    /// 这是 SetupAPI 的标准用法，不能只调一次——缓冲区太小会失败。
    /// </summary>
    public static string ReadProp(IntPtr set, ref SP_DEVINFO_DATA dev, DEVPROPKEY key)
    {
        uint type = 0;
        uint size = 0;

        // 第一次：拿所需字节数（这里 expected 返回 false 是正常的）
        _ = SetupDiGetDeviceProperty(set, ref dev, ref key, out type, IntPtr.Zero, 0, out size, 0);
        if (size == 0 || size > 64 * 1024) return "";

        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            for (int i = 0; i < (int)size; i++) Marshal.WriteByte(buf, i, 0);

            if (!SetupDiGetDeviceProperty(set, ref dev, ref key, out type, buf, size, out size, 0))
                return "";

            // DEVPROP_TYPE_STRING = 0x12，UTF-16LE
            if (type != DevpropTypeString) return "";

            return Marshal.PtrToStringUni(buf, (int)(size / 2))?.TrimEnd('\0').Trim() ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    // ---- GDI ----

    public const uint DisplayDeviceActive = 0x00000001;
    public const int EnumCurrentSettings = -1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICEW
    {
        public uint cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    /// <summary>
    /// DEVMODEW 完整布局。dmSize 必须设为 Marshal.SizeOf（x64 为 220），
    /// 否则 EnumDisplaySettingsExW 会失败或写越界。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumDisplayDevices(
        string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumDisplaySettingsEx(
        string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode, uint dwFlags);
}
