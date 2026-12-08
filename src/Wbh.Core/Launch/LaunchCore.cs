using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Wbh.Core.Actions;
using Wbh.Core.Detect;
using Wbh.Core.State;

namespace Wbh.Core.Launch;

/// <summary>
/// 唯一的启动流程。三套旧脚本（launch/auto/quick）和 headless 全部收敛到这里，
/// 差异只用 LaunchOptions 的参数表达，不复制流程。
///
/// 铁律（继承旧脚本的实测踩坑，一个都不能丢）：
///   1. 先切仅屏 -> 启动 -> 等 GL 落算卡 + Launching project manager + 沉降 -> 恢复双屏
///   2. 切屏是异步的，/external 后必须等 4 秒再启动 Resolve（压到 1.2s 会 GL 落错卡）
///   3. 唯一可信的"加载完成"信号是日志的 "Launching project manager"，不是窗口标题
///   4. finally 里无条件 /extend 恢复物理屏，任何异常都不能跳过（否则黑屏卡死）
///   5. 全自动模式配屏失败必须停止，绝不"失败也硬启动"（那会白黑屏一场）
/// </summary>
public static class LaunchCore
{
    private const int SwitchSettleMs = 4000;      // /external 后等主屏真正挪过去
    private const int ManagerSettleSeconds = 8;   // 项目管理器出现后再沉降，确保后续 context 建完
    private const int RestoreSettleMs = 2500;     // /extend 后等物理屏真正回来
    // 2026-12-08 通用虚拟显示器串流模式（用户拍板 C）：项目管理器出现后再等 10 秒，
    // 让 GL / 项目管理器彻底稳定，然后先恢复亮机卡、再清屏（顺序也按用户拍板）。
    private const int GenericManagerDelaySeconds = 10;
    private const int GenericStreamWaitSeconds = 20;   // 通用模式检测到串流时的等待上限（用户 2026-12-08 拍板）
    private const int GenericStreamStableSeconds = 3;  // 停流后拓扑稳定缓冲：连续 3 秒无串流才动手（Sunshine 恢复显示约需 1 秒，撞车会毁独占）

    private static string ResolveLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Blackmagic Design", "DaVinci Resolve", "Support", "logs", "davinci_resolve.log");

    private static string DisplaySwitchPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "DisplaySwitch.exe");

    /// <summary>
    /// 方案①（2026-12-08 用户拍板）：启动前自动备好虚拟屏，做到真·一键。
    /// 复用现有动作实现，绝不复制安装逻辑（CODEBUDDY.md 单一实现约定）：
    ///   1) 未装 MTT  → 调 ActionCatalog 的 display.install.mtt（唯一安装实现）
    ///   2) 装了但禁用 → 调 DisplayCore.EnableDevice（原本的孤儿方法，现接上）
    /// 启用后 MTT 就满足 Plan 门槛，后续 ApplyPlan 会写 count=1 + friendlyname=算卡
    /// 并重启设备重读配置，完成绑卡出屏——判据/打分/场景规则一行都不改。
    /// 2026-12-08：只在显式 prefer=MTT 时才走本备屏流程（无 prefer 不预设任何一块）。
    /// 串流中绝不自动装/启用：属"碰设备"，由调用方的安全门拦截。
    /// 返回 true=可以继续配屏；false=备屏失败，调用方须停止启动（不黑屏）。
    /// </summary>
    private static bool EnsureVddReadyForLaunch(string prefer, Action<string> L)
    {
        // 已有可用屏（任意一块启用即可）则不折腾：交给 ApplyPlan 按场景规则评选。
        DetectReport r = DetectCore.Status();
        bool anyEnabled = r.VirtualDevs.Any(v => (v.Kind == "MTT" || v.Kind == "Zako") && v.Enabled);

        // 2026-12-08 用户拍板：删掉"达芬奇默认优先 MTT"硬规则——裁决时 MTT/Zako 平等。
        // 但"平等裁决"≠"不自动备屏"：全自动的本意就是没屏时自动备一块，不能让用户手动点。
        // 规则拆解：
        //   · 已有任意屏启用 → 不折腾，交给 ApplyPlan 按分数平等选（可能选 Zako）；
        //   · 两块全禁用 + prefer 为空 → 自动启用 MTT 作为唯一可自动准备的候选
        //     （Zako 归 Sunshine，工具箱任何时候都不碰它；这是安全约束，不是"优先 MTT"）；
        //   · 显式 prefer=Zako → 不自动碰任何设备（Sunshine 路线，让 ApplyPlan 自己判）。
        bool preferZako = prefer.Equals("Zako", StringComparison.OrdinalIgnoreCase);
        if (preferZako)
        {
            L("备屏：本次指定 Zako，属 Sunshine 路线，工具箱不自动装/启用设备");
            return true;
        }
        if (anyEnabled)
        {
            L("备屏：已有启用的虚拟屏，不改动设备；由配屏流程按分数平等评选");
            return true;
        }
        // 走到这里：两块都禁用/未装，且未指定 Zako → 自动备 MTT（保住"全自动"）。

        bool mttInstalled = r.VirtualDevs.Any(v => v.Kind == "MTT");
        if (!mttInstalled)
        {
            L("备屏：未检测到 MTT 驱动，自动安装（工具箱自带驱动，无需重装系统）…");
            ActionResult inst = ActionCatalog.Execute("display.install.mtt", confirmed: true);
            foreach (string line in inst.Lines) L("  " + line);
            if (!inst.Ok)
            {
                L("自动安装 MTT 失败：" + inst.Message);
                return false;
            }
            L("备屏：MTT 驱动已自动安装。");
            r = DetectCore.Status(); // 安装后重新取数，设备节点才进枚举
            mttInstalled = r.VirtualDevs.Any(v => v.Kind == "MTT");
        }
        else
        {
            L("备屏：MTT 驱动已安装，无需重装。");
        }

        var mtt = r.VirtualDevs.FirstOrDefault(v => v.Kind == "MTT");
        if (mtt is null)
        {
            L("备屏：安装后仍未枚举到 MTT 设备节点，请几秒后用「检测」复核；本次停止启动。");
            return false;
        }

        if (!mtt.Enabled)
        {
            L("备屏：MTT 设备处于禁用（装完默认不出屏），自动启用以配屏…");
            string enableMsg = DisplayCore.EnableDevice(mtt.InstanceId);
            L("  " + enableMsg);
            if (!enableMsg.StartsWith("已", StringComparison.Ordinal))
            {
                L("备屏：启用 MTT 失败，停止启动（不黑屏）。请用「启用虚拟屏」复核。");
                return false;
            }
            System.Threading.Thread.Sleep(1500); // 等设备在显示拓扑里稳定
            r = DetectCore.Status();
            bool nowEnabled = r.VirtualDevs.Any(v => v.Kind == "MTT" && v.Enabled);
            if (!nowEnabled)
            {
                L("备屏：启用后复核未生效，停止启动（不黑屏）。请用「检测」复核。");
                return false;
            }
            L("备屏：MTT 已启用，接下来由配屏流程绑算卡出屏。");
        }

        // 2026-12-08 用户拍板：两个驱动都自动装（卸载状态时），Zako 装好备用给 Sunshine 串流。
        // 只装不启用（Zako 装完 count=0 待命），且失败不阻断启动——达芬奇仍走 MTT 稳定路线。
        bool zakoInstalled = r.VirtualDevs.Any(v => v.Kind == "Zako");
        if (!zakoInstalled)
        {
            L("备屏：未检测到 Zako 驱动，自动安装（备用给串流；装完默认不出屏）…");
            ActionResult zakoInst = ActionCatalog.Execute("display.install", confirmed: true);
            foreach (string line in zakoInst.Lines) L("  " + line);
            L(zakoInst.Ok
                ? "备屏：Zako 驱动已安装（不出屏待命，不参与本次达芬奇配屏）。"
                : "备屏：Zako 自动安装未成功（" + zakoInst.Message + "）；不影响本次 MTT 启动。");
        }
        else
        {
            L("备屏：Zako 驱动已安装，无需重装。");
        }
        return true;
    }

    /// <summary>
    /// 点击启动前检测达芬奇当前状态，防止"播放中手滑再点 → 旧进程被杀、白等 90 秒"。
    /// 四态判据：进程在不在 + LaunchActive 标志 + 达芬奇日志尾部有无就绪/错误信号。
    /// 全部只读，不碰进程、不碰屏幕。
    /// </summary>
    public enum ResolveState
    {
        NotRunning,        // 没开 → 正常启动
        Starting,          // 本次启动流程还在跑 → 拒绝
        RunningWithError,  // 开着但日志有 FULL/GL 错卡 → 允许重启（提示原因）
        RunningHealthy,    // 开着且主界面就绪 → 拒绝，避免误杀正在播放
    }

    public sealed record ResolveStateInfo(ResolveState State, string Detail);

    public static ResolveStateInfo CheckResolveState()
    {
        // 启动中：标志 + PID 双重校验。
        // 旧版本写死 "active"，进程异常退出（强关窗口 / 达芬奇手动退出打断流程）后
        // 标志成孤儿，退出软件重进也清不掉 → 永远 Starting、启动被拒。
        // 现在标志带 PID：只有当它属于当前进程（本次启动自己写的、还没走到 finally）才算 Starting；
        // 否则一律视为上个会话遗留的孤儿标志，清掉放行。老格式 "active" 无 PID → 同样清掉。
        if (WbhState.Exists(WbhState.LaunchActive))
        {
            if (WbhState.PidMatches(WbhState.LaunchActive, Environment.ProcessId))
                return new ResolveStateInfo(ResolveState.Starting, "启动流程进行中（本次启动尚未结束）");
            WbhState.Remove(WbhState.LaunchActive); // 孤儿标志：不属于当前进程，安全清除
        }

        Process[] procs = Process.GetProcessesByName("Resolve");
        if (procs.Length == 0)
            return new ResolveStateInfo(ResolveState.NotRunning, "达芬奇未运行");
        foreach (Process p in procs) p.Dispose();

        // 进程在：读日志尾部判健康度（与启动就绪判据同源）
        string log = "";
        try
        {
            if (File.Exists(ResolveLogPath))
            {
                using var fs = new FileStream(ResolveLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Seek(Math.Max(0, fs.Length - 64 * 1024), SeekOrigin.Begin); // 尾部 64KB
                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                log = sr.ReadToEnd();
            }
        }
        catch { /* 读不到日志按"开着但不健康"处理，保守允许重启 */ }

        bool hasFatal = log.Contains("GPU memory is full", StringComparison.OrdinalIgnoreCase)
                        || log.Contains("FULL_ERROR", StringComparison.OrdinalIgnoreCase);
        if (hasFatal)
            return new ResolveStateInfo(ResolveState.RunningWithError, "达芬奇在运行，但日志有 FULL/显存不足错误");

        bool ready = log.Contains("Launching project manager", StringComparison.OrdinalIgnoreCase)
                     || log.Contains("OpenGL interop was initialized", StringComparison.OrdinalIgnoreCase);
        return ready
            ? new ResolveStateInfo(ResolveState.RunningHealthy, "达芬奇在运行且主界面/GL 已就绪，可能正在播放")
            : new ResolveStateInfo(ResolveState.RunningWithError, "达芬奇在运行，但未检测到就绪信号（可能卡在启动阶段）");
    }

    public static LaunchResult Run(LaunchOptions options, ILaunchHooks hooks)
    {
        var result = new LaunchResult();

        // 无头串流：Sunshine 独占模式已备好虚拟屏，工具箱绝不碰显示拓扑。
        // 2026-12-08 修复：旧版无条件 /external + /extend 打断 Sunshine 独占，
        // 触发它反复销毁/重建虚拟屏——平板显示"独占"，主机却变"拓展"。
        bool headless = options.Mode == "Headless";
        // 2026-12-08 实验（用户指定）：headless.mtt 走 /external 切屏，让物理屏在启动瞬间
        // 离线，GL context 才能落在绑算卡的 MTT 屏上（10:25 实测：不切屏 → GL 回落 RX580）。
        // Zako 路线（headless.zako / launch.headless）完全不碰显示拓扑，保持 Sunshine 独占。
        bool headlessMtt = headless && options.Prefer.Equals("MTT", StringComparison.OrdinalIgnoreCase);

        void L(string m)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + m;
            result.Log.Add(line);
            hooks.Log(line);
        }

        WaitLimit limit = LaunchTiming.Resolve(options.WaitSeconds);
        result.WaitLimit = limit.Seconds;
        result.WaitSource = limit.Source;

        // ---- 预览模式：只显示提示，不碰屏幕/Resolve ----
        if (options.Preview)
        {
            L("预览模式：即将显示黑屏前倒计时提示（不碰屏幕/Resolve）");
            hooks.ShowBlackScreenNotice(BlackScreenHint(0), 5);
            hooks.Voice("注意，达芬奇即将启动，物理屏幕会短暂黑屏，这是正常现象，请不要关机");
            L("黑屏提示预览 5 秒（不切屏、不启动 Resolve）");
            Thread.Sleep(5000);
            hooks.HideNotice();
            result.Verdict = "PREVIEW";
            result.Message = "预览结束";
            return result;
        }

        // ---- 四态拦截：防止播放中手滑再点，旧进程被杀白等 90 秒 ----
        // 放在 Core 入口（不是 GUI 层），GUI 和 CLI 两条路径都受保护，判据只有一份。
        ResolveStateInfo state = CheckResolveState();
        if (state.State is ResolveState.Starting or ResolveState.RunningHealthy)
        {
            result.Verdict = "ALREADY-RUNNING";
            result.Message = state.State == ResolveState.Starting
                ? $"已取消：{state.Detail}。请勿重复点击，等本次启动结束。"
                : $"已取消：{state.Detail}。为避免打断正在播放的项目，本次不重启；如确需重启，请先正常退出达芬奇再点启动。";
            L(result.Message);
            return result;
        }
        if (state.State == ResolveState.RunningWithError)
            L("检测到上次达芬奇异常（" + state.Detail + "），本次将关闭旧进程重新初始化。");

        // ---- 硬件前提 ----
        DetectReport report = DetectCore.Status();
        string compute = report.ComputeGpu.FirstOrDefault(g => g.IsCompute)?.Name ?? "";
        if (!report.Topology.Ready || string.IsNullOrEmpty(compute))
        {
            result.Verdict = "TOPOLOGY-NOT-SUPPORTED";
            result.Message = "硬件结构不满足或找不到算力卡，已停止启动（不黑屏、不硬启）";
            L(result.Message);
            return result;
        }
        L($"硬件结构 OK：显示卡 {string.Join("/", report.Topology.DisplayGpus)}；算卡 {compute}");

        // ---- 通用虚拟显示器串流模式：B 拍板=必须管理员，非管理员直接拒绝整个流程 ----
        // 禁/启亮机卡要改设备状态，非管理员一定失败；前置拒绝，别等到禁卡那步才报错。
        bool generic = options.GenericStream;
        if (generic && !report.IsAdmin)
        {
            result.Verdict = "NOT-ADMIN";
            result.Message = "通用串流模式需要管理员权限（要禁/启亮机卡）。请右键以管理员身份运行工具箱后重试。";
            L(result.Message);
            LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
            return result;
        }
        if (generic)
        {
            L("通用串流模式：管理员权限 OK；虚拟屏路线由打分制决定（不写死 MTT/Zako）");
        }

        // 串流状态只算一次，下面的通用模式专属门 + 后面的通用串流安全门共用。
        StreamSafety safety = DisplaySafety.Check();

        // ---- 通用串流模式专属门：串流中先提示+等待，停了就自动继续（2026-12-08 用户拍板）----
        // 根因（14:10 实测）：通用模式禁亮机卡 + /external 抢了 Sunshine 正在用的显示拓扑，
        // 抓屏源 RX580 被禁 → Sunshine 会话中断 → 拓扑重建 → 达芬奇启动瞬间无有效屏 → GL 落 WARP。
        // 改版 Sunshine 无 Web API 停流端点（/api/cancel=444），工具箱无法主动停流，
        // 故策略：提前告知用户 → 等待最多 20 秒 → 一旦 Sunshine/UU 都不在串流就自动继续；
        // 20 秒内没停才放弃（物理屏未黑、达芬奇未启、亮机卡未禁，安全退出）。
        // 注意：通用模式是 Mode=Auto，下面通用串流安全门的 !options.Auto 分支拦不到它，必须单独处理。
        if (generic && DisplaySafety.AnyStreamActive(out string streamWho))
        {
            L("■ 通用串流模式：检测到串流占用（" + streamWho + "），需要你先停掉串流。");
            L("  原因：本模式要禁亮机卡 + /external 独占，会抢掉串流正在用的显示拓扑；");
            L("  实测串流中被抢会导致达芬奇 GL 回落到微软基础显示（假启动）。");
            L($"  → 请在客户端(Moonlight/UU)手动停止串流；我会等待最多 {GenericStreamWaitSeconds} 秒，");
            L("    一旦检测到串流结束，我会再等 3 秒让显示拓扑稳定（避免和 Sunshine 恢复显示撞车），");
            L("    然后自动重新给 MTT/Zako 虚拟屏绑定计算卡，继续禁亮机卡 + 独占 + 启动达芬奇，全程无需再点。");

            var waitSw = System.Diagnostics.Stopwatch.StartNew();
            bool cleared = false;
            int lastTick = -1;
            int stableSec = 0;
            // 2026-12-08 14:49 实测：Sunshine 停流时会执行"恢复显示设备设置/显示设备配置已恢复"，
            // 工具箱检测到"没串流"立刻冲进去禁卡+/external，两套系统同时改拓扑 → 独占被冲掉、物理屏没黑。
            // 修正：检测到无串流后必须连续稳定 GenericStreamStableSeconds 秒才动手，给 Sunshine 恢复留缓冲。
            int totalLimit = GenericStreamWaitSeconds + GenericStreamStableSeconds;
            while (waitSw.Elapsed.TotalSeconds < totalLimit)
            {
                Thread.Sleep(1000);
                int sec = (int)waitSw.Elapsed.TotalSeconds;
                if (sec != lastTick) { lastTick = sec; }
                if (!DisplaySafety.AnyStreamActive(out _))
                {
                    stableSec++;
                    L($"  串流已停，等待拓扑稳定 {stableSec}/{GenericStreamStableSeconds} 秒（防止和 Sunshine 恢复显示撞车）…");
                    if (stableSec >= GenericStreamStableSeconds) { cleared = true; break; }
                }
                else
                {
                    if (stableSec > 0) L("  检测到串流又出现，稳定计数清零，继续等待…");
                    stableSec = 0;
                    L($"  等待串流结束… {sec}/{GenericStreamWaitSeconds} 秒");
                }
            }

            if (cleared)
            {
                L($"✓ 串流已结束且拓扑稳定（等待 {waitSw.Elapsed.TotalSeconds:F0} 秒）。");
                safety = DisplaySafety.Check(); // 刷新串流状态，供后面的通用串流安全门复用

                // 串流停止时 Sunshine 会恢复显示拓扑（日志："正在恢复显示设备设置"），
                // 可能把虚拟屏的绑卡声明冲掉。用户拍板：停流后显式重新给 MTT/Zako 绑计算卡。
                // 复用现有 BindMttOnly / BindZakoOnly（判据/写入都在 DisplayCore，不另造）。
                // 注意：这步只写绑定声明 + 让 MTT 待命；真正出屏交给后面的 ApplyPlan，
                // 所以这里失败只警告不中止（ApplyPlan 会再试完整配屏）。
                L("→ 串流已停，正在重新给 MTT / Zako 虚拟屏绑定计算卡（防止 Sunshine 恢复拓扑冲掉绑卡）…");
                var mttBind = DisplayCore.BindMttOnly(apply: true);
                foreach (string s in mttBind.Steps) L("  " + s);
                L("  MTT 重新绑定：" + mttBind.Message);
                var zakoBind = DisplayCore.BindZakoOnly(apply: true);
                foreach (string s in zakoBind.Steps) L("  " + s);
                L("  Zako 重新绑定：" + zakoBind.Message);
                if (!mttBind.Ok && !zakoBind.Ok)
                    L("  ⚠ 两块屏重新绑定都未成功，后面的配屏流程会再试一次；若仍失败请查上面日志。");
                L("✓ 重新绑定完成，继续通用串流流程（禁亮机卡 → 独占 → 启动达芬奇）。");
            }
            else
            {
                result.Verdict = "GENERIC-STREAM-TIMEOUT";
                result.Message = $"等待 {totalLimit} 秒后串流仍未稳定停止，已放弃启动（物理屏未黑、达芬奇未启、亮机卡未禁）。"
                    + "请手动停止串流后，再点一次「通用虚拟显示器串流模式」。";
                L("✗ " + result.Message);
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }
        }

        if (report.Resolve.Count == 0)
        {
            result.Verdict = "NO-RESOLVE";
            result.Message = "找不到 Resolve.exe，已停止启动";
            L(result.Message);
            return result;
        }
        string resolveExe = report.Resolve[0];
        L($"Resolve.exe = {resolveExe}");

        // ---- 串流安全门：Sunshine 真在串流会改变显示拓扑，可能中断会话 ----
        // safety 已在通用模式专属门前算好（见上方），这里直接复用。
        if (safety.Streaming)
        {
            L($"检测到活动串流会话（{safety.Client}）：接管 Zako 会中断当前串流；达芬奇退出后会自动交还");
            if (!options.Auto)
            {
                result.Verdict = "CANCELLED-STREAM";
                result.Message = "检测到串流且非全自动模式，已取消";
                return result;
            }
        }
        else
        {
            L($"Sunshine 无活动串流会话（{safety.Reason}）：不影响本次启动");
        }

        // ---- 配屏：确保驱动就位 + 绑卡出屏（这是 Detect/Display Core 的能力，不重写）----
        // 无头串流例外：Sunshine 独占已建好虚拟屏，工具箱绝不碰 Zako（碰了就毁独占→720p拓展）。
        // 2026-12-08 修复：之前无头也走 ApplyPlan，串流判据修好后 Zako 被场景否决、
        // MTT 又没装 → plan.Ok=false → 直接 return，达芬奇根本没启动（用户实测 3.8 秒退出）。
        // 正确做法：无头只做只读校验——有一块已出屏的虚拟屏就够了，不配屏、不改设备。
        if (headless)
        {
            // 2026-12-08 用户拍板 A：headless.mtt 用我们自己的 MTT 驱动，串流中碰它不影响
            // Sunshine（Zako 才归 Sunshine 独占）。所以 MTT 路线和 Zako 路线必须分开：
            //   · Prefer=MTT（headless.mtt 按钮）→ 自动备屏 + ApplyPlan 绑算卡出屏，
            //     但不切屏（下面主时序里 headless 跳过 /external），保持 Sunshine 独占；
            //   · 其余（headless.zako / launch.headless）→ 原只读校验，绝不碰 Zako。
            if (headlessMtt)
            {
                // 复用与非 headless 完全相同的备屏+配屏逻辑，不复制第二份判据。
                if (!EnsureVddReadyForLaunch("MTT", L))
                {
                    result.Verdict = "VDD-NOT-READY";
                    result.Message = "无头 MTT 自动备屏失败，已停止启动（不黑屏）。详见上方步骤。";
                    L(result.Message);
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }
                DisplayResult mttPrep = DisplayCore.ApplyPlan("MTT", apply: true);
                foreach (string a in mttPrep.Steps) L("  " + a);
                if (!mttPrep.Ok)
                {
                    result.Verdict = "VDD-NOT-READY";
                    result.Message = "无头 MTT 配屏失败：" + mttPrep.Message;
                    L(result.Message);
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }
                result.VddTarget = "MTT";
                L("无头 MTT：已启用 MTT 并绑算卡出屏（不切屏，Sunshine 独占不动）");
            }
            else
            {
                DetectReport hReport = DetectCore.Status();
                var onScreenVdd = hReport.VirtualDevs.FirstOrDefault(v =>
                    (v.Kind == "Zako" || v.Kind == "MTT") && v.Enabled);
                if (onScreenVdd is null)
                {
                    result.Verdict = "VDD-NOT-READY";
                    result.Message = "无头模式需要一块已启用的虚拟屏（Sunshine 独占会建好 Zako）。请先在平板端开启串流，再点无头启动。";
                    L(result.Message);
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }
                result.VddTarget = onScreenVdd.Kind;
                L($"无头模式：不配屏（Sunshine 已备好 {onScreenVdd.Kind} 虚拟屏），工具箱只启动达芬奇");
            }
        }
        else
        {
            // 方案①：自动备屏（没装 MTT 自动装、装了禁用自动启用）——真·一键。
            // 串流中跳过备屏是针对 Zako 的保护（Zako 归 Sunshine，碰了断流/毁独占）。
            // 2026-12-08 修（通用模式实测 bug）：通用模式 prefer 为空走的是 MTT 路线，
            // MTT 是我们自己的、串流中可碰（源码 317 行既有结论），不该被这条跳过。
            // 之前串流中跳过 → MTT 仍禁用 → ApplyPlan 门槛否决 → 报"回主页手动启用MTT"，
            // 与"全自动"矛盾。现改为：通用模式串流中也备屏；其余模式保持原跳过规则。
            bool skipPrepForStream = safety.Streaming && !generic;
            if (!skipPrepForStream && !EnsureVddReadyForLaunch(options.Prefer, L))
            {
                result.Verdict = "VDD-NOT-READY";
                result.Message = "自动备屏失败，已停止启动（物理屏没黑、达芬奇没启）。详见上方步骤。";
                L(result.Message);
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }

            DisplayResult prep = DisplayCore.ApplyPlan(options.Prefer, apply: true, allowZakoIdle: options.AllowZakoIdle);
            foreach (string a in prep.Steps) L("  " + a);
            if (!prep.Ok)
            {
                // 2026-12-08 修复：之前只有 Auto 模式才 return，Normal 设了 VDD-NOT-READY
                // 却继续黑屏启动（还打印"虚拟屏已就绪"自相矛盾），实测白黑屏 100 秒 +
                // GL 落回亮机卡 → 假 FULL。用户拍板：所有非无头模式统一拒绝。
                result.Verdict = "VDD-NOT-READY";
                result.Message = "虚拟屏没准备好：" + prep.Message;
                L(result.Message);
                L("物理屏没黑、达芬奇没启动。按上面那条的「下一步」处理后再点启动即可，无需改任何设置。");
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }
            result.VddTarget = prep.Message.Contains("Zako") ? "Zako" : "MTT";
            L($"虚拟屏已就绪：{prep.Message}");
        }

        // ---- 通用串流模式：阶段4 启动前复检 + 阶段5 禁亮机卡 ----
        // 用户拍板顺序：4 复检 → 5 禁卡。复检失败时亮机卡还没禁，直接中止、无需恢复兜底。
        // D（复检严格度，我拍板）：目标虚拟屏「已启用 + 绑的是算卡 + 已出屏」三项全过才放行。
        // 判据全部复用 DetectCore.Status() 的现成字段，不在这里另写一套检测。
        bool needRestoreGpu = false;
        if (generic)
        {
            DetectReport gv = DetectCore.Status();
            string targetKind = result.VddTarget;
            VirtualDeviceInfo? vd = gv.VirtualDevs.FirstOrDefault(
                v => v.Kind == targetKind && v.Enabled && v.Problem == 0);
            VddConfig? cfg = targetKind == "MTT" ? gv.MttConfig : gv.ZakoConfig;
            bool boundCompute = cfg is not null
                && gv.ComputeGpu.Any(g => g.IsCompute && !string.IsNullOrEmpty(g.Name)
                    && cfg.FriendlyName.Contains(g.Name, StringComparison.OrdinalIgnoreCase));
            bool onScreen = cfg is not null && cfg.Count == "1";

            L($"通用模式复检：目标={targetKind} 启用={(vd is not null)} 绑算卡={boundCompute} 已出屏={onScreen}");
            if (vd is null || !boundCompute || !onScreen)
            {
                result.Verdict = "GENERIC-PRECHECK-FAIL";
                result.Message = "通用串流模式复检未过：虚拟屏必须已启用、绑的是算卡、且已出屏。此时亮机卡未禁，可直接重试。";
                L(result.Message);
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }

            // 阶段5：禁亮机卡（高副作用）。复用 PhysicalGpuCore.Disable，返回值语义已修好。
            L("通用串流模式：禁用亮机卡（让启动瞬间只剩算卡屏）…");
            var gpuOp = Wbh.Core.Detect.PhysicalGpuCore.Disable("display");
            foreach (string s in gpuOp.Steps) L("  " + s);
            if (!gpuOp.Ok)
            {
                // 禁卡失败 = 没改成，亮机卡仍是启用态，无需回滚，直接中止。
                result.Verdict = "GENERIC-DISPLAY-GPU-FAIL";
                result.Message = "禁用亮机卡失败，已停止启动（未黑屏、未启动达芬奇）：" + gpuOp.Message;
                L(result.Message);
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }
            needRestoreGpu = true;
            L("亮机卡已禁用，接下来进入启动时序（全程在 try 内，finally 保证恢复）");
        }

        // ---- 绑卡提示（所有启动模式共用）----
        // 用户要求：把日志里才有的"哪个虚拟屏绑了什么卡"摆到前端启动过程页。
        // 配屏后才读实际状态（普通模式 ApplyPlan 刚写过 friendlyname），只读、不阻止启动。
        // 绑错卡 = 达芬奇 GL context 落到显示卡 → 假 FULL / GL_ON_WRONG_GPU，必须让用户看见。
        LogBindingStatus(result.VddTarget, L);

        // ---- 主时序 ----
        long logOffset = GetLogLength();
        var blackStart = DateTime.Now;
        string glDevice = "";
        bool interopOk = false, fullError = false, initOk = false, managerReady = false;
        double managerSeconds = 0;
        int resolvePid = 0;
        string deviceId = "";

        // BUG 防护：finally 无条件用 blackStart 算黑屏秒数。先给安全初值，
        // 再在启动那一刻用真实时间覆盖，避免异常时 finally 抛错导致恢复物理屏不执行。
        DateTime restoreStart = DateTime.Now;

        try
        {
            // 黑屏前真实等待，不是只弹 UI：给用户看清进度页 + 倒计时的时间。
            // 之前 ShowBlackScreenNotice 后紧跟 HideNotice 再立刻切屏，等于没有等待——
            // 用户还没反应过来就黑屏了（用户明确要求"黑屏等待逻辑要真的存在"）。
            const int blackCountdown = 5;
            if (headless)
            {
                hooks.ShowBlackScreenNotice("无头串流：达芬奇即将在虚拟屏启动，请保持平板端串流连接，勿关工具箱", blackCountdown);
                hooks.Voice("达芬奇即将在虚拟屏启动，请保持平板串流连接，不要关闭工具箱");
            }
            else
            {
                hooks.ShowBlackScreenNotice(BlackScreenHint(limit.Seconds), blackCountdown);
                hooks.Voice("注意，达芬奇即将启动，物理屏幕会短暂黑屏，请不要关机");
            }
            L($"黑屏倒计时 {blackCountdown} 秒（进度页已展开，请勿重复点击）");
            for (int c = blackCountdown; c > 0; c--)
            {
                Thread.Sleep(1000);
                L($"  {c}…");
            }
            hooks.HideNotice();

            // GL 落点在进程启动瞬间固化：旧实例不清就 Start-Process 只会激活旧窗口，
            // GL 永远停在旧卡上。必须先关旧 Resolve（首页第一步就是 Stop-Resolve）。
            if (StopResolve()) L("已关闭旧的 Resolve 进程（确保 GL 重新落点）");

            // 带 PID 写标志：下次启动时用 PidMatches 校验归属，旧会话遗留的孤儿标志自动清除。
            WbhState.WritePidFlag(WbhState.LaunchActive, Environment.ProcessId);
            // 看门狗 RunWatchdog 每轮检查 SessionGuards：标志不存在就立刻 break 自杀。
            // 之前只有手动 guard.on 才写它，启动路径从不写 → 看门狗启动 1 秒内自杀，
            // "强关窗口后自动收守卫"这道兜底形同虚设。这里补上，让看门狗活到宿主退出。
            WbhState.Write(WbhState.SessionGuards, "session " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            hooks.StartEmergencyGuard();
            hooks.StartWatchdog(Environment.ProcessId);

            restoreStart = DateTime.Now;
            if (headless && !headlessMtt)
            {
                // Zako 无头：Sunshine 独占已把虚拟屏设为主屏、物理屏关掉。
                // 这里再 /external 就是抢它的拓扑，必然冲突。什么都不做。
                L("无头串流：不切屏（Sunshine 独占已备好虚拟屏，工具箱不碰显示拓扑）");
            }
            else
            {
                // 非无头 或 headless.mtt：/external 让物理屏离线，启动瞬间只剩虚拟屏。
                // headless.mtt 实验原因：10:25 实测绑卡全对但不切屏 → GL 仍回落 RX580。
                L(generic
                    ? "通用串流模式：进入独占（DisplaySwitch /external，物理屏离线、虚拟屏成唯一屏；等 4 秒稳定后再启动达芬奇）"
                    : headlessMtt
                    ? "无头 MTT：DisplaySwitch /external（物理屏离线，让 GL 落绑算卡的 MTT 屏）"
                    : "DisplaySwitch /external（物理屏离线，只剩虚拟屏）");
                RunDisplaySwitch("/external");
                Thread.Sleep(SwitchSettleMs);
            }

            L("starting Resolve");
            using var proc = Process.Start(new ProcessStartInfo(resolveExe) { UseShellExecute = true });
            if (proc is null)
            {
                result.Verdict = "START-FAILED";
                result.Message = "启动 Resolve 失败";
                return result;
            }
            resolvePid = proc.Id;
            L($"Resolve PID = {resolvePid}");

            if (!string.IsNullOrEmpty(result.VddTarget))
            {
                WbhState.WritePidFlag(
                    result.VddTarget == "MTT" ? WbhState.MttActive : WbhState.ZakoActive,
                    resolvePid, deviceId);
                L($"已标记占用：{result.VddTarget}（PID={resolvePid}）");
                hooks.StartExitGuard(resolvePid, result.VddTarget, deviceId);
            }

            var sw = Stopwatch.StartNew();
            var deadline = DateTime.Now.AddSeconds(limit.Seconds);
            DateTime? settleStart = null;
            int nextVoice = 12;

            while (DateTime.Now < deadline)
            {
                string chunk = ReadNewLog(ref logOffset);

                Match m = Regex.Match(chunk, @"Initialized OpenGL[^\r\n]*device '([^']+)'");
                if (m.Success && string.IsNullOrEmpty(glDevice))
                {
                    glDevice = m.Groups[1].Value;
                    L("GL_LANDED_ON = " + glDevice);
                    // 实时日志区：GL 一落点就推人话红/绿（数据此时已产生，不必等结束）
                    (_, string glHuman) = JudgeGl(glDevice, report.Topology.ComputeGpus);
                    L(glHuman);
                }

                if (chunk.Contains("OpenGL interop was initialized", StringComparison.OrdinalIgnoreCase) && !interopOk)
                {
                    interopOk = true;
                    L("INTEROP = initialized");
                }
                if (chunk.Contains("cudaErrorOperatingSystem", StringComparison.OrdinalIgnoreCase)
                    || chunk.Contains("GPU memory is full", StringComparison.OrdinalIgnoreCase))
                {
                    fullError = true;
                    L("FULL_ERROR detected in log");
                }
                if (Regex.IsMatch(chunk, @"shared OpenGL context for this thread \(4 total\)") && !initOk)
                {
                    initOk = true;
                    L("GL_READY (4 GL contexts)");
                }

                // 唯一可信的"加载完成"信号：MainWindowTitle 是假信号（启动画面就有标题）
                if (chunk.Contains("Launching project manager", StringComparison.OrdinalIgnoreCase) && !managerReady)
                {
                    managerReady = true;
                    settleStart = DateTime.Now;
                    managerSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
                    L($"PROJECT_MANAGER_READY（主界面已加载，用时 {managerSeconds} 秒，再沉降 {ManagerSettleSeconds} 秒）");
                    if (generic) L($"通用串流模式：项目管理器已就绪，将再等 {GenericManagerDelaySeconds} 秒后恢复亮机卡 + 清屏（用户拍板 C）");
                }
                // 通用模式：项目管理器出现后按用户拍板 C 等 10 秒（不是默认的 8 秒）再进 finally 恢复。
                int settleSeconds = generic ? GenericManagerDelaySeconds : ManagerSettleSeconds;
                if (managerReady && settleStart is { } s
                    && (DateTime.Now - s).TotalSeconds >= settleSeconds)
                {
                    L("INIT_COMPLETE（项目管理器就绪 + 沉降完成）");
                    break;
                }

                if (sw.Elapsed.TotalSeconds >= nextVoice)
                {
                    string phase = managerReady ? "（沉降中）" : initOk ? "（GL就绪，等主界面）" : "";
                    L($"已等待 {(int)sw.Elapsed.TotalSeconds} 秒{phase}");
                    nextVoice += 18;
                }
                Thread.Sleep(500);
            }
            sw.Stop();
        }
        catch (Exception ex)
        {
            L("异常：" + ex.Message);
        }
        finally
        {
            // 最高优先级：恢复物理屏。单独 try 兜底，任何异常都不能让它缺席（否则黑屏卡死）
            result.BlackSeconds = Math.Round((DateTime.Now - restoreStart).TotalSeconds, 1);

            if (headless && !headlessMtt)
            {
                // Zako 无头：物理屏本来就不该出现。/extend 会把它接回来变拓展，
                // 同时把达芬奇窗口搬离虚拟屏——平板立刻丢画面。两步都必须跳过。
                L("无头串流：不恢复物理屏、不搬窗口（保持 Sunshine 独占，画面留给平板）");
            }
            else
            {
                // headless.mtt 实验：既然启动时 /external 切了物理屏，这里必须 /extend 恢复，
                // 否则用户物理屏一直黑（违反 finally 无条件恢复铁律）。
                if (headlessMtt) L("无头 MTT：恢复物理屏（启动时切过屏，这里必须接回）");
                L(generic
                    ? "通用串流模式：关闭独占、归还物理屏（DisplaySwitch /extend）"
                    : "DisplaySwitch /extend（恢复物理屏）");
                try { RunDisplaySwitch("/extend"); }
                catch (Exception ex) { L("恢复物理屏失败，请按 Ctrl+Shift+Alt+Q 紧急恢复：" + ex.Message); }

                Thread.Sleep(RestoreSettleMs);

                // headless.mtt：画面要留给平板，物理屏接回即可，绝不把达芬奇窗口搬走。
                if (headlessMtt)
                {
                    L("无头 MTT：不搬窗口（画面留给平板/串流端）");
                }
                else
                {
                    // 窗口归位（老板本逻辑）：/extend 只接回物理屏，不会自动搬已打开的窗口，
                    // 达芬奇会留在虚拟屏上。这里按 EDID 识别物理屏后用 SetWindowPos 搬过去。
                    // 只搬位置不碰 GL context（启动瞬间已固化，之后搬回仍稳定）。
                    L("检查达芬奇窗口位置并归位到物理屏…");
                    try
                    {
                        WindowRelocator.Result reloc = WindowRelocator.MoveToPhysical("Resolve");
                        L(reloc.Ok
                            ? $"窗口归位完成：目标 {reloc.Monitor}（{reloc.Adapter}），搬动 {reloc.Moved} 个，本就在物理屏 {reloc.Already} 个"
                            : $"窗口归位未完全成功：{(string.IsNullOrEmpty(reloc.Reason) ? "未找到达芬奇窗口或识别物理屏失败" : reloc.Reason)}（不影响 GL/假 FULL 判定）");
                    }
                    catch (Exception ex) { L("窗口归位异常（不影响启动）：" + ex.Message); }
                }
            }

            // 通用串流模式：恢复亮机卡（用户拍板 C：项目管理器就绪 + 沉降后执行）。
            // 此时达芬奇已在跑，但启用是安全方向，PhysicalGpuCore.Enable 无达芬奇运行门。
            // 恢复失败必须报警 + 留 flag，让用户能手动点「启用亮机卡」兜底，绝不能静默。
            if (needRestoreGpu)
            {
                L("通用串流模式：恢复亮机卡…");
                var restoreOp = Wbh.Core.Detect.PhysicalGpuCore.Enable("display");
                foreach (string s in restoreOp.Steps) L("  " + s);
                if (restoreOp.Ok)
                {
                    L("亮机卡已恢复");
                    WbhState.Remove("generic-display-gpu-pending");
                }
                else
                {
                    WbhState.Write("generic-display-gpu-pending", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    L("⚠ 恢复亮机卡失败，已留标志 generic-display-gpu-pending。请手动点「启用亮机卡」恢复物理屏！");
                    L("  " + restoreOp.Message);
                }
            }

            hooks.HideNotice();

            WbhState.Remove(WbhState.LaunchActive);
            hooks.StopEmergencyGuard();
        }

        // ---- 判定（判据与实时预警共用 JudgeGl，杜绝两处漂移）----
        (bool glOnCompute, string glHumanFinal) = JudgeGl(glDevice, report.Topology.ComputeGpus);

        result.GlDevice = glDevice;
        result.InteropOk = interopOk;
        result.FullError = fullError;
        result.InitOk = initOk;
        result.ManagerReady = managerReady;
        result.ManagerSeconds = managerSeconds;

        result.Verdict = initOk && glOnCompute && !fullError ? "SUCCESS"
            : initOk && !glOnCompute ? "GL_ON_WRONG_GPU"
            : fullError ? "FULL_ERROR"
            : "TIMEOUT";

        // ---- 历史 + 耗时固化（只有真正成功才写）----
        LaunchTiming.AppendHistory(result.Verdict, managerSeconds, glDevice, options.Mode);
        if (result.Verdict == "SUCCESS" && managerReady && managerSeconds > 0)
        {
            LaunchTiming.SaveSuccess(managerSeconds, result.Verdict, glDevice, out int wait);
            L($"已固化本机加载耗时：实测 {managerSeconds} 秒 → 后续超时上限 {wait} 秒");
        }

        // ---- 自动清屏（成功/失败都清；省心模式留给自己的两段式清理）----
        // 2026-12-08 用户拍板：删掉 result.Success 门槛。全自动/普通模式明确承诺清理虚拟屏，
        // 失败（GL_ON_WRONG_GPU / FULL_ERROR / TIMEOUT）也必须禁用，不再"失败保留现场"。
        // 诊断现场不靠虚拟屏：判定后 LaunchTiming.AppendHistory 已把 verdict / GL 落点 / 耗时
        // 写进 launch-history.jsonl，日志里也有完整步骤，清屏不会丢任何诊断信息。
        // headless.mtt 虽属 Headless（NoAutoClean=true 名单），走我们自己的 MTT 路线——
        // 启动前刚 EnableDevice，结束后必须禁用收回（否则虚拟屏常驻不关）。
        // Zako 无头（headless.zako / launch.headless）仍不清：Zako 归 Sunshine，清了毁独占。
        // ClearVirtual 对 MTT 是"恢复 default + 禁用设备"，对 Zako 有串流保护会跳过，安全。
        bool shouldAutoClean = !options.NoAutoClean || headlessMtt;
        if (shouldAutoClean)
        {
            L(generic
                ? "通用串流模式：亮机卡已在 finally 恢复，现在清虚拟屏（顺序按用户拍板 C：先恢复卡、再清屏）"
                : headlessMtt
                ? "无头 MTT：启动结束后禁用 MTT 虚拟屏（诊断已写历史，Zako 不受影响）"
                : result.Success
                    ? "播放就绪后自动清虚拟屏（诊断已写历史，清屏不影响本次播放）"
                    : $"启动未成功（{result.Verdict}），按约定仍清虚拟屏（诊断已写历史，可查 launch-history.jsonl）");
            hooks.AutoClean(12);
        }

        // 就绪判据参与结果呈现：GL 落对卡且无 FULL 错误 = 可用，
        // 但主界面日志没出现 "Launching project manager" 时要如实提示，
        // 不能笼统说"启动完成"——这正是"假 FULL/假成功"最容易骗到人的地方。
        result.Message = result.Success
            ? (managerReady
                ? "启动完成（主界面已就绪），请进项目点播放确认不弹 FULL 且画面在动"
                : "启动基本完成（GL 已落到算卡、无 FULL 错误），但未检测到主界面就绪日志；请手动确认 Resolve 主界面已打开，再点播放")
            : $"启动未完全成功（{result.Verdict}），请查看日志";
        L("=== RESULT ===");
        L($"VERDICT={result.Verdict}  BLACK_SECONDS={result.BlackSeconds}  MANAGER_SEC={result.ManagerSeconds}");
        // 结果页定论：GL 落点人话（红/绿由前端按 ✓/⚠ 前缀分色）
        L("GL 落点结论：" + glHumanFinal);
        L(result.Message);
        return result;
    }

    /// <summary>
    /// GL 落点唯一判据：给达芬奇日志解析出的设备名 + 本机算卡列表，判是否落在算卡上，
    /// 并生成人话文案。循环内即时预警、末尾汇总判定共用这一份，杜绝两处判据漂移。
    /// 判据沿用原 413-429 行：算卡短名匹配，NVIDIA 且非 AMD/Intel 兜底。
    /// </summary>
    private static (bool OnCompute, string Human) JudgeGl(string glDevice, List<string> computeGpus)
    {
        if (string.IsNullOrEmpty(glDevice))
            return (false, "还没读到 OpenGL 落点");

        bool onCompute = false;
        string landedName = glDevice;
        foreach (string g in computeGpus)
        {
            string shortName = Regex.Replace(g, @"^NVIDIA\s+", "");
            if (!string.IsNullOrEmpty(shortName) && glDevice.Contains(shortName, StringComparison.OrdinalIgnoreCase))
            {
                onCompute = true;
                landedName = g;
                break;
            }
        }
        if (!onCompute && glDevice.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            && !glDevice.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            && !glDevice.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            onCompute = true;
        }

        string human = onCompute
            ? $"✓ OpenGL 回落到计算卡（{landedName}）"
            : $"⚠ 目前 OpenGL 没有回落到计算卡，回落错误（回落到亮机卡：{glDevice}）";
        return (onCompute, human);
    }

    /// <summary>按实测值生成黑屏提示文案；首次无固化值退保守描述。</summary>
    /// <summary>
    /// 所有启动模式共用的绑卡提示：读配屏后的真实 friendlyname，显示"哪块虚拟屏绑了什么卡"。
    /// 之前只有日志里有，用户看不到；现在摆到启动过程页时间线。
    /// 只读、不阻止启动——绑错卡的后果由 FULL 判定和这里的前置警告共同呈现。
    /// </summary>
    private static void LogBindingStatus(string vddTarget, Action<string> L)
    {
        try
        {
            DetectReport report = DetectCore.Status();
            string compute = report.ComputeGpu.FirstOrDefault(g => g.IsCompute)?.Name ?? "";
            string fn = vddTarget == "Zako"
                ? (report.ZakoConfig?.FriendlyName ?? "")
                : (report.MttConfig?.FriendlyName ?? "");
            string kind = string.IsNullOrEmpty(vddTarget) ? "虚拟屏" : vddTarget;

            bool bound = !string.IsNullOrEmpty(compute)
                && !string.IsNullOrEmpty(fn)
                && fn.Contains(compute, StringComparison.OrdinalIgnoreCase);

            L($"虚拟屏绑卡：{kind} → {(string.IsNullOrEmpty(fn) ? "未读取到 friendlyname" : fn)}");
            L($"算力卡：{(string.IsNullOrEmpty(compute) ? "未识别" : compute)}");

            if (bound)
            {
                L($"✓ 已绑算卡，达芬奇 OpenGL 上下文应落在算力卡上。");
            }
            else
            {
                L($"⚠ 绑卡警告：{kind} 绑的是「{(string.IsNullOrEmpty(fn) ? "default" : fn)}」，不是算卡「{compute}」。");
                L("  达芬奇 OpenGL 上下文可能落到显示卡 → 假 FULL / GL_ON_WRONG_GPU。若播放黑屏或报 FULL，请停掉占用该屏的串流，再用「全自动启动」让工具箱绑到算卡。");
            }
        }
        catch (Exception ex)
        {
            L("绑卡提示跳过（不影响启动）：" + ex.Message);
        }
    }

    private static string BlackScreenHint(int limit)
    {
        LaunchTimingRecord? t = LaunchTiming.Get();
        if (t is not null && t.MeasuredSeconds > 0)
        {
            int sec = (int)Math.Round(t.MeasuredSeconds);
            int lo = Math.Max(10, sec - 10);
            return $"物理屏将黑屏约 {lo}~{sec + 20} 秒（本机实测 {sec} 秒，等主界面就绪才恢复）—— 请勿关机或拔线";
        }
        return "首次运行：物理屏可能黑屏 1~2 分钟（脚本会实测记住，下次提示更准）—— 请勿关机或拔线";
    }

    /// <summary>只读本次新增日志（字节偏移 FileStream），避免轮转/截断后重复读旧内容。</summary>
    private static string ReadNewLog(ref long offset)
    {
        string path = ResolveLogPath;
        if (!File.Exists(path)) return "";

        try
        {
            var info = new FileInfo(path);
            long len = info.Length;
            if (len < offset) offset = 0;   // 日志被轮转/截断
            if (len <= offset) return "";

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(offset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string text = sr.ReadToEnd();
            offset = fs.Position;
            return text;
        }
        catch
        {
            return "";
        }
    }

    private static long GetLogLength()
    {
        try { return File.Exists(ResolveLogPath) ? new FileInfo(ResolveLogPath).Length : 0; }
        catch { return 0; }
    }

    private static void RunDisplaySwitch(string arg)
    {
        using var p = Process.Start(new ProcessStartInfo(DisplaySwitchPath, arg)
        {
            UseShellExecute = true,
        });
        p?.WaitForExit(3000);
    }

    /// <summary>
    /// 恢复物理屏。紧急守卫也要用同一实现（切屏逻辑只此一份），
    /// 不接受调用方传参，避免各写一套路径拼法。
    /// </summary>
    public static void RestorePhysicalDisplay() => RunDisplaySwitch("/extend");

    private static bool StopResolve()
    {
        Process[] procs = Process.GetProcessesByName("Resolve");
        if (procs.Length == 0) return false;

        foreach (Process p in procs)
        {
            try { p.CloseMainWindow(); }
            catch { /* 进程已退出 */ }
        }
        Thread.Sleep(1500);

        foreach (Process p in procs)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            catch { /* 已退出 */ }
            finally { p.Dispose(); }
        }
        return true;
    }
}
