using System.IO;
using Wbh.Core.Clean;
using Wbh.Core.Launch;

namespace Wbh.App;

/// <summary>
/// App 层启动钩子：把 LaunchCore 的守卫/看门狗钩子接成真实独立进程。
///
/// 为什么必须独立进程：热键守卫与看门狗都是长期阻塞循环（直到达芬奇退出/宿主消失），
/// 在 GUI 线程或线程池里直接跑会卡住界面、且窗口一关就成孤儿。
/// 正确做法：拉起自己的 exe 跑 guard watch / guard watchdog，看门狗盯宿主 PID，
/// 宿主一消失就清标志退出，杜绝孤儿守卫。
///
/// Core 的 ConsoleLaunchHooks 保持空实现（可独立测试），组装只在 App 层 —— 不破坏分层。
/// </summary>
internal sealed class HostLaunchHooks : ConsoleLaunchHooks
{
    private readonly Action<string>? _log;

    public HostLaunchHooks(Action<string>? log = null) => _log = log;

    private void Say(string message) { _log?.Invoke(message); }

    /// <summary>
    /// LaunchCore 的 L() 每写一行进度就调这里。除了进 result.Log（Core 自己做了），
    /// 还要立刻推到前端实时日志——原来继承基类只写 Console.WriteLine，
    /// WinExe 无控制台等于丢弃，用户启动 90 秒里实时日志一片空白。
    /// LiveLogSink 由 MainWindow 注册；CLI 路径为 null，自动静默不影响命令行输出。
    /// </summary>
    public override void Log(string message)
    {
        // 推前端实时显示 + 落盘步骤日志（2026-12-08：实测复盘需要，原来只推前端不落盘）。
        // 不再 _log：这一行 Core 已存进 result.Log，ActionCatalog 结束时会 AddRange 进 result.Lines。
        GuiLog.Step(message);
        MainWindow.LiveLogSink?.Invoke(message);
    }

    private static string SelfExe => Environment.ProcessPath ?? "";

    /// <summary>拉起独立进程跑一个 guard 子命令，返回是否成功启动。</summary>
    private bool SpawnGuard(string args)
    {
        try
        {
            if (string.IsNullOrEmpty(SelfExe) || !File.Exists(SelfExe))
            { Say("守卫启动失败：找不到自身 exe"); return false; }
            var psi = new System.Diagnostics.ProcessStartInfo(SelfExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            return System.Diagnostics.Process.Start(psi) is not null;
        }
        catch (Exception ex)
        {
            Say("守卫启动失败：" + ex.Message);
            return false;
        }
    }

    public override void StartEmergencyGuard()
    {
        // 热键守卫：会话型（--session）——达芬奇退出且无启动任务 30 秒后自退，
        // 且带 --host-pid：主 GUI 无论正常关闭还是被强杀，守卫 250ms 内跟着退，
        // 杜绝"关了应用还留一个每 250ms 轮询的孤儿进程"（实测 pid 13480 那次）。
        // 菜单手动 guard.on 拉起的仍是不带参数的常驻守卫。
        int hostPid = Environment.ProcessId;
        if (SpawnGuard($"guard watch --session --host-pid {hostPid}"))
            Say($"紧急守卫已拉起（独立进程，会话型，盯宿主 PID={hostPid}）：Ctrl+Shift+Alt+X 恢复物理屏；宿主/达芬奇退出后自退");
    }

    public override void StopEmergencyGuard()
    {
        // 写停止标志：守卫循环下一轮（250ms 内）读取并体面退出，注销热键、清 PID
        Wbh.Core.State.WbhState.Write(Wbh.Core.State.WbhState.EmergencyStop,
            "stop " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        Say("已发送停止指令，紧急守卫将体面退出");
    }

    public override void StartWatchdog(int hostPid)
    {
        if (hostPid <= 0) return;
        if (SpawnGuard("guard watchdog " + hostPid))
            Say($"看门狗已拉起（独立进程，盯宿主 PID={hostPid}）");
    }

    public override void StartExitGuard(int resolvePid, string target, string deviceId)
    {
        // 退出守卫的功能已由热键守卫（含达芬奇退出自动退出逻辑）+ LaunchActive 标志
        // + 看门狗三者共同覆盖；这里如实记录，不再假装单独拉起了第四个进程。
        Say($"退出守卫已就位：Resolve PID={resolvePid}，目标={target}（热键守卫 + 看门狗 + LaunchActive 标志共同保障）");
    }

    public override void StopExitGuard()
    {
        Say("退出守卫已收尾");
    }

    public override CleanResult AutoClean(int delaySeconds)
    {
        Say($"[自动清屏] 缓冲 {delaySeconds} 秒后清虚拟屏");
        CleanResult c = CleanCore.ClearVirtual(delaySeconds: delaySeconds, apply: true);
        foreach (string step in c.Steps) Say("    " + step);
        Say("[自动清屏] " + c.Message);
        return c;
    }
}
