using System.Runtime.InteropServices;
using System.Text;

namespace Wbh.Core.Native;

/// <summary>
/// 控制台桥接。
/// Wbh.App 是 WinExe（WPF 需要），启动时不继承父进程控制台，
/// 直接 Console.WriteLine 会丢失输出。CLI 模式下必须先 AttachConsole 到父进程，
/// 再重新绑定 stdout/stderr，否则 `wbh.exe status` 在命令行里什么都看不到。
/// </summary>
public static class ConsoleBridge
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int dwProcessId);

    /// <summary>
    /// 尝试附加到父进程控制台并把出/错流改成 UTF-8。
    /// 返回 false 表示父进程没有控制台（例如从 explorer 双击、或被 GUI 宿主调起），
    /// 此时输出无处可去，调用方应改走日志文件或直接返回。
    /// </summary>
    public static bool AttachToParent()
    {
        if (!AttachConsole(AttachParentProcess))
        {
            return false;
        }

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // 必须在 AttachConsole 之后重新打开，否则仍指向无效句柄。
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
        return true;
    }
}
