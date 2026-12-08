using System.Windows;

namespace Wbh.App;

/// <summary>
/// 应用入口：无参 -> GUI；带参 -> CLI。
/// 判据一律在 Wbh.Core，这里只做分发与打印，不参与任何硬件判断。
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // WinExe 里未处理异常会静默退出，必须落盘才能诊断"启动即退出"。
        DispatcherUnhandledException += (_, args) =>
        {
            GuiLog.Error("(startup)", "DispatcherUnhandledException", args.Exception.ToString());
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            GuiLog.Error("(startup)", "UnhandledException", args.ExceptionObject?.ToString() ?? "unknown");
        };

        // 注册真实启动钩子工厂：启动达芬奇时拉起独立守卫/看门狗进程。
        // Core 保持空实现兜底，真实组装只在 App 层 —— 不破坏分层。
        Wbh.Core.Actions.ActionCatalog.LaunchHooksFactory =
            log => new HostLaunchHooks(log);

        if (e.Args.Length > 0)
        {
            // WinExe 不继承父控制台，必须先附加，否则命令行里看不到任何输出。
            Wbh.Core.Native.ConsoleBridge.AttachToParent();
            int exitCode = Cli.Run(e.Args);
            Shutdown(exitCode);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }
}
