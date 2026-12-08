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
    public const uint VkQ = 0x51;
    public const int HotkeyId = 0x5151;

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
