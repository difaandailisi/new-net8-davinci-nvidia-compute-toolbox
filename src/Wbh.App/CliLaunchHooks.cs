using Wbh.Core.Clean;
using Wbh.Core.Launch;

namespace Wbh.App;

/// <summary>
/// CLI 宿主的启动钩子：把 LaunchCore 的外部动作接到对应的 Core。
/// Core 里的 ConsoleLaunchHooks 只负责打印、不调其它 Core（保持可独立测试）；
/// 真正组装在宿主层完成，GUI 以后提供自己的实现即可，不影响 LaunchCore。
/// </summary>
internal sealed class CliLaunchHooks : ConsoleLaunchHooks
{
    public override CleanResult AutoClean(int delaySeconds)
    {
        Console.WriteLine($"[自动清屏] 缓冲 {delaySeconds} 秒后清虚拟屏（GL 已固化，不影响本次播放）");
        CleanResult result = CleanCore.ClearVirtual(delaySeconds: delaySeconds, apply: true);
        foreach (string step in result.Steps) Console.WriteLine("    " + step);
        Console.WriteLine("[自动清屏] " + result.Message);
        return result;
    }
}
