using Wbh.Core.Clean;

namespace Wbh.Core.Launch;

/// <summary>
/// 启动参数。三套旧脚本的差异全部收敛到这里：
///   launch.ps1            -> Mode=Normal
///   auto.ps1              -> Mode=Auto        (Auto=true, NoPause=true)
///   quick.ps1             -> Mode=AutoClean   (Auto=true, NoPause=true, NoAutoClean=true)
///   launch.ps1 -Preview   -> Mode=Preview
///   headless-stream.ps1   -> Mode=Headless
///   wizard.ps1            -> Mode=Wizard      (只做参数收集，最后转交其他模式)
/// 绝不为每个模式复制一份流程。
/// </summary>
public sealed class LaunchOptions
{
    public string Mode { get; set; } = "Normal";

    /// <summary>全自动：所有确认点按安全策略自动处理，绝不等待输入。</summary>
    public bool Auto => Mode is "Auto" or "AutoClean" or "Headless";

    /// <summary>成功后不做自动清虚拟屏（省心模式有自己的两段式清理）。</summary>
    public bool NoAutoClean => Mode is "AutoClean" or "Headless";

    /// <summary>只预览提示，不碰屏幕和 Resolve。</summary>
    public bool Preview => Mode == "Preview";

    public bool NoSound { get; set; }
    /// <summary>
    /// 2026-12-09 用户拍板 B：四项加固（双屏警告轮询等落盘 / 有警告不搬窗不清屏 /
    /// SUCCESS 必须主界面就绪 / 绑错算卡立即中止）。
    /// 本轮只在「全自动启动」(launch.auto) 打开；Mode 同为 Auto 的 launch.wizard、
    /// headless.generic 以及 CLI 一律默认 false、行为完全不变，等实测通过再推广。
    /// </summary>
    public bool AutoHardening { get; set; }

    /// <summary>
    /// 2026-12-10 新增：启动前先做 ICD 路由（把计算卡的 OpenGL ICD 搬到亮机卡槽位）。
    /// 这是修 FULL 的**唯一决定因素**——12-09 Zako、17:00 Zako、17:42 MTT 三次成功
    /// 都是在 ICD 已指向计算卡的前提下取得的；虚拟屏/禁卡/绑卡只是顺带操作。
    ///
    /// 先只给 launch.auto 打开（与 AutoHardening 同样的"单入口先行"策略），
    /// 其余入口逐字不变，CLI 实测通过再推广。
    /// </summary>
    public bool IcdRouting { get; set; }

    /// <summary>0 = 用本机实测固化值；&gt;0 = 显式覆盖。</summary>
    public int WaitSeconds { get; set; }
    /// <summary>省心模式：成功后缓冲多少秒再清理虚拟屏。</summary>
    public int CleanDelaySeconds { get; set; } = 20;
    /// <summary>强制优先的虚拟驱动路线（MTT / Zako），空=自动评分。</summary>
    public string Prefer { get; set; } = "";
    /// <summary>
    /// 2026-12-08 CLI --allow-zako：没串流+Sunshine未运行时给 Zako 加权，允许它跑达芬奇。
    /// 默认 false（GUI 稳定路线）；此路线实测成功率低，仅显式打开才生效。
    /// </summary>
    public bool AllowZakoIdle { get; set; }

    /// <summary>
    /// 2026-12-08 通用虚拟显示器串流模式（headless.generic 按钮）。
    /// 在全自动流程之上叠加四件事：①必须管理员 ②配屏后复检三项全过 ③启动前禁亮机卡
    /// ④项目管理器就绪后恢复亮机卡再清屏。虚拟屏路线不写死，走打分制（Prefer 留空）。
    /// 只叠加差异，不复制 LaunchCore 主时序——判据/打分/清理仍只有一份。
    /// </summary>
    public bool GenericStream { get; set; }
}

/// <summary>启动结果，等价 launch-last-result.txt 的字段。</summary>
public sealed class LaunchResult
{
    public string Verdict { get; set; } = "TIMEOUT";
    public double BlackSeconds { get; set; }
    public double ManagerSeconds { get; set; }
    public int WaitLimit { get; set; }
    public string WaitSource { get; set; } = "";
    public string GlDevice { get; set; } = "";
    public bool InteropOk { get; set; }
    public bool FullError { get; set; }
    public bool InitOk { get; set; }
    public bool ManagerReady { get; set; }
    public string VddTarget { get; set; } = "";
    public string Message { get; set; } = "";
    public List<string> Log { get; set; } = new();

    public bool Success => Verdict == "SUCCESS";
}

/// <summary>
/// 启动过程中的外部动作钩子。
/// 默认空实现，让 LaunchCore 能在纯 CLI 下独立跑通；
/// GUI/守卫/清屏接上后由宿主提供实现。这样 LaunchCore 不依赖任何具体 UI 或脚本。
/// </summary>
public interface ILaunchHooks
{
    void Log(string message);
    void ShowBlackScreenNotice(string hint, int countdown);
    void HideNotice();
    void Voice(string text);
    void StartEmergencyGuard();
    void StopEmergencyGuard();
    void StartWatchdog(int hostPid);
    void StartExitGuard(int resolvePid, string target, string deviceId);
    void StopExitGuard();
    /// <summary>执行自动清屏并返回结果（含本次禁用成功的设备 ID，供方法二回滚闭环使用）。</summary>
    CleanResult AutoClean(int delaySeconds);
}

/// <summary>CLI 用的空钩子：只把日志打印到控制台。</summary>
public class ConsoleLaunchHooks : ILaunchHooks
{
    public virtual void Log(string message) => Console.WriteLine(message);
    public void ShowBlackScreenNotice(string hint, int countdown)
    {
        Console.WriteLine($"[黑屏提示] {hint}（{countdown} 秒后启动）");
    }
    public void HideNotice() { }
    public void Voice(string text) { }
    // virtual：宿主层（HostLaunchHooks）可接成真实独立进程；默认空实现可独立测试。
    public virtual void StartEmergencyGuard() { }
    public virtual void StopEmergencyGuard() { }
    public virtual void StartWatchdog(int hostPid) { }
    public virtual void StartExitGuard(int resolvePid, string target, string deviceId) { }
    public virtual void StopExitGuard() { }
    /// <summary>默认空实现：CLI 独立测试不真正清屏，返回"未执行"结果。</summary>
    public virtual CleanResult AutoClean(int delaySeconds) =>
        new CleanResult { Ok = true, Message = "空钩子：未执行自动清屏（CLI 独立测试）" };
}
