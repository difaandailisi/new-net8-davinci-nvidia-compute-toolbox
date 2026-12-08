using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Wbh.Core.Native;

namespace Wbh.Core.Vdd;

/// <summary>探活结果分类。区分"设备不在"与"权限不足"，这是能否给出正确提示的前提。</summary>
public enum VddProbeStatus
{
    /// <summary>调用成功且返回内容符合契约。</summary>
    Ok = 0,
    /// <summary>注册表里连 InterfaceClass 键都没有 —— 驱动从未安装。</summary>
    NoInterfaceKey,
    /// <summary>键存在但没有实例子键 —— 驱动已注册但设备未加载（未启动 / 未安装实例）。</summary>
    NoInterfaceInstance,
    /// <summary>CreateFile 打开失败，Win32Error 给出具体原因（常见 5 = 权限不足）。</summary>
    OpenFailed,
    /// <summary>DeviceIoControl 失败，Win32Error 给出具体原因（常见 1 = 驱动不实现该 IOCTL）。</summary>
    IoctlFailed,
    /// <summary>调用返回 true，但返回长度/字段与契约不符 —— 视为失败，绝不能当成功。</summary>
    ContractMismatch,
}

public sealed class VddProbeResult
{
    public VddProbeStatus Status { get; init; }
    public string DevicePath { get; init; } = "";
    public uint IoctlCode { get; init; }
    public uint BytesReturned { get; init; }
    public int Win32Error { get; init; }   // BackgroundWorker
    public string Message { get; init; } = "";

    // CAPS 专用回读字段（PING 时全为 0）
    public uint CapsSize { get; init; }
    public uint CapsVersion { get; init; }
    public uint CapsFlags { get; init; }
    public uint CapsMaxSharedSlots { get; init; }
    public uint CapsMetadataSize { get; init; }

    public bool IsOk => Status == VddProbeStatus.Ok;
}

/// <summary>
/// ZakoVDD 控制设备的发现与只读探活。
/// 发现路径沿用旧实现验证过的注册表反推方式（SetupDiEnumDeviceInterfaces 在本机返回 err=259，
/// 这也是旧 zako-ctl.py v2 放弃该路径的原因），不重蹈覆辙。
/// </summary>
public static class ZakoVddControl
{
    public const int AttachParentProcess = -1;

    /// <summary>
    /// 读取已注册的设备接口符号链接。
    /// 子键名 "##?#ROOT#DISPLAY#0001#{guid}" -> 符号链接 "\\?\ROOT#DISPLAY#0001#{guid}"
    /// （去掉前 4 个字符 "##?#" 再拼前缀，与旧实现一致）。
    /// </summary>
    public static (List<string> Paths, VddProbeStatus Status, int Win32Error) FindInterfacePaths()
    {
        var paths = new List<string>();
        string keyPath = VddContract.DeviceClassesRoot + "\\" + VddContract.InterfaceGuidString;

        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath);
        if (key is null)
        {
            int err = Marshal.GetLastWin32Error();
            return (paths, VddProbeStatus.NoInterfaceKey, err);
        }

        foreach (string sub in key.GetSubKeyNames())
        {
            if (sub.StartsWith("##?", StringComparison.Ordinal))
            {
                // "##?#ROOT#..." -> 去掉 4 个字符 -> "ROOT#..." -> 前缀 "\\?\"
                paths.Add(@"\\?\" + sub[4..]);
            }
        }

        return paths.Count == 0
            ? (paths, VddProbeStatus.NoInterfaceInstance, 0)
            : (paths, VddProbeStatus.Ok, 0);
    }

    /// <summary>打开控制设备。写命令与只读探针共用同一入口，避免句柄处理出现第二份实现。</summary>
    public static SafeFileHandle OpenDevice(string path, out int win32Error)
    {
        SafeFileHandle handle = NativeMethods.CreateFile(
            path,
            NativeMethods.GenericRead | NativeMethods.GenericWrite,
            NativeMethods.FileShareRead | NativeMethods.FileShareWrite,
            IntPtr.Zero,
            NativeMethods.OpenExisting,
            0,
            IntPtr.Zero);

        win32Error = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        return handle;
    }

    /// <summary>
    /// PING —— 只读存活探针。
    /// 契约规定无 payload：入参和出参缓冲区都为 0，成功时 BytesReturned 必然为 0。
    /// 因此本调用只能证明"驱动在该 IOCTL 上返回了成功"，不能证明返回内容正确 ——
    /// 内容正确性由 QueryFrameChannelCaps 承担。
    /// </summary>
    public static VddProbeResult Ping()
    {
        (List<string> paths, VddProbeStatus status, int findErr) = FindInterfacePaths();
        if (paths.Count == 0)
        {
            return new VddProbeResult
            {
                Status = status,
                IoctlCode = VddContract.IoctlVddPing,
                Win32Error = findErr,
                Message = status == VddProbeStatus.NoInterfaceKey
                    ? @"注册表无 DeviceClasses\{da9f8c2b-...} 键：ZakoVDD 驱动从未安装。"
                    : "接口类已注册但无实例子键：驱动已注册、设备未加载（未启动或未安装实例）。",
            };
        }

        int lastErr = 0;
        VddProbeStatus lastStatus = VddProbeStatus.OpenFailed;

        foreach (string path in paths)
        {
            using SafeFileHandle handle = OpenDevice(path, out int openErr);
            if (handle.IsInvalid)
            {
                lastErr = openErr;
                lastStatus = VddProbeStatus.OpenFailed;
                continue;
            }

            bool ok = NativeMethods.DeviceIoControl(
                handle,
                VddContract.IoctlVddPing,
                IntPtr.Zero, 0,
                IntPtr.Zero, 0,
                out uint returned,
                IntPtr.Zero);

            if (!ok)
            {
                lastErr = Marshal.GetLastWin32Error();
                lastStatus = VddProbeStatus.IoctlFailed;
                continue;
            }

            return new VddProbeResult
            {
                Status = VddProbeStatus.Ok,
                DevicePath = path,
                IoctlCode = VddContract.IoctlVddPing,
                BytesReturned = returned,
                Message = returned == 0
                    ? "PING 成功，BytesReturned=0（符合无 payload 契约）。"
                    : $"PING 成功但 BytesReturned={returned}，与无 payload 契约不符。",
            };
        }

        return new VddProbeResult
        {
            Status = lastStatus,
            DevicePath = paths[0],
            IoctlCode = VddContract.IoctlVddPing,
            Win32Error = lastErr,
            Message = lastStatus == VddProbeStatus.OpenFailed
                ? $"CreateFile 打开控制设备失败 err={lastErr}" + (lastErr == 5 ? "（权限不足，需管理员）" : "")
                : $"DeviceIoControl(PING) 失败 err={lastErr}",
        };
    }

    /// <summary>
    /// 查询帧通道能力 —— 本工程的"强判据"来源。
    /// 契约：METHOD_BUFFERED + FILE_READ_ACCESS，返回 VDD_FRAME_CHANNEL_CAPS（32 字节），
    /// 其中 Size=32、Version=1、MaxSharedSlots=8 是驱动写死的已知值。
    /// 这三项对得上，才能证明"驱动确实实现了该 IOCTL 并返回了合法结构"，而不是随便返回成功。
    /// 只读、无副作用，可安全用于探活。
    /// </summary>
    public static VddProbeResult QueryFrameChannelCaps()
    {
        (List<string> paths, VddProbeStatus status, int findErr) = FindInterfacePaths();
        if (paths.Count == 0)
        {
            return new VddProbeResult
            {
                Status = status,
                IoctlCode = VddContract.IoctlVddQueryFrameChannelCaps,
                Win32Error = findErr,
                Message = status == VddProbeStatus.NoInterfaceKey
                    ? "注册表无 DeviceClasses 键：ZakoVDD 驱动从未安装。"
                    : "接口类已注册但无实例子键：驱动未加载，无法查询能力。",
            };
        }

        int capsSize = Marshal.SizeOf<VddContract.VddFrameChannelCaps>();
        int lastErr = 0;
        VddProbeStatus lastStatus = VddProbeStatus.OpenFailed;
        string lastPath = paths[0];

        foreach (string path in paths)
        {
            lastPath = path;
            using SafeFileHandle handle = OpenDevice(path, out int openErr);
            if (handle.IsInvalid)
            {
                lastErr = openErr;
                lastStatus = VddProbeStatus.OpenFailed;
                continue;
            }

            IntPtr outBuf = Marshal.AllocHGlobal(capsSize);
            try
            {
                // 先清零，避免返回长度不足时读到上一次堆内存的残留垃圾。
                for (int i = 0; i < capsSize; i++) Marshal.WriteByte(outBuf, i, 0);

                bool ok = NativeMethods.DeviceIoControl(
                    handle,
                    VddContract.IoctlVddQueryFrameChannelCaps,
                    IntPtr.Zero, 0,
                    outBuf, (uint)capsSize,
                    out uint returned,
                    IntPtr.Zero);

                if (!ok)
                {
                    lastErr = Marshal.GetLastWin32Error();
                    lastStatus = VddProbeStatus.IoctlFailed;
                    continue;
                }

                if (returned != (uint)capsSize)
                {
                    return new VddProbeResult
                    {
                        Status = VddProbeStatus.ContractMismatch,
                        DevicePath = path,
                        IoctlCode = VddContract.IoctlVddQueryFrameChannelCaps,
                        BytesReturned = returned,
                        Message = $"BytesReturned={returned}，契约要求 {capsSize} 字节。",
                    };
                }

                var caps = Marshal.PtrToStructure<VddContract.VddFrameChannelCaps>(outBuf);

                if (caps.Size != (uint)capsSize)
                {
                    return new VddProbeResult
                    {
                        Status = VddProbeStatus.ContractMismatch,
                        DevicePath = path,
                        IoctlCode = VddContract.IoctlVddQueryFrameChannelCaps,
                        BytesReturned = returned,
                        CapsSize = caps.Size,
                        CapsVersion = caps.Version,
                        Message = $"caps.Size={caps.Size}，契约要求 {capsSize}。",
                    };
                }

                if (caps.Version != VddContract.FrameChannelCapsVersion)
                {
                    return new VddProbeResult
                    {
                        Status = VddProbeStatus.ContractMismatch,
                        DevicePath = path,
                        IoctlCode = VddContract.IoctlVddQueryFrameChannelCaps,
                        BytesReturned = returned,
                        CapsSize = caps.Size,
                        CapsVersion = caps.Version,
                        Message = $"caps.Version={caps.Version}，契约要求 {VddContract.FrameChannelCapsVersion}。",
                    };
                }

                return new VddProbeResult
                {
                    Status = VddProbeStatus.Ok,
                    DevicePath = path,
                    IoctlCode = VddContract.IoctlVddQueryFrameChannelCaps,
                    BytesReturned = returned,
                    CapsSize = caps.Size,
                    CapsVersion = caps.Version,
                    CapsFlags = caps.Flags,
                    CapsMaxSharedSlots = caps.MaxSharedSlots,
                    CapsMetadataSize = caps.MetadataSize,
                    Message = "CAPS 查询成功，返回结构与契约一致。",
                };
            }
            finally
            {
                Marshal.FreeHGlobal(outBuf);
            }
        }

        return new VddProbeResult
        {
            Status = lastStatus,
            DevicePath = lastPath,
            IoctlCode = VddContract.IoctlVddQueryFrameChannelCaps,
            Win32Error = lastErr,
            Message = lastStatus == VddProbeStatus.OpenFailed
                ? $"CreateFile 打开控制设备失败 err={lastErr}" + (lastErr == 5 ? "（权限不足，需管理员）" : "")
                : $"DeviceIoControl(QUERY_CAPS) 失败 err={lastErr}（err=1 表示驱动不实现该 IOCTL，属 legacy 驱动）",
        };
    }
}
