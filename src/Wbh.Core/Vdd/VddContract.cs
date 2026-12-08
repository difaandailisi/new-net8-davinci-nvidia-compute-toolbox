using System.Runtime.InteropServices;

namespace Wbh.Core.Vdd;

/// <summary>
/// ZakoVDD 控制接口契约 —— 全工程唯一权威来源，禁止在任何其它文件重复定义这些数值。
///
/// 出处（逐字对照，数值照抄，不自行推导线序/语义）：
///   qiin2333/zako-vdd  ->  Common/Include/vdd_control_ioctl.h
///   Sunshine           ->  src/display_device/vdd_control_ioctl.h   （两份必须 byte-for-byte 一致）
///
/// 传输语义（头文件原文摘要）：
///   IOCTL_VDD_COMMAND                     携带 NUL 结尾 UTF-16 命令缓冲（RELOAD_DRIVER / CREATEMONITOR / ...）
///   IOCTL_VDD_PING                        廉价存活探针，无 payload（既不收也不返回结构体）
///   IOCTL_VDD_QUERY_FRAME_CHANNEL_CAPS     v2 帧通道协商探针，返回 VDD_FRAME_CHANNEL_CAPS
///   IOCTL_VDD_OPEN_FRAME_CHANNEL          请求驱动复制 unnamed 帧通道句柄（有副作用，探活阶段不得使用）
/// </summary>
public static class VddContract
{
    /// <summary>GUID_DEVINTERFACE_ZAKO_VDD_CONTROL，小写形式便于直接拼注册表路径。</summary>
    public const string InterfaceGuidString = "{da9f8c2b-7e4f-49a1-9d4e-6f2b0e1a0c4d}";

    /// <summary>设备接口类在注册表中的基路径；其子键名形如 ##?#ROOT#DISPLAY#0001#{guid}。</summary>
    public const string DeviceClassesRoot = @"SYSTEM\CurrentControlSet\Control\DeviceClasses";

    // ---- CTL_CODE 组成（winioctl.h 宏）----
    // CTL_CODE(DeviceType, Function, Method, Access)
    //   = (DeviceType << 16) | (Access << 14) | (Function << 2) | Method
    private const uint FileDeviceUnknown = 0x00000022; // FILE_DEVICE_UNKNOWN
    private const uint MethodBuffered = 0;             // METHOD_BUFFERED
    private const uint FileReadData = 0x0001;          // FILE_READ_DATA
    private const uint FileWriteData = 0x0002;         // FILE_WRITE_DATA

    /// <summary>0x0022A000</summary>
    public const uint IoctlVddCommand =
        (FileDeviceUnknown << 16) | (FileWriteData << 14) | (0x800u << 2) | MethodBuffered;

    /// <summary>0x00226004 —— 无 payload 的存活探针。</summary>
    public const uint IoctlVddPing =
        (FileDeviceUnknown << 16) | (FileReadData << 14) | (0x801u << 2) | MethodBuffered;

    /// <summary>0x00226008 —— 返回 32 字节 VDD_FRAME_CHANNEL_CAPS，只读无副作用。</summary>
    public const uint IoctlVddQueryFrameChannelCaps =
        (FileDeviceUnknown << 16) | (FileReadData << 14) | (0x802u << 2) | MethodBuffered;

    /// <summary>0x0022C00C —— 有副作用，探活阶段禁止调用。</summary>
    public const uint IoctlVddOpenFrameChannel =
        (FileDeviceUnknown << 16) | ((FileReadData | FileWriteData) << 14) | (0x803u << 2) | MethodBuffered;

    // ---- 帧通道常量（头文件 #define 原值）----
    public const uint FrameChannelCapsVersion = 1u;
    public const uint FrameChannelOpenVersion = 1u;
    public const uint FrameChannelMaxSlots = 8u;

    public const uint FrameChannelFlagSealedBorrow = 0x00000001u;
    public const uint FrameChannelFlagUnnamedHandles = 0x00000002u;
    public const uint FrameChannelFlagStrictDacl = 0x00000004u;

    /// <summary>
    /// VDD_FRAME_CHANNEL_CAPS —— 头文件 C 定义，static_assert(sizeof == 32)。
    /// 对齐：StructLayout Sequential + Pack=8；Reserved1 为 UINT64，起始偏移必须是 24（8 字节边界）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct VddFrameChannelCaps
    {
        public uint Size;
        public uint Version;
        public uint Flags;
        public uint MaxSharedSlots;
        public uint MetadataSize;
        public uint Reserved0;
        public ulong Reserved1;
    }

    /// <summary>头文件 static_assert 的期望值，用于编译期/自检断言。</summary>
    public const int VddFrameChannelCapsSize = 32;
}
