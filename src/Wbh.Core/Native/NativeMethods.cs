using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wbh.Core.Native;

/// <summary>
/// 内核 API 声明（只放 P/Invoke，不放任何业务判断）。
/// 句柄统一用 SafeFileHandle，避免忘记 CloseHandle 导致句柄泄漏。
/// </summary>
internal static class NativeMethods
{
    // CreateFileW 需要的常量（winbase.h）
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileShareRead = 0x00000001;
    public const uint FileShareWrite = 0x00000002;
    public const uint OpenExisting = 3;

    /// <summary>
    /// CreateFileW。注意 EntryPoint 必须显式指定 W 版本：
    /// 若只写 "CreateFile"，在 CharSet.Unicode 下会解析成 CreateFileW 但命名不可预期，显式最稳。
    /// </summary>
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    /// <summary>
    /// DeviceIoControl。缓冲区用 IntPtr 直传，由调用方负责分配/释放，
    /// 这样既能传空（PING）也能传结构体（CAPS），不必写两套重载。
    /// </summary>
    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    /// <summary>供 CLI 附加到父控制台（WPF 是 WinExe，默认不继承控制台）。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AttachConsole(int dwProcessId);
}
