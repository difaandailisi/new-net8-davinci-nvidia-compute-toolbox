using System.Runtime.InteropServices;

namespace Wbh.Core.Guard;

/// <summary>
/// 全局热键与内核等待的原生声明。
/// 注册热键用 RegisterHotKey(NULL, ...) 把消息投递到当前线程消息队列，
/// 再用 PeekMessage 非阻塞取——不需要窗口句柄，适合无窗守卫。
/// </summary>
internal static class GuardNative
{
    public const uint WmHotkey = 0x0312;
    public const uint PmRemove = 0x0001;
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    // 2026-12-09 用户拍板：两个热键分工（HotkeyId 是进程内注册 ID，同步键码便于核对）
    //   Ctrl+Shift+Alt+L = 一键全禁所有虚拟屏（不杀达芬奇、不动驱动包、可逆）
    //   Ctrl+Shift+Alt+X = 原紧急恢复（杀达芬奇 + 恢复物理屏 + 拆 Zako）
    public const uint VkL = 0x4C;   // 全禁虚拟屏
    public const uint VkX = 0x58;   // 紧急恢复
    public const int HotkeyIdDisable = 0x4C00;  // L 热键 ID
    public const int HotkeyIdRecover = 0x5800;  // X 热键 ID
    // 兼容旧引用（若别处还用 HotkeyId）
    public const int HotkeyId = HotkeyIdRecover;

    public const uint WaitObject0 = 0x00000000;
    public const uint WaitTimeout = 0x00000102;
    public const uint Infinite = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint filterMin, uint filterMax, uint removeMsg);

    /// <summary>内核等待：达芬奇进程句柄有信号即退出，零 CPU 轮询。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr handle, uint dwMilliseconds);
}
