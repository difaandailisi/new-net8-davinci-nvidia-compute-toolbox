using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Wbh.Core.Actions;
using Wbh.Core.Clean;
using Wbh.Core.Detect;
using Wbh.Core.Hardware;
using Wbh.Core.Route;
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
    // 2026-12-11 用户拍板：headless.mtt 到达项目管理器 + 稳定 3 秒后，若有真实物理屏则自动禁用 MTT。
    // 无物理屏绝不禁用（禁了桌面 0 块屏，只能重启）——复用 HardwareScan.HasPhysicalOutput() 单一判据。
    private const int MttDisableSettleSeconds = 3;
    private const int RestoreSettleMs = 2500;     // /extend 后等物理屏真正回来
    // 2026-12-10 MTT 卡死事故：/external 之后桌面出现"0 块屏"的窗口期（CREATEMONITOR 异步），
    // 达芬奇在空桌面上建窗口，之后屏插回来它只 WARN 不重排 → 窗口几何失效，用户点不了也看不见，
    // 唯一恢复手段是重启电脑。所以切屏前后各设一道硬门，超时就中止（达芬奇还没启，物理屏没黑）。
    private const int ScreenReadyTimeoutMs = 15000;
    private const int ScreenPollMs = 400;
    // 2026-12-08 通用虚拟显示器串流模式（用户拍板 C）：项目管理器出现后再等 10 秒，
    // 让 GL / 项目管理器彻底稳定，然后先恢复亮机卡、再清屏（顺序也按用户拍板）。
    private const int GenericManagerDelaySeconds = 10;
    private const int GenericStreamWaitSeconds = 20;   // 通用模式检测到串流时的等待上限（用户 2026-12-08 拍板）
    private const int GenericStreamStableSeconds = 3;  // 停流后拓扑稳定缓冲：连续 3 秒无串流才动手（Sunshine 恢复显示约需 1 秒，撞车会毁独占）
    // 2026-12-08 22:52 实测：Sunshine 从"停流日志"到"显示设备配置已恢复"约 0.4 秒，
    // 但工具箱原等待门只认停流事件 + 固定等 3 秒，起点错了。新增"显示恢复完成"真信号，
    // 停流后必须再等到恢复信号（最多等这个上限，超时则退回原来的固定缓冲，避免卡死）。
    private const int GenericDisplayRestoreWaitSeconds = 8;

    /// <summary>日志路径：唯一定义在 Core 判据里，此处只转发，避免两处漂移。</summary>
    private static string ResolveLogPath => Wbh.Core.Detect.ResolveHealthCore.ResolveLogPath;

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

        // 2026-12-10 用户拍板「MTT 太复杂」：删掉原来"顺手把 Zako 驱动也装好留给串流"的旁支。
        // 理由：那一步跟本次 MTT 启动无关，是同一次点击里塞进去的第二个副作用 ——
        // 用户点的是"启动达芬奇"，不是"安装两块驱动"。Zako 归 Sunshine，需要时由串流侧自己装。
        // 现在这条路径只有一条线：MTT 没装就装 → 禁用就启用 → 复核 → 交给配屏。
        L("备屏：本次只处理 MTT；Zako 归 Sunshine，不由本流程安装");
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

        // 进程在：用 Core 唯一判据读"最后一段会话"判健康度。
        // 旧实现读尾部 64KB 裸字符串 —— 本机日志跨十几个会话，会把上一次的
        // cudaErrorOperatingSystem 算到本次头上（2026-12-09 实测误判）。改走会话切片。
        var health = Wbh.Core.Detect.ResolveHealthCore.Snapshot();
        if (health.SessionAnchorFound && health.FullError)
            return new ResolveStateInfo(ResolveState.RunningWithError,
                "达芬奇在运行，本次会话日志有 FULL/显存不足错误（" + string.Join("；", health.FullEvidence) + "）");

        bool ready = health.SessionAnchorFound ? health.ProjectManagerReady : false;
        return ready
            ? new ResolveStateInfo(ResolveState.RunningHealthy, "达芬奇在运行且主界面/GL 已就绪，可能正在播放")
            : new ResolveStateInfo(ResolveState.RunningWithError, "达芬奇在运行，但未检测到就绪信号（可能卡在启动阶段）");
    }

    public static LaunchResult Run(LaunchOptions options, ILaunchHooks hooks)
    {
        var result = new LaunchResult();

        // ---- 2026-12-10 用户拍板：全自动 = 一条直线，不设判据门 ----
        // 固定顺序：备屏 → 切屏 → 启动 → 等主界面 → 恢复物理屏 → 搬窗 → 缓冲 → 禁虚拟屏。
        // 不再有"四判据全过才搬窗""禁屏后回读/回滚""双屏警告跳过清屏"这些分支，
        // 每一步都打毫秒时间戳，时序直接读日志，不靠事后猜。
        // 只有 launch.auto 传 AutoHardening=true；其余入口逐字不变。
        bool autoHardening = options.AutoHardening;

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

        // 时序诊断用：关键事件带毫秒，便于和 Sunshine 日志逐行对齐（停流/恢复/禁卡/切屏/GL 落点）。
        // 只在这几处调用，不动 L()，老日志格式不变。
        void LM(string m)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + m;
            result.Log.Add(line);
            hooks.Log(line);
        }

        // 只读：当前"在线屏"清单。切屏前后各打一次，用来回答"切完到底只剩哪块屏"。
        // 2026-12-10 实测需要：Zako 动态 monitor 与物理屏的排序会影响 DisplaySwitch 留哪块，
        // 只靠窗口坐标猜不出来，必须把切屏后的在线屏原样记下来。
        // 2026-12-10 加坐标与主屏标记：旧版成功/新版失败两次的 GPUDetect 输出逐字相同，
        // 唯一的可疑差异只剩"GL 按窗口坐标找输出，而不是按 monitor 归属找"。
        // 若 /external 之后 Zako 被排在副屏坐标、而 (0,0) 仍归亮机卡，窗口一开就命中亮机卡。
        // 所以必须把「坐标 + 谁是主屏」原样打出来。实现在 HardwareScan，VddCtl screens 共用。
        string Screens()
        {
            try { return Wbh.Core.Hardware.HardwareScan.DescribeScreens(); }
            catch (Exception ex) { return "枚举失败：" + ex.Message; }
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

        // 提前取出 generic（原在 314 行）：ICD 前置需要知道是不是通用串流模式。
        // generic 保留原汁原味的"禁亮机卡 + 绑算卡"流程，只是叠加 ICD 前置修 FULL；
        // 因此它不走"ICD 路线不绑算卡"那条分支。
        bool generic = options.GenericStream;

        // ---- ICD 前置（2026-12-10）：修 FULL 的唯一决定因素 ----
        // 位置铁律：必须在**任何显示拓扑改动之前**——下面紧接着就是禁亮机卡(521)、
        // 配屏/切屏(543)。一旦先禁了卡/切了屏再发现 GL 探测不过，回滚可能来不及，
        // 而卡死时唯一恢复手段是重启（用户明确训斥过）。所以不过门就在此处直接 return，
        // 机器一根手指都没动。
        //
        // 为什么它是决定因素：12-09 Zako、17:00 Zako、17:42 MTT 三次成功，
        // 全部是在 ICD 已指向计算卡的前提下取得的（见总纲 1.3 / Zako 文档补丁 1）；
        // 17:00 的达芬奇窗口甚至建在物理屏上，虚拟屏 DISPLAY8 全程没被用上。
        // 虚拟屏/禁卡/绑卡只是顺带操作，不是 GL 落点的原因。
        SessionBeginResult? icdSession = null;
        if (options.IcdRouting)
        {
            L("---- ICD 前置：启动前把计算卡的 OpenGL ICD 搬到亮机卡槽位 ----");
            icdSession = IcdSession.Begin(go: true);
            foreach (string line in icdSession.Log) L("  " + line);
            if (!icdSession.Ok || !icdSession.Kept)
            {
                result.Verdict = "ICD-GATE-FAILED";
                result.Message = "ICD 前置未通过，已停止启动（未禁卡、未切屏、未启动达芬奇）：" + icdSession.Message;
                L("✗ " + result.Message);
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }
            L("✓ ICD 前置通过：GL 已落在计算卡，ICD 保持中；达芬奇退出后会还原。");
        }

        // ---- 通用虚拟显示器串流模式：B 拍板=必须管理员，非管理员直接拒绝整个流程 ----
        // 禁/启亮机卡要改设备状态，非管理员一定失败；前置拒绝，别等到禁卡那步才报错。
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
            L("通用串流模式：管理员权限 OK；虚拟屏路线按设备实际状态自动选（未写死 MTT/Zako）");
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
            LM("■ 通用串流模式：检测到串流占用（" + streamWho + "）。[时序锚点:等待开始]");
            L("  原因：本模式要禁亮机卡 + 绑算卡出屏，会抢掉串流正在用的显示拓扑；");
            L("  实测串流中被抢会导致达芬奇 GL 回落到微软基础显示（假启动）。");

            // ===== 2026-12-08 23:50 串流来源分流 =====
            // 老逻辑：不管谁在串流都提示用户手动停 + 盲等。
            // 新逻辑（用户拍板）：UU 和 Sunshine 是两套机制，分开处理。
            //   · UU（GameViewer）：没有 Zako 控制接口，拆不掉 → 老方法：提示手动停 + 等出屏消失，不调任何 VDD 命令。
            //   · Sunshine：有本机 token → 抓串流现场快照 → POST stop 停会话 → 清 stream-mode 标志 → DESTROYMONITOR 拆屏。
            // 判据复用 DisplaySafety：Check().Streaming=Sunshine 日志会话；UuVirtualDisplayOnScreen()=UU 出屏。
            bool sunStreaming = safety.Streaming;
            bool uuStreaming = DisplaySafety.UuVirtualDisplayOnScreen();

            // 抓串流现场快照：必须在停流前读，停流后 sessions 为空。只读，失败不阻断。
            Sunshine.SunshineApi.SessionInfo? liveSession = null;
            if (sunStreaming)
            {
                (bool infoOk, var infos, string infoErr) = Sunshine.SunshineApi.ReadSessionInfo();
                if (infoOk && infos.Count > 0)
                {
                    liveSession = infos[0];
                    LM($"  ✓ 抓到串流现场快照：{liveSession.Width}x{liveSession.Height}@{liveSession.Fps}fps"
                       + $" codec={liveSession.Codec} 客户端={liveSession.ClientName}（session_id={liveSession.SessionId}）");
                }
                else L("  ⚠ 未抓到串流现场快照（" + infoErr + "），恢复分辨率时沿用虚拟屏默认；不影响启动");
            }

            if (sunStreaming)
            {
                // Sunshine 路径：用本机 token 主动停会话（现读不缓存，断网可用，无需用户密码）。
                L("  → 检测到 Sunshine 串流：用本机 token 主动停止串流会话（无需你手动操作）…");
                (bool stopOk, string stopErr) = Sunshine.SunshineApi.StopSessions();
                if (stopOk)
                {
                    LM("  ✓ 停流请求已发出（host_terminate，只停会话不拆屏）[时序锚点:停流命令]");
                    // 停流后必须清 stream-mode 标志（第二道门）：否则即使用户之前手动点过"进入串流模式"，
                    // DisplaySafety.StreamModeLocked 仍会拦截 DESTROYMONITOR。这里是用户自己要启动达芬奇，清标志符合意图。
                    WbhState.Remove(WbhState.StreamMode);
                    L("  ✓ 已清 stream-mode 标志（解第二道门，避免拆屏被手动串流锁拦下）");

                    // 用工具箱自己的 Zako 命令拆屏（token 停流实测不拆屏）。
                    // 门1 Check().Streaming：stop 日志命中 isStop → 自动变 false；日志写入有毫秒级延迟，等 1 秒再确认。
                    Thread.Sleep(1000);
                    StreamSafety afterStop = DisplaySafety.Check();
                    if (!afterStop.Streaming)
                    {
                        L("  → 会话已停（Check().Streaming=false），调 DESTROYMONITOR + RELOAD_DRIVER 拆 Zako 拓展屏…");
                        var destroy = Wbh.Core.Vdd.ZakoCommands.DestroyMonitor();
                        var reload = Wbh.Core.Vdd.ZakoCommands.ReloadDriver();
                        L("    Zako DESTROYMONITOR：" + (destroy.Success ? "OK" : destroy.Message));
                        L("    Zako RELOAD_DRIVER：" + (reload.Success ? "OK" : reload.Message));
                        LM("  ✓ Zako 拓展屏已拆（或本就未出屏）[时序锚点:拆屏]");
                    }
                    else
                    {
                        L("  ⚠ 停流请求已发但 Check().Streaming 仍为 true（日志未刷新/客户端重连），跳过自动拆屏，交给下面的等待门处理。");
                    }
                }
                else
                {
                    L("  ⚠ 主动停流失败（" + stopErr + "），退回手动等待：请在客户端点断开。");
                }
            }
            else if (uuStreaming)
            {
                L("  → 检测到 UU（GameViewer）串流：UU 无 Zako 控制接口，工具箱拆不掉它的屏；");
                L("    请在 UU 客户端手动停止串流。工具箱不会调用任何 VDD 命令（对 UU 无效）。");
            }

            L($"  → 我会等待最多 {GenericStreamWaitSeconds} 秒，一旦确认串流结束 + 显示恢复，");
            L($"    再稳定几秒让拓扑落定，然后重新绑定虚拟屏算卡，按快照恢复分辨率，继续禁亮机卡 + 不独占启动达芬奇。");

            var waitSw = System.Diagnostics.Stopwatch.StartNew();
            bool cleared = false;
            int lastTick = -1;
            int stableSec = 0;
            // 2026-12-08 14:49 实测：Sunshine 停流时会执行"恢复显示设备设置/显示设备配置已恢复"，
            // 工具箱检测到"没串流"立刻冲进去禁卡+/external，两套系统同时改拓扑 → 独占被冲掉、物理屏没黑。
            // 22:52 追加实测：从 stop 日志到"显示设备配置已恢复"约 0.4 秒；原代码用固定 3 秒盲等，
            // 起点是 stop 事件而非恢复完成，撞车窗口仍在。改为：停流后先等真恢复信号（DisplayRestored），
            // 拿到后再进入稳定计数；等不到（旧版/UU 无此日志）则超时退回固定缓冲，不卡死。
            // 关键：记录等待开始时的恢复行号，只认"这之后新增"的恢复事件，避免把停流前的旧事件当真信号。
            var baseline = DisplaySafety.DisplayRestored();
            int baselineLine = baseline.LineNo;
            L($"  显示恢复信号基线：行号={baselineLine}（{baseline.Detail}）——只认此后的新恢复事件");
            bool restoreSeen = false;
            var restoreSw = System.Diagnostics.Stopwatch.StartNew();
            int totalLimit = GenericStreamWaitSeconds + GenericDisplayRestoreWaitSeconds + GenericStreamStableSeconds;
            while (waitSw.Elapsed.TotalSeconds < totalLimit)
            {
                Thread.Sleep(1000);
                int sec = (int)waitSw.Elapsed.TotalSeconds;
                if (sec != lastTick) { lastTick = sec; }
                if (!DisplaySafety.AnyStreamActive(out _))
                {
                    // 停流已确认：先看显示恢复真信号到了没
                    if (!restoreSeen)
                    {
                        var restored = DisplaySafety.DisplayRestored();
                        if (restored.Restored && restored.LineNo > baselineLine)
                        {
                            restoreSeen = true;
                            LM($"  ✓ {restored.Detail}（停流后新增，行号 {baselineLine}→{restored.LineNo}），开始拓扑稳定计数 [时序锚点:显示恢复]");
                        }
                        else if (restoreSw.Elapsed.TotalSeconds >= GenericDisplayRestoreWaitSeconds)
                        {
                            restoreSeen = true; // 超时放行：旧版/UU 无此日志，退回固定缓冲
                            L($"  ⚠ 等 {GenericDisplayRestoreWaitSeconds} 秒未见新显示恢复信号（{restored.Detail}），退回固定 {GenericStreamStableSeconds} 秒缓冲");
                        }
                        else
                        {
                            L($"  串流已停，等 Sunshine 显示恢复完成… {restoreSw.Elapsed.TotalSeconds:F0}/{GenericDisplayRestoreWaitSeconds} 秒");
                        }
                    }
                    else
                    {
                        stableSec++;
                        L($"  显示已恢复，拓扑稳定 {stableSec}/{GenericStreamStableSeconds} 秒…");
                        if (stableSec >= GenericStreamStableSeconds) { cleared = true; break; }
                    }
                }
                else
                {
                    if (stableSec > 0 || restoreSeen) L("  检测到串流又出现，恢复/稳定计数清零，继续等待…");
                    stableSec = 0;
                    restoreSeen = false;
                    restoreSw.Restart();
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

                // 2026-12-08 23:50 新增：按停流前抓到的串流现场快照恢复虚拟屏分辨率。
                // 用户拍板"用户刚才是 2K 串流就改回 2K"。限制：DisplayCore.SetRes 刷新率写死 60
                // （Zako 配置无独立 refresh_rate 字段），所以高刷只能还原分辨率、刷新率回 60。
                // 只读快照失败（liveSession=null）时跳过，沿用虚拟屏默认，不阻断启动。
                if (liveSession is not null && liveSession.Width > 0 && liveSession.Height > 0)
                {
                    L($"→ 按串流现场快照恢复分辨率：{liveSession.Width}x{liveSession.Height}"
                      + $"（刷新率固定 60——Zako 配置无高刷字段，快照 {liveSession.Fps}fps 无法还原）…");
                    var setRes = DisplayCore.SetRes(liveSession.Width, liveSession.Height, apply: true);
                    foreach (string s in setRes.Steps) L("  " + s);
                    L("  恢复分辨率：" + setRes.Message);
                    if (!setRes.Ok)
                        L("  ⚠ 分辨率恢复未成功，虚拟屏沿用默认分辨率；不影响启动，但可能与原串流分辨率不同。");
                }
                else
                {
                    L("  无有效串流快照（未读到会话或无活动会话），跳过分辨率恢复，沿用虚拟屏默认。");
                }
                L("✓ 重新绑定 + 现场恢复完成，继续通用串流流程（禁亮机卡 → 不独占启动达芬奇）。");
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

        // ---- 通用串流模式：禁亮机卡（2026-12-09 按 00:15 成功实验路线前置）----
        // 成功路线实测顺序：token停流→清标志→【禁RX580】→Zako绑卡三步→不独占启Resolve→
        // 项目管理器+10s→启RX580→GL稳落V100。禁卡必须在配屏之前，不能像旧版放在 /external 之后。
        // 用户拍板：这一版保留"在线屏硬复检"，但它挪到配屏之后、启动之前执行（见主时序）。
        bool needRestoreGpu = false;
        if (generic)
        {
            LM("通用串流模式：禁用亮机卡（成功路线：禁卡→绑卡→不独占启动）[时序锚点:禁卡]");
            var gpuOp = Wbh.Core.Detect.PhysicalGpuCore.Disable("display");
            foreach (string s in gpuOp.Steps) L("  " + s);
            if (!gpuOp.Ok)
            {
                result.Verdict = "GENERIC-DISPLAY-GPU-FAIL";
                result.Message = "禁用亮机卡失败，已停止启动（未黑屏、未启动达芬奇）：" + gpuOp.Message;
                L(result.Message);
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }
            needRestoreGpu = true;
            L("亮机卡已禁用，接下来配屏 + 绑算卡；启动前仍会做在线屏硬复检。");
        }

        // ---- 配屏：确保驱动就位 + 绑卡出屏（这是 Detect/Display Core 的能力，不重写）----
        // 无头串流例外：Sunshine 独占已建好虚拟屏，工具箱绝不碰 Zako（碰了就毁独占→720p拓展）。
        // 2026-12-08 修复：之前无头也走 ApplyPlan，串流判据修好后 Zako 被场景否决、
        // MTT 又没装 → plan.Ok=false → 直接 return，达芬奇根本没启动（用户实测 3.8 秒退出）。
        // 正确做法：无头只做只读校验——有一块已出屏的虚拟屏就够了，不配屏、不改设备。
        if (headless)
        {
            // 2026-12-10 22:53 用户拍板最终流程："Zako 停流配 Zako / MTT 停流配 MTT，
            // 自动检测重建"。两个无头按钮各配自己的屏，不再让 Zako 去配 MTT（MTT 设备曾消失）。
            //   · Zako 按钮 → 停流 → 检测/重建 Zako → ApplyPlan("Zako", bindToCompute:false) 配 Zako 挂亮机卡；
            //   · MTT  按钮 → 停流 → 检测/重建 MTT  → ApplyPlan("MTT",  bindToCompute:false) 配 MTT  挂亮机卡；
            //   · 都不切屏、都不绑算卡（ICD 把 GL 引到 V100，绑算卡会造假 D3D12）。
            // prefer 空的 launch.headless 旧入口保持原只读校验分支（见下方 else）。
            string targetKind = HeadlessTargetKind(headless, headlessMtt, options.Prefer);
            if (!string.IsNullOrEmpty(targetKind))
            {
                // 第一步：串流中主动停流，解除 sealed 独占 + 让 canTouchZako=True（配 Zako 必须过这道门）。
                if (safety.Streaming)
                {
                    LM($"■ {targetKind} 串流中启动：主动停流，解除 sealed/交还设备 [时序锚点:停流请求]");
                    L("  代价：平板画面会断；达芬奇启动完成后请在平板手动点连接重新串流（工具箱不能自动连回）。");
                    bool stopped = StopStreamAndWaitStable(L, LM);
                    if (!stopped)
                    {
                        result.Verdict = "STREAM-STOP-TIMEOUT";
                        result.Message = "主动停流后等不到显示拓扑稳定，已放弃启动（达芬奇未启、屏未动）。请在平板重连后重试。";
                        L("✗ " + result.Message);
                        LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                        return result;
                    }
                    L("✓ 串流已停、拓扑已稳定。启动完成后请在平板手动重连串流。");
                    safety = DisplaySafety.Check(); // 刷新：canTouchZako 应已 True，配 Zako 不再被门拦
                }

                // 第二步：自动检测目标设备，不存在就重装（22:45 MTT 设备消失的治本）。
                if (!EnsureVddInstalled(targetKind, L))
                {
                    result.Verdict = "VDD-NOT-READY";
                    result.Message = $"{targetKind} 设备不存在且自动重装失败，已放弃启动（达芬奇未启）。";
                    L("✗ " + result.Message);
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }

                // 第三步：配目标屏（挂亮机卡、不绑算卡），复用 DisplayCore 一处实现。
                bool icdNoBind = icdSession is not null && !generic;
                DisplayResult prep = icdNoBind
                    ? DisplayCore.ApplyPlan(targetKind, apply: true, bindToCompute: false)
                    : DisplayCore.ApplyPlan(targetKind, apply: true);
                foreach (string a in prep.Steps) L("  " + a);
                if (!prep.Ok)
                {
                    result.Verdict = "VDD-NOT-READY";
                    result.Message = $"无头 {targetKind} 配屏失败：" + prep.Message;
                    L(result.Message);
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }
                result.VddTarget = ResolveVddTarget(options.Prefer, targetKind);
                L($"无头 {targetKind}（ICD 路线）：停流 + 已配 {targetKind} 屏挂亮机卡出屏，"
                  + "GL 由 ICD 引到算卡（不切屏，平板串流需手动重连）");
            }
            else
            {
                DetectReport hReport = DetectCore.Status();
                // 修复（21:48）：先定目标类型（用户选的 prefer 优先），再按类型找屏——
                // 旧版取"第一块已启用虚拟屏"，本机 MTT 排在 Zako 前 → 点 Zako 却标 MTT。
                string wantKind = ResolveVddTarget(options.Prefer, "");
                if (string.IsNullOrEmpty(wantKind))
                {
                    var firstVdd = hReport.VirtualDevs.FirstOrDefault(v =>
                        (v.Kind == "Zako" || v.Kind == "MTT") && v.Enabled);
                    wantKind = firstVdd?.Kind ?? "";
                }
                var onScreenVdd = hReport.VirtualDevs.FirstOrDefault(v =>
                    v.Kind == wantKind && v.Enabled);
                if (onScreenVdd is null)
                {
                    result.Verdict = "VDD-NOT-READY";
                    result.Message = $"无头模式需要一块已启用的 {wantKind} 虚拟屏（Sunshine 独占会建好）。请先在平板端开启串流，再点无头启动。";
                    L(result.Message);
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }
                result.VddTarget = ResolveVddTarget(options.Prefer, onScreenVdd.Kind);
                L($"无头模式：不配屏（Sunshine 已备好 {result.VddTarget} 虚拟屏），工具箱只启动达芬奇");

                // ---- 方案二（2026-12-10 用户拍板"接受手动重连"）：串流中主动停流，让 sealed 解除、拓扑静止 ----
                // 根因（21:37 轮转日志实测）：Zako sealed 独占显示栈 → 达芬奇 GPUDetect 枚举 V100 全 unmatched
                // → "No Main Display GPU found" → Detected 0 monitors → 假 D3D12 GL → FULL。
                // 停流让 Sunshine 解除 sealed、恢复显示设备；达芬奇在静止拓扑上能枚举到屏，GL 由 ICD 落 V100。
                // 硬约束：只停会话（StopSessions），绝不 DESTROYMONITOR/RELOAD_DRIVER/清 stream-mode 标志——
                //   拆了 Zako 屏平板就重连不回来了；清标志会让退出守卫拆掉 Zako。
                // 代价：平板画面会断，用户需手动重连（Sunshine 无主动连接 API，工具箱做不到自动恢复）。
                // 失败兜底：停流失败/等不到恢复 → 放弃启动，此时达芬奇没启、屏没动，用户还能重连回去。
                if (ShouldStopStreamForZako(headless, headlessMtt, result.VddTarget, safety.Streaming))
                {
                    LM("■ Zako 串流中启动：主动停流，让 sealed 解除、拓扑静止 [时序锚点:停流请求]");
                    L("  原因：Zako sealed 独占时达芬奇启动瞬间枚举不到屏（Detected 0 monitors）→ 假 GL/FULL。");
                    L("  代价：平板画面会断；达芬奇启动完成后请你在平板手动点连接重新串流（工具箱不能自动连回）。");

                    bool stopped = StopStreamAndWaitStable(L, LM);
                    if (!stopped)
                    {
                        result.Verdict = "STREAM-STOP-TIMEOUT";
                        result.Message = "主动停流后等不到显示拓扑稳定，已放弃启动（达芬奇未启、Zako 屏未动）。"
                            + "请在平板重新连接串流后重试。";
                        L("✗ " + result.Message);
                        LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                        return result;
                    }
                    L("✓ 串流已停、显示拓扑已稳定；达芬奇将在静止拓扑上建 GL。启动完成后请在平板手动重连串流。");

                    // ---- 方案三（2026-12-10 22:06 用户拍板"接受自动补屏"）----
                    // 不猜串流类型，直接用 DXGI（达芬奇同款 API）看桌面有没有屏：
                    //   · 有屏（MTT 串流那种）→ 直接启动；
                    //   · 0 屏（Zako sealed 收屏那种）→ 自动 bringup MTT 屏（不碰 Zako），有屏才启动。
                    // 用户全程只点一次按钮，工具箱自己决定补不补屏。
                    bool screenReady = EnsureScreenAfterStop(L, LM);
                    if (!screenReady)
                    {
                        result.Verdict = "SCREEN-BRIDGE-FAILED";
                        result.Message = "停流后桌面无屏且自动补 MTT 屏失败，已放弃启动（达芬奇未启、未碰 Zako）。"
                            + "请在平板重新连接串流后重试。";
                        L("✗ " + result.Message);
                        LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                        return result;
                    }

                    // 刷新串流状态：停流后 safety.Streaming 应为 false，跳过后面的启动前 DXGI 门
                    // （sealed 解除瞬间 DXGI output 可能短暂为 0，用旧状态会被误拦；这里已用方案三自己检测过屏）。
                    safety = DisplaySafety.Check();
                }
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
            // 2026-12-10：全自动（autoHardening）不再因"日志说在串流"跳过备屏——
            // 之前把日志尾部当串流判据，导致"明明没串流却报串流、MTT 没启用、配屏失败、停止启动"。
            // 现在全自动照常备屏，串流只在日志里留一行提示，不参与决策。
            bool skipPrepForStream = safety.Streaming && !generic && !autoHardening;
            if (!skipPrepForStream && !EnsureVddReadyForLaunch(options.Prefer, L))
            {
                result.Verdict = "VDD-NOT-READY";
                result.Message = "自动备屏失败，已停止启动（物理屏没黑、达芬奇没启）。详见上方步骤。";
                L(result.Message);
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }

            // ICD 路线：虚拟屏不绑算卡（屏挂亮机卡），GL 由 ICD 引到算卡。
            // 绑算卡会让屏挂 V100 → D3D12 假 GL → 播放时 CUDA interop 失败（19:29 实测）。
            // generic 例外：它原流程就要求禁亮机卡 + 绑算卡（00:15 成功路线），不套"不绑算卡"。
            bool icdNoBind = icdSession is not null && !generic;
            DisplayResult prep = icdNoBind
                ? DisplayCore.ApplyPlan(options.Prefer, apply: true, allowZakoIdle: options.AllowZakoIdle, bindToCompute: false)
                : DisplayCore.ApplyPlan(options.Prefer, apply: true, allowZakoIdle: options.AllowZakoIdle);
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
            // 修复（21:48）：prefer 优先，不再用 prep.Message.Contains("Zako") 猜文案——
            // 那个文案一改就猜错；prefer 为空才回退到按文案猜（保持旧行为）。
            result.VddTarget = ResolveVddTarget(options.Prefer,
                prep.Message.Contains("Zako") ? "Zako" : "MTT");
            L($"虚拟屏已就绪：{prep.Message}");
        }

        // ---- 通用串流模式：启动前复检（禁卡已在配屏前执行）----
        // D（复检严格度，我拍板）：目标虚拟屏「已启用 + 绑的是算卡 + 已出屏」三项全过才放行。
        // 判据全部复用 DetectCore.Status() 的现成字段，不在这里另写一套检测。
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

            L("通用模式复检通过；禁卡已在配屏前完成，继续启动前在线屏硬复检。");
        }

        // ---- 绑卡提示（所有启动模式共用）----
        // 用户要求：把日志里才有的"哪个虚拟屏绑了什么卡"摆到前端启动过程页。
        // 配屏后才读实际状态（普通模式 ApplyPlan 刚写过 friendlyname），只读、不阻止启动。
        // 绑错卡 = 达芬奇 GL context 落到显示卡 → 假 FULL / GL_ON_WRONG_GPU，必须让用户看见。
        // 2026-12-09 B 方案补丁4：全自动加固模式读到绑错卡时，立刻停在这里——
        // 此刻物理屏还没黑、/external 还没发、达芬奇还没启（主时序在下面 try 里），是最安全的退出点。
        // 其他入口照旧只提示不拦（返回值被忽略）。
        // ICD 路线：虚拟屏故意不绑算卡（屏挂亮机卡是 17:42 成功配置），
        // GL 落点由 ICD 保证，这道"绑错卡即中止"门不适用——否则会把正确配置误判成错误。
        bool bindingToCompute = (icdSession is not null && !generic) || LogBindingStatus(result.VddTarget, L);
        if (icdSession is null && autoHardening && !bindingToCompute)
        {
            result.Verdict = "VDD-BIND-WRONG-GPU";
            // 2026-12-10 修正：原文案把"回读绑定值不符"归因为"占用该屏的串流"，实测误导
            // （02:53 那次 Sunshine 日志明确无活动会话）。这里只陈述事实，不猜原因。
            result.Message = "已停止启动：回读到的虚拟屏绑定值与算卡名不一致，此时启动可能假 FULL / 黑屏。" +
                "物理屏未黑、达芬奇未启；请再点一次「全自动启动」。若反复出现，看上方「虚拟屏绑卡」行读到的值。";
            L("✗ " + result.Message);
            LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
            return result;
        }

        // ---- 启动前 DXGI 屏门（2026-12-10 21:25，总纲附录 I.9）----
        // 达芬奇 "Detected N monitors" 来自 DXGI EnumOutputs，不是 GDI。20:58/21:15 两次
        // GDI 有屏(Zako DISPLAY27) 但 DXGI 0 output，所以旧的 GDI 门漏了，启动后真 FULL。
        // 这里用与达芬奇同一套 API，多次采样；只在串流中生效（本地直连有物理屏，不需此门）。
        // 位置：达芬奇未启、物理屏未动、ICD 保持中——安全退出点，符合"不过门绝不启动"铁律。
        if (safety.Streaming)
        {
            const int samples = 3;
            const int sampleDelayMs = 600;
            var dxgiCounts = new List<int>();
            string dxgiVerdict = "";
            for (int s = 1; s <= samples; s++)
            {
                Wbh.Core.Hardware.DxgiScan.Snapshot dx = Wbh.Core.Hardware.DxgiScan.Capture();
                int n = dx.Ok ? dx.AttachedOutputs : -1;
                dxgiCounts.Add(n);
                dxgiVerdict = dx.Ok ? Wbh.Core.Hardware.DxgiScan.Verdict(dx) : ("采样失败：" + dx.Error);
                L($"启动前 DXGI 屏门 {s}/{samples}：已连桌面 output = {(n < 0 ? "读不到" : n.ToString())}");
                if (s < samples) System.Threading.Thread.Sleep(sampleDelayMs);
            }
            bool dxgiReadable = dxgiCounts.All(c => c >= 0);
            if (dxgiReadable && Wbh.Core.Hardware.DxgiScan.IsStableZero(dxgiCounts, samples))
            {
                result.Verdict = "DXGI-NO-OUTPUT";
                result.Message = "启动前 DXGI 连续 " + samples + " 次读到 0 个已连桌面屏（" + dxgiVerdict +
                    "）。此时启动达芬奇必然 Detected 0 monitors → 假 GL/FULL。未启动达芬奇、未碰显示拓扑；请恢复串流虚拟屏后重试。";
                L("✗ " + result.Message);
                LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                return result;
            }
            L(dxgiReadable
                ? "✓ 启动前 DXGI 屏门通过：至少一次读到有效 output（" + string.Join("/", dxgiCounts) + "）"
                : "⚠ DXGI 采样不全可读（" + string.Join("/", dxgiCounts) + "），不拦启动，交由启动后日志门兜底");
        }

        // ---- 主时序 ----
        long logOffset = GetLogLength();
        var blackStart = DateTime.Now;
        string glDevice = "";
        bool interopOk = false, fullError = false, initOk = false, managerReady = false;
        DateTime? settleStart = null;   // 2026-12-11 提到 try 外：finally 里 MTT 自动禁用要知道项目管理器沉降起点
        // 2026-12-10 21:20 事故后加（总纲附录 I.9）：达芬奇启动瞬间 Detected 0 monitors
        // 是假 GL/FULL 的源头。累积本次日志供 HasZeroMonitors 判据用（chunk 会被后续覆盖，
        // 必须留全量，否则最后一次 "Detected N monitors" 可能落在已读过的 chunk 里）。
        bool zeroMonitors = false;
        var launchLogBuffer = new System.Text.StringBuilder();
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
            if (generic)
            {
                // 2026-12-09 按 00:15 成功实验：禁卡 + Zako 绑卡出屏后直接启动，不碰 /external。
                // 旧版 /external 独占和 Sunshine 拓扑管理撞车，反而制造兜底屏 → GL 落 WARP。
                LM("通用串流模式：不切屏（成功路线：禁卡+绑卡已让启动瞬间只剩算卡虚拟屏，跳过 /external 独占）[时序锚点:切屏-跳过]");
            }
            else if (headless)
            {
                // 无头串流（zako + mtt 都不切屏）：
                //   · zako：Sunshine 独占已把虚拟屏设为主屏、物理屏关掉，再 /external 就是抢拓扑；
                //   · mtt：22:10/22:15 实测 /external 切屏后 GDI 见 1 屏、达芬奇 DXGI 见 0 屏 → FULL；
                //     12-08 "不切屏 GL 落显示卡"的理由已被 ICD 推翻（22:06 证明不切屏照样落 V100）。
                // 所以无头一律不切屏，保持启动瞬间拓扑静止。
                L("无头串流：不切屏（保持拓扑静止；GL 由 ICD 引到 V100，工具箱不碰 /external）");
            }
            else
            {
                // 非无头：/external 让物理屏离线，启动瞬间只剩虚拟屏。
                // headless.mtt 实验原因：10:25 实测绑卡全对但不切屏 → GL 仍回落 RX580。
                // 非无头 或 headless.mtt：/external 让物理屏离线，启动瞬间只剩虚拟屏。
                // headless.mtt 实验原因：10:25 实测绑卡全对但不切屏 → GL 仍回落 RX580。
                string targetKind = result.VddTarget;
                // 实例 ID 只取一次（切屏前）：切屏后桌面只剩虚拟屏，不该再去碰 WMI/SetupAPI，
                // 那条链路在拓扑刚变的瞬间最容易慢。
                string targetInstanceId = InstanceIdOf(targetKind);
                LM("切屏前在线屏：" + Screens());

                // —— 切屏前门（2026-12-10 MTT 卡死）——
                // CREATEMONITOR 返回 OK ≠ 屏已进显示枚举。MTT 实测有约 4 秒延迟：
                // 达芬奇 14:00:35 的 GPUDetect 看到 "Detected 0 monitors"，14:00:40 才有 \\.\DISPLAY22。
                // 屏没进枚举就切屏 = 把达芬奇扔进空桌面。先等它在，再切。
                if (!WaitTargetScreenPresent(targetKind, targetInstanceId, Screens, L, LM))
                {
                    result.Verdict = "SCREEN-NOT-READY";
                    result.Message = $"虚拟屏（{targetKind}）没能在 {ScreenReadyTimeoutMs / 1000} 秒内进入显示枚举，"
                        + "已停止启动（物理屏没黑、达芬奇没启）。请用「重建虚拟屏」再试一次。";
                    L("✗ " + result.Message);
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }

                LM("DisplaySwitch /external（物理屏离线，只剩虚拟屏）[时序锚点:切屏]");
                RunDisplaySwitch("/external");
                Thread.Sleep(SwitchSettleMs);
                LM("切屏后在线屏：" + Screens() + " [时序锚点:切屏完成]");

                // —— 切屏后门（这道是红线）——
                // 只要出现"0 块屏"或"主屏仍是物理卡"，就不能启动达芬奇：
                // 卡死状态下用户点不了键鼠、看不见画面，唯一恢复手段是重启电脑，
                // 所以这道门只能设在启动之前，不能事后补救。
                if (!WaitPrimaryIsTarget(targetKind, targetInstanceId, Screens, L, LM))
                {
                    result.Verdict = "SCREEN-NOT-READY";
                    result.Message = "切屏后主屏不是目标虚拟屏（或一块屏都没有），已停止启动（达芬奇没启）。"
                        + "收尾会用 /extend 接回物理屏。";
                    L("✗ " + result.Message);
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }
            }

            // ==== 通用模式：启动前在线屏硬复检（禁卡已在配屏前完成，用户 2026-12-09 拍板保留）====
            // 禁卡+绑卡后若系统挂出 Microsoft Basic Display 兜底屏占住物理接口，
            // 说明这台机器禁卡会激活兜底 → 放弃启动（亮机卡由 finally 恢复），避免白黑屏/假启动。
            if (generic)
            {
                LM("通用串流模式：启动前硬复检在线屏是否只剩虚拟屏… [时序锚点:硬复检]");
                var screens = Wbh.Core.Hardware.HardwareScan.EnumerateActiveOutputs();
                foreach (var o in screens)
                    L($"  在线屏：{o.DeviceName}｜{o.DeviceString}｜{o.DeviceId}｜{o.Width}x{o.Height}@{o.Refresh}");

                var badScreens = screens.Where(o =>
                    o.DeviceString.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase)
                    || o.DeviceString.Contains("Microsoft 基本显示", StringComparison.Ordinal)
                    || o.DeviceId.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase)).ToList();

                if (badScreens.Count > 0 || screens.Count == 0)
                {
                    string detail = screens.Count == 0
                        ? "一块在线屏都没枚举到"
                        : "仍有非虚拟屏在线：" + string.Join("；", badScreens.Select(o => o.DeviceString + "(" + o.DeviceName + ")"));
                    result.Verdict = "GENERIC-SCREEN-NOT-BLACK";
                    result.Message = "硬复检未过：" + detail + "。物理屏没真正黑，已放弃启动（亮机卡将由 finally 恢复），避免 GL 落 WARP 假启动。";
                    L("✗ " + result.Message);
                    L("  处理建议：禁亮机卡激活了微软兜底显示占住物理接口；可改用「全自动启动」路线，或查物理显示器接线。");
                    LaunchTiming.AppendHistory(result.Verdict, 0, "", options.Mode);
                    return result;
                }
                L($"✓ 硬复检通过：在线屏 {screens.Count} 块，全是虚拟屏，物理屏已真正离线。");
            }

            LM("starting Resolve [时序锚点:启动]");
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
            int nextVoice = 12;

            while (DateTime.Now < deadline)
            {
                string chunk = ReadNewLog(ref logOffset);
                if (chunk.Length > 0)
                {
                    launchLogBuffer.Append(chunk);
                    // 用 IcdGate 的唯一判据函数（与 AfterLaunch/离线自测共用一份）。
                    bool z = Wbh.Core.Route.IcdGate.HasZeroMonitors(launchLogBuffer.ToString());
                    if (z && !zeroMonitors)
                    {
                        zeroMonitors = true;
                        L("MONITORS = 0（达芬奇看不到屏，GL 将回落软件层——本次不可能成功）");
                    }
                }

                Match m = Regex.Match(chunk, @"Initialized OpenGL[^\r\n]*device '([^']+)'");
                if (m.Success && string.IsNullOrEmpty(glDevice))
                {
                    glDevice = m.Groups[1].Value;
                    LM("GL_LANDED_ON = " + glDevice + " [时序锚点:GL落点]");
                    // 实时日志区：GL 一落点就推人话红/绿（数据此时已产生，不必等结束）
                    (_, string glHuman) = DetectCore.JudgeGl(glDevice, report.Topology.ComputeGpus);
                    L(glHuman);
                }

                if (chunk.Contains("OpenGL interop was initialized", StringComparison.OrdinalIgnoreCase) && !interopOk)
                {
                    interopOk = true;
                    L("INTEROP = initialized");
                }
                // FULL 判据唯一实现在 Core（IsFullError），与启动前门禁共用同一集合。
                // 边界要说清：这里只看观测窗口内的新增字节；进项目点播放之后才弹的 FULL
                // 不在窗口内 —— 那部分由 "resolve health" 实时快照负责，主页单独显示。
                if (Wbh.Core.Detect.ResolveHealthCore.IsFullError(chunk))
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
                    // 2026-12-10 实测 bug：超时上限 67 秒，主界面 65.6 秒才就绪，循环被 deadline 截断，
                    // 8 秒沉降一秒没等就 /extend 了。主界面一就绪就把 deadline 往后放，沉降必须完整走完。
                    deadline = DateTime.Now.AddSeconds(
                        (generic ? GenericManagerDelaySeconds : ManagerSettleSeconds) + 30);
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
            // ICD 还原时机（2026-12-10 19:29 真 FULL 的教训）：
            // 绝不能在 Run() 返回时就还——那时达芬奇还活着，主窗口/播放都在后面
            // （19:30:51 还原 → 19:31:23 主窗口 → 19:31:26 CUDA interop 187 连错）。
            // 铁律：回滚必须晚于被测对象用完。所以起后台任务盯 PID，真退出才还原。
            // 工具箱被强杀也没关系：备份 Applied=true 会在下次启动自愈。
            if (icdSession is not null && icdSession.Kept)
            {
                if (resolvePid > 0)
                {
                    int watchedPid = resolvePid;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            using Process proc = Process.GetProcessById(watchedPid);
                            L($"ICD 守望：等 Resolve PID={watchedPid} 退出后再还原（播放期间 ICD 保持指向算卡）");
                            proc.WaitForExit();
                            SessionEndResult ended = IcdSession.Release();
                            L("ICD 收尾（达芬奇已退出）：" + ended.Message + "｜" + ended.GlAfter);
                        }
                        catch (ArgumentException)
                        {
                            // 进程已退出（拿不到 PID）→ 立刻还原
                            SessionEndResult ended = IcdSession.Release();
                            L("ICD 收尾（进程已退出）：" + ended.Message + "｜" + ended.GlAfter);
                        }
                        catch (Exception ex)
                        {
                            L("✗ ICD 守望异常：" + ex.Message + "（下次启动会自动自愈）");
                        }
                    });
                }
                else
                {
                    // 没拿到 PID（启动失败等）→ 没有被测对象，立即还原
                    try
                    {
                        SessionEndResult ended = IcdSession.Release();
                        L("ICD 收尾（无进程）：" + ended.Message + "｜" + ended.GlAfter);
                    }
                    catch (Exception ex)
                    {
                        L("✗ ICD 还原异常：" + ex.Message + "（下次启动会自动自愈）");
                    }
                }
            }

            // 最高优先级：恢复物理屏。单独 try 兜底，任何异常都不能让它缺席（否则黑屏卡死）
            result.BlackSeconds = Math.Round((DateTime.Now - restoreStart).TotalSeconds, 1);

            if (generic)
            {
                // 2026-12-09 成功路线：从没切屏，自然不归还；禁的是设备实例，
                // 收尾只启用亮机卡（下方 needRestoreGpu），不 /extend、不搬窗口、不清屏。
                L("通用串流模式：本次未切屏，跳过 /extend 归还与窗口归位；只恢复亮机卡（见下）");
            }
            else if (headless)
            {
                // 无头串流（zako + mtt）：启动时都没切屏，自然不 /extend 归还，也不搬窗口。
                // /extend 会把物理屏接回来变拓展、还可能把达芬奇窗口搬离虚拟屏 → 平板丢画面。
                L("无头串流：不恢复物理屏、不搬窗口（本次未切屏，保持拓扑给平板）");

                // 2026-12-11 用户拍板：headless.mtt 到达项目管理器 + 稳定 3 秒后自动禁用 MTT。
                // ★ 01:0x 修正口径：旧版只看"当前活动屏有没有物理屏"(HasPhysicalOutput)，
                //   但 Sunshine 的 ensure_only_display 独占会把物理屏 detach → 活动屏只剩 MTT 虚拟屏
                //   → 判假 → 永远跳过禁用，功能形同虚设（真机 00:58:55 就是这个）。
                //   新口径：禁前先用 /extend 把物理屏接回来并确认有非虚拟屏在线，再禁；
                //   禁后若 0 屏或物理屏丢失 → 立刻重新启用 MTT 回滚（0 屏从死结变成可自愈）。
                bool settleReached = managerReady && settleStart is { } st
                    && (DateTime.Now - st).TotalSeconds >= MttDisableSettleSeconds;

                if (headlessMtt)
                {
                    string skipWhy = !managerReady ? "未到达项目管理器"
                        : !settleReached ? $"稳定不足 {MttDisableSettleSeconds} 秒"
                        : fullError ? "本次有 FULL 错误"
                        : "";
                    if (!string.IsNullOrEmpty(skipWhy))
                    {
                        L($"MTT 自动禁用已跳过：{skipWhy}。MTT 虚拟屏保留。");
                    }
                    else
                    {
                        // ① 禁前读当前物理屏状态
                        bool physicalOnline;
                        try { physicalOnline = HardwareScan.HasPhysicalOutput(); }
                        catch (Exception ex) { physicalOnline = false; L("物理屏检测异常，按无物理屏处理：" + ex.Message); }

                        // ② 无物理屏（独占 detach）→ 先 /extend 接回，等稳定后重新确认
                        if (ShouldReclaimPhysicalBeforeDisable(physicalOnline))
                        {
                            L("MTT 自动禁用：当前活动屏无物理屏（可能被 Sunshine 独占 detach），先 /extend 接回物理屏…");
                            try { RestorePhysicalDisplay(); }
                            catch (Exception ex) { L("  /extend 接回异常：" + ex.Message); }
                            Thread.Sleep(RestoreSettleMs);
                            try { physicalOnline = HardwareScan.HasPhysicalOutput(); }
                            catch { physicalOnline = false; }
                            L("  接回后在线屏：" + Screens() + "；物理屏=" + (physicalOnline ? "在线" : "仍不在线"));
                        }

                        // ③ 接回后仍无物理屏 → 真放弃（禁了必 0 屏，留 MTT 保命）
                        if (!ShouldDisableMttAfterManager(headlessMtt, managerReady, fullError, physicalOnline))
                        {
                            L("MTT 自动禁用已跳过：接回后仍无真实物理屏在线（禁 MTT 会 0 屏锁死）。MTT 虚拟屏保留。");
                        }
                        else
                        {
                            L($"MTT 自动禁用：项目管理器就绪 + 稳定 {MttDisableSettleSeconds} 秒 + 物理屏在线 → 禁用 MTT");
                            string mttInstance = "";
                            try
                            {
                                mttInstance = DetectCore.Status().VirtualDevs
                                    .FirstOrDefault(v => v.Kind == "MTT" && v.Enabled)?.InstanceId ?? "";
                                if (string.IsNullOrEmpty(mttInstance))
                                {
                                    L("MTT 自动禁用：没有启用中的 MTT 设备，无需禁用。");
                                }
                                else
                                {
                                    string msg = DisplayCore.RestartDisableOnly(mttInstance);
                                    L("MTT 自动禁用结果：" + msg);
                                    Thread.Sleep(2500); // 禁用异步，等设备从拓扑摘掉

                                    // ④ 禁后硬门：0 屏或物理屏丢失 → 立刻回滚重新启用 MTT
                                    int activeCount;
                                    bool physAfter;
                                    try
                                    {
                                        activeCount = HardwareScan.EnumerateActiveOutputs().Count;
                                        physAfter = HardwareScan.HasPhysicalOutput();
                                    }
                                    catch (Exception ex)
                                    {
                                        activeCount = 0; physAfter = false;
                                        L("  禁后屏检测异常：" + ex.Message + "，按 0 屏处理（触发回滚）");
                                    }
                                    L($"  禁后在线屏={activeCount} 块；物理屏={(physAfter ? "在线" : "不在线")}");

                                    if (ShouldRollbackMttDisable(activeCount, physAfter))
                                    {
                                        L("  ⚠ 禁后出现 0 屏 / 物理屏丢失 → 立刻回滚：重新启用 MTT，避免桌面锁死");
                                        string rb = DisplayCore.EnableDevice(mttInstance);
                                        L("  回滚结果：" + rb);
                                        WbhState.Write("mtt-auto-disable-pending",
                                            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | 已自动回滚(0屏)");
                                    }
                                    else
                                    {
                                        WbhState.Remove("mtt-auto-disable-pending");
                                        L("  MTT 已自动禁用，物理屏在线，本地可看、不锁屏。");
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                // 异常路径：尽最大努力把 MTT 启回来
                                if (!string.IsNullOrEmpty(mttInstance))
                                {
                                    try { L("  MTT 禁用异常→兜底重新启用：" + DisplayCore.EnableDevice(mttInstance)); }
                                    catch { /* 兜底也失败只能留标志 */ }
                                }
                                WbhState.Write("mtt-auto-disable-pending", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                                L("⚠ MTT 自动禁用异常：" + ex.Message + "，已留标志 mtt-auto-disable-pending；请手动确认 MTT 状态。");
                            }
                        }
                    }
                }
            }
            else
            {
                // 非无头：启动时 /external 切了物理屏，这里必须 /extend 恢复（无条件恢复铁律）。
                L(generic
                    ? "通用串流模式：关闭独占、归还物理屏（DisplaySwitch /extend）"
                    : "DisplaySwitch /extend（恢复物理屏）");
                try { RunDisplaySwitch("/extend"); }
                catch (Exception ex) { L("恢复物理屏失败，请按 Ctrl+Shift+Alt+X 紧急恢复：" + ex.Message); }

                Thread.Sleep(RestoreSettleMs);
                LM("恢复后在线屏：" + Screens() + " [时序锚点:切屏恢复]");

                // 2026-12-10 用户拍板：这里不做判据。搬窗就是搬窗，一条直线。
                // /extend 只接回物理屏，不会自动搬已打开的窗口；按 EDID 识别物理屏后 SetWindowPos。
                if (headlessMtt)
                {
                    L("无头 MTT：不搬窗口（画面留给平板/串流端）");
                }
                else
                {
                    LM("窗口归位开始（目标：物理屏）[时序锚点:搬窗开始]");
                    try
                    {
                        WindowRelocator.Result reloc = WindowRelocator.MoveToPhysical("Resolve");
                        L(reloc.Ok
                            ? $"窗口归位完成：目标 {reloc.Monitor}（{reloc.Adapter}），搬动 {reloc.Moved} 个，本就在物理屏 {reloc.Already} 个"
                            : $"窗口归位未完全成功：{(string.IsNullOrEmpty(reloc.Reason) ? "未找到达芬奇窗口或识别物理屏失败" : reloc.Reason)}（不影响 GL/假 FULL 判定）");
                    }
                    catch (Exception ex) { L("窗口归位异常（不影响启动）：" + ex.Message); }
                    LM("窗口归位结束 [时序锚点:搬窗完成]");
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

        // ---- 判定（判据与实时预警共用 DetectCore.JudgeGl，杜绝两处漂移）----
        (bool glOnCompute, string glHumanFinal) = DetectCore.JudgeGl(glDevice, report.Topology.ComputeGpus);

        result.GlDevice = glDevice;
        result.InteropOk = interopOk;
        result.FullError = fullError;
        result.InitOk = initOk;
        result.ManagerReady = managerReady;
        result.ManagerSeconds = managerSeconds;

        // 2026-12-09 B 方案补丁3（仅全自动加固）：
        // 旧判据不看 managerReady —— 第一次 MANAGER_SEC=0、从没等到主界面，却写 VERDICT=SUCCESS，
        // 黑等 74 秒还报成功。加固模式要求"主界面就绪"才配叫 SUCCESS；没就绪按超时如实报。
        // 注意：这只改判定文案与历史记录，不改变任何清屏/搬窗/进程动作。
        // 2026-12-10 21:20（总纲附录 I.9）：zeroMonitors 是假 GL/FULL 的根因，
        // 必须能独立把 verdict 判死，绝不能让 initOk && glOnCompute 的"假成功"盖过它。
        bool successCore = initOk && glOnCompute && !fullError && !zeroMonitors;
        result.Verdict = successCore && (!autoHardening || managerReady) ? "SUCCESS"
            : successCore && autoHardening && !managerReady ? "MANAGER-TIMEOUT"
            : fullError ? "FULL_ERROR"
            : zeroMonitors ? "MONITORS-ZERO"
            : initOk && !glOnCompute ? "GL_ON_WRONG_GPU"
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
        // 2026-12-10 22:19 改：headless.mtt 不再结束后禁用 MTT——
        // 不切屏路线下 MTT 屏要保留（22:13 VDD-NOT-READY 就是上次结束后禁用导致下次启不来）；
        // 且 MTT 挂亮机卡 + ICD 引 V100 是正确的可复用现场，不该拆。
        // Zako 无头（headless.zako / launch.headless）也不清：Zako 归 Sunshine，清了毁独占。
        // 2026-12-09 用户拍板：通用串流模式按 00:15 成功路线收尾——不清屏、不恢复默认配置。
        bool shouldAutoClean = !options.NoAutoClean && !generic;
        if (shouldAutoClean)
        {
            // 2026-12-10 用户拍板：直线收尾 —— 缓冲 12 秒 → 禁虚拟屏，一条路走到底。
            // 不判"本次有没有双屏警告"、不判四判据、禁屏后不回读不回滚；
            // 是否该禁、禁几块由 ClearVirtual 自己按设备状态决定（幂等）。
            L(generic
                ? "通用串流模式：亮机卡已在 finally 恢复，现在清虚拟屏"
                : headlessMtt
                ? "无头 MTT：启动结束后禁用 MTT 虚拟屏（Zako 不受影响）"
                : result.Success
                    ? "播放就绪后自动清虚拟屏（诊断已写历史，清屏不影响本次播放）"
                    : $"启动未成功（{result.Verdict}），按约定仍清虚拟屏（诊断已写 launch-history.jsonl）");
            LM("开始缓冲 12 秒，随后禁虚拟屏 [时序锚点:缓冲开始]");
            CleanResult cleanResult = hooks.AutoClean(12);
            LM("虚拟屏清理完成：" + cleanResult.Message + " [时序锚点:禁屏完成]");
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
    // 2026-12-09：JudgeGl 判据已上提到 DetectCore.JudgeGl（判据进核心，唯一实现）。
    // 启动流程与两处环境检测共用这一份，本文件不再保留副本，避免判据漂移。
    // 调用处见本文件两处 DetectCore.JudgeGl(...)。

    /// <summary>按实测值生成黑屏提示文案；首次无固化值退保守描述。</summary>
    /// <summary>
    /// 所有启动模式共用的绑卡提示：读配屏后的真实 friendlyname，显示"哪块虚拟屏绑了什么卡"。
    /// 之前只有日志里有，用户看不到；现在摆到启动过程页时间线。
    /// 只读、不阻止启动——绑错卡的后果由 FULL 判定和这里的前置警告共同呈现。
    /// </summary>
    /// <summary>
    /// 返回 true=已绑算卡 / false=绑错或未绑。日志文案与旧版逐字相同，
    /// 返回值只给全自动加固模式用（绑错即中止），其他入口忽略返回值、行为不变。
    /// 读不到配置时按"未绑"返回 false 并照旧只提示——加固模式会因此保守中止（不黑屏），安全方向。
    /// </summary>
    private static bool LogBindingStatus(string vddTarget, Action<string> L)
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
            return bound;
        }
        catch (Exception ex)
        {
            L("绑卡提示跳过（不影响启动）：" + ex.Message);
            return false;
        }
    }

    // ================= 切屏前后两道屏门（2026-12-10 MTT 卡死事故后加）=================
    /*
     * 事故现场（全部来自日志）：
     *   davinci_resolve.log 14:00:35  GPUDetect ERROR | No Main Display GPU found and no monitors found to match
     *   davinci_resolve.log 14:00:37  Detected 0 monitors:            ← 唯一一次 0 台
     *   resolve_graphics_log 14:00:40 Screen: \\.\DISPLAY22, 1920x1080 ← 屏晚了约 4 秒才出现
     *   davinci_resolve.log 14:01:37  MultiScreen WARN | New monitor is plugged in ... Please restart
     * 对比 Zako 两次成功：13:46 / 13:50 都是 "Detected 1 monitors"（屏在 /external 之前就已存在）。
     *
     * 后果不是"GL 落错卡"（那次 GL 正确落在 V100），而是达芬奇按"无屏"几何建了窗口，
     * 之后屏插回来它不重排，窗口停在无效几何上 —— 用户看到界面却点不进去，
     * 且此时键鼠基本失效，唯一恢复手段是重启电脑。
     *
     * 所以：屏不在，就不许切；切完主屏不对，就不许启动达芬奇。
     */

    /// <summary>把屏种类翻成设备实例 ID（硬件身份）。屏清单里的 DeviceId 用它匹配，不靠名字。</summary>
    private static string InstanceIdOf(string kind)
    {
        if (string.IsNullOrEmpty(kind)) return "";
        try
        {
            DetectReport r = DetectCore.Status();
            VirtualDeviceInfo? v = r.VirtualDevs.FirstOrDefault(x => x.Kind == kind && x.Enabled)
                ?? r.VirtualDevs.FirstOrDefault(x => x.Kind == kind);
            return v?.InstanceId ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 这块屏算不算"目标虚拟屏"。
    /// 精确路径：实例 ID（硬件身份）对齐 —— 首选，不受屏号漂移影响。
    /// 兜底路径：实例 ID 对不上但确实是虚拟屏且有分辨率 —— 放行并记一笔。
    /// 为什么要有兜底：红线是"0 块屏 / 主屏是物理卡"，不是"设备号必须一字不差"；
    /// 判据过严会把用户自己的屏判成不合格，反而卡死启动。
    /// exact=false 表示走了兜底，日志要记下来（设备号可能漂移）。
    /// </summary>
    private static bool AcceptTarget(ScreenInfo s, string instanceId, out bool exact)
    {
        exact = false;
        if (s.Width <= 0 || s.Height <= 0) return false;
        if (!string.IsNullOrEmpty(instanceId) && HardwareScan.DeviceIdsMatch(instanceId, s.DeviceId))
        {
            exact = true;
            return true;
        }
        return HardwareScan.IsVirtualName(s.DeviceString);
    }

    /// <summary>
    /// 切屏前门：等目标虚拟屏真的进入显示枚举（有分辨率），最多 15 秒。
    /// MTT 的 CREATEMONITOR 是异步的，返回 OK 不代表屏已可枚举。
    /// </summary>
    private static bool WaitTargetScreenPresent(string kind, string instanceId, Func<string> screensText, Action<string> L, Action<string> LM)
    {
        var sw = Stopwatch.StartNew();
        int lastReport = -1;

        while (sw.ElapsedMilliseconds < ScreenReadyTimeoutMs)
        {
            var screens = HardwareScan.EnumerateScreens();
            ScreenInfo? hit = screens.FirstOrDefault(s => AcceptTarget(s, instanceId, out _));
            if (hit is not null)
            {
                AcceptTarget(hit, instanceId, out bool exact);
                LM($"切屏前门 ✓：目标虚拟屏已在枚举里 {hit.DeviceString}｜{hit.DeviceName}｜{hit.Width}x{hit.Height}"
                   + $"｜身份对齐={(exact ? "是" : "否（按虚拟屏兜底，记漂移）")}"
                   + $"｜耗时 {sw.ElapsedMilliseconds} ms [时序锚点:屏就绪]");
                return true;
            }

            int sec = (int)(sw.ElapsedMilliseconds / 1000);
            if (sec >= 3 && sec % 3 == 0 && sec != lastReport)
            {
                lastReport = sec;
                L($"  等待虚拟屏出屏… {sec} 秒（当前在线屏：{screensText()}）");
            }
            Thread.Sleep(ScreenPollMs);
        }

        L($"✗ 切屏前门：{ScreenReadyTimeoutMs / 1000} 秒内没等到 {kind} 屏。当前在线屏：{screensText()}");
        return false;
    }

    /// <summary>
    /// 切屏后门：主屏必须已经是目标虚拟屏，且分辨率非 0。
    /// 不满足就不许启动达芬奇 —— 这是"用户被锁死只能重启"的唯一防线。
    /// </summary>
    private static bool WaitPrimaryIsTarget(string kind, string instanceId, Func<string> screensText, Action<string> L, Action<string> LM)
    {
        var sw = Stopwatch.StartNew();
        int lastReport = -1;

        while (sw.ElapsedMilliseconds < ScreenReadyTimeoutMs)
        {
            var screens = HardwareScan.EnumerateScreens();
            ScreenInfo? primary = screens.FirstOrDefault(s => s.IsPrimary);
            if (primary is not null && AcceptTarget(primary, instanceId, out bool exact))
            {
                LM($"切屏后门 ✓：主屏已是目标虚拟屏 {primary.DeviceString}｜{primary.DeviceName}"
                   + $"｜{primary.Width}x{primary.Height}｜坐标({primary.PositionX},{primary.PositionY})"
                   + $"｜身份对齐={(exact ? "是" : "否（按虚拟屏兜底，记漂移）")}"
                   + $"｜耗时 {sw.ElapsedMilliseconds} ms [时序锚点:主屏确认]");
                if (screens.Count > 1)
                    L($"  注意：在线屏不止一块（{screens.Count} 块），主屏已是目标虚拟屏，继续。");
                return true;
            }

            int sec = (int)(sw.ElapsedMilliseconds / 1000);
            if (sec >= 3 && sec % 3 == 0 && sec != lastReport)
            {
                lastReport = sec;
                L(screens.Count == 0
                    ? $"  ⚠ 切屏后 0 块屏，等待拓扑落定… {sec} 秒（此时绝不能启动达芬奇）"
                    : $"  ⚠ 主屏仍是 {(string.IsNullOrEmpty(primary?.DeviceString) ? "未知" : primary!.DeviceString)}，等待… {sec} 秒");
            }
            Thread.Sleep(ScreenPollMs);
        }

        L($"✗ 切屏后门：{ScreenReadyTimeoutMs / 1000} 秒内主屏没变成 {kind} 屏。当前在线屏：{screensText()}");
        return false;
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

    /// <summary>
    /// VddTarget 唯一解析（2026-12-10 21:48 "点 Zako 却标记 MTT" bug 修复）：
    /// 用户明确选的类型（prefer）才是真相源；prefer 为空才回退到探测到的屏类型。
    /// 修复前：无头分支用 FirstOrDefault 遍历"所有已启用虚拟屏"取第一块，
    /// 本机顺序是 MTT 在 Zako 之前 → 点 headless.zako 却标记 MTT、写错 mtt-active.flag。
    /// 非无头分支用 prep.Message.Contains("Zako") 猜文案，同样脆弱。
    /// 抽纯函数供离线正反用例验证（CODEBUDDY.md 判据唯一实现铁律）。
    /// </summary>
    public static string ResolveVddTarget(string? prefer, string? fallback)
    {
        string p = (prefer ?? "").Trim();
        if (p.Equals("Zako", StringComparison.OrdinalIgnoreCase)) return "Zako";
        if (p.Equals("MTT", StringComparison.OrdinalIgnoreCase)) return "MTT";
        string f = (fallback ?? "").Trim();
        if (f.Equals("Zako", StringComparison.OrdinalIgnoreCase)) return "Zako";
        if (f.Equals("MTT", StringComparison.OrdinalIgnoreCase)) return "MTT";
        return "";
    }

    /// <summary>
    /// 方案二执行体：停 Sunshine 会话 + 等显示恢复 + 拓扑稳定。只停会话，不拆屏、不清标志。
    /// 判据全部复用 DisplaySafety（DisplayRestored / AnyStreamActive），不另造一套。
    /// 返回 (是否稳定可启动, 详情)。超时返回 false —— 调用方据此放弃启动（不硬启）。
    /// </summary>
    private static bool StopStreamAndWaitStable(Action<string> log, Action<string> logMs)
    {
        (bool stopOk, string stopErr) = Sunshine.SunshineApi.StopSessions();
        if (!stopOk)
        {
            log("  ✗ 主动停流失败：" + stopErr + "。放弃启动，未碰显示拓扑，你仍可继续串流。");
            return false;
        }
        logMs("  ✓ 停流请求已发出（host_terminate，只停会话不拆屏）[时序锚点:停流命令]");
        log("  平板画面会断——达芬奇启动完成后请在平板手动重连（工具箱无法自动拉起客户端）。");

        // 只认"停流之后新增"的显示恢复事件，避免把停流前的旧事件当真信号。
        var baseline = DisplaySafety.DisplayRestored();
        int baselineLine = baseline.LineNo;
        log($"  显示恢复信号基线：行号={baselineLine}（{baseline.Detail}）");

        var waitSw = System.Diagnostics.Stopwatch.StartNew();
        bool restoreSeen = false;
        int stableSec = 0;
        var restoreSw = System.Diagnostics.Stopwatch.StartNew();
        int totalLimit = GenericStreamStopWaitSeconds + GenericDisplayRestoreWaitSeconds + GenericStreamStableSeconds;
        while (waitSw.Elapsed.TotalSeconds < totalLimit)
        {
            Thread.Sleep(1000);
            if (!DisplaySafety.AnyStreamActive(out _))
            {
                if (!restoreSeen)
                {
                    var restored = DisplaySafety.DisplayRestored();
                    if (restored.Restored && restored.LineNo > baselineLine)
                    {
                        restoreSeen = true;
                        logMs($"  ✓ {restored.Detail}（停流后新增，行号 {baselineLine}→{restored.LineNo}）[时序锚点:显示恢复]");
                    }
                    else if (restoreSw.Elapsed.TotalSeconds >= GenericDisplayRestoreWaitSeconds)
                    {
                        restoreSeen = true;
                        log($"  ⚠ 等 {GenericDisplayRestoreWaitSeconds} 秒未见新显示恢复信号，退回固定缓冲；不影响启动");
                    }
                    else
                    {
                        log($"  串流已停，等 Sunshine 显示恢复… {restoreSw.Elapsed.TotalSeconds:F0}/{GenericDisplayRestoreWaitSeconds} 秒");
                    }
                }
                else
                {
                    stableSec++;
                    log($"  显示已恢复，拓扑稳定 {stableSec}/{GenericStreamStableSeconds} 秒…");
                    if (stableSec >= GenericStreamStableSeconds)
                    {
                        logMs($"  ✓ 拓扑稳定，可以启动达芬奇 [时序锚点:停流完成]");
                        return true;
                    }
                }
            }
            else
            {
                if (stableSec > 0 || restoreSeen) log("  检测到串流又出现（客户端自动重连？），计数清零继续等…");
                stableSec = 0;
                restoreSeen = false;
                restoreSw.Restart();
                log($"  等串流结束… {waitSw.Elapsed.TotalSeconds:F0}/{totalLimit} 秒");
            }
        }
        return false;
    }

    /// <summary>方案二停流等待上限：会话停 + 显示恢复 + 稳定缓冲，三段相加。</summary>
    private const int GenericStreamStopWaitSeconds = 20;

    /// <summary>
    /// 是否需要在启动达芬奇前主动停掉 Sunshine 串流（方案二，2026-12-10 用户拍板"接受手动重连"）。
    ///
    /// 触发条件必须四个全中，缺一不可：
    ///   1. headless（无头串流路线）——普通桌面启动本来就没串流，不碰；
    ///   2. 非 headlessMtt——MTT 是我们自己的屏，Sunshine sealed 独占只针对 Zako；
    ///   3. 目标是 Zako——MTT 路线不受 sealed 影响；
    ///   4. 当前确实在串流——没串流就不用停。
    ///
    /// 根因（21:37 轮转日志实测）：Zako sealed monitor 独占显示栈时，达芬奇 GPUDetect
    /// 启动瞬间枚举到的 V100 adapter 全部 unmatched → "No Main Display GPU found" →
    /// Detected 0 monitors → GL 落 Microsoft D3D12 假卡 → FULL。停流解除 sealed 后
    /// 屏对 DXGI 可见，问题消失。这是纯函数，判定与执行分离，便于正反用例离线验证。
    /// </summary>
    public static bool ShouldStopStreamForZako(bool headless, bool headlessMtt, string vddTarget, bool streaming)
        => headless && !headlessMtt && streaming
           && string.Equals(vddTarget, "Zako", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 无头模式下是否要走"配 MTT 屏挂亮机卡"分支（2026-12-10 22:42 用户拍板 Zako 按钮改造）。
    /// 纯函数：只有明确选了 MTT 或 Zako 两个无头按钮才配屏；prefer 为空（launch.headless 旧入口）
    /// 不主动配屏，保持原只读校验。非 headless 一律不配。
    /// 依据：22:39 headless.mtt 配屏成功、22:37 headless.zako 不配屏失败、22:06 串流类型不是决定因素。
    /// </summary>
    public static bool ShouldConfigureMttScreen(bool headless, bool headlessMtt, string prefer)
    {
        if (!headless) return false;
        if (headlessMtt) return true;
        return string.Equals(prefer, "Zako", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// MTT 无头启动成功后是否自动禁用 MTT（2026-12-11 用户拍板）。
    /// 四个条件缺一不可：必须是 headless.mtt 路径 / 必须到项目管理器 / 必须无 FULL 错误 /
    /// 必须有真实物理屏在线（独显或核显连着的屏）。最后一条是卡死硬门：无物理屏时禁用 MTT
    /// 会让桌面变成 0 块屏，点不了也看不见，唯一恢复手段是重启——保留虚拟屏永远比锁死安全。
    /// 纯函数，判定与执行分离，便于正反用例离线验证。
    /// </summary>
    public static bool ShouldDisableMttAfterManager(
        bool headlessMtt, bool managerReady, bool fullError, bool physicalScreenOnline)
        => headlessMtt && managerReady && !fullError && physicalScreenOnline;

    /// <summary>
    /// 禁用 MTT 前是否要先尝试把物理屏接回来（2026-12-11 01:xx 用户拍板）。
    /// 根因：Sunshine 的 ensure_only_display 独占会把物理屏 detach，活动屏列表只剩 MTT 虚拟屏，
    /// HasPhysicalOutput() 判假 —— 此时直接禁 MTT 会 0 屏锁死。所以先看当前活动屏有没有物理屏：
    /// 没有 → 先 /extend 接回并重新确认；有 → 可直接禁。纯函数，正反用例离线验证。
    /// </summary>
    public static bool ShouldReclaimPhysicalBeforeDisable(bool physicalScreenOnline)
        => !physicalScreenOnline;

    /// <summary>
    /// 禁用 MTT 后是否要立刻回滚（重新启用 MTT）。安全兜底：禁用是异步的，设备从拓扑摘掉后
    /// 若活动屏变 0 块、或连物理屏都不在线了，说明接回失败 —— 必须马上把 MTT 启回来，
    /// 否则桌面 0 屏点不了、只能重启。纯函数，正反用例离线验证。
    /// </summary>
    public static bool ShouldRollbackMttDisable(int activeScreenCount, bool physicalScreenOnline)
        => activeScreenCount <= 0 || !physicalScreenOnline;

    /// <summary>
    /// 无头按钮选中的目标屏类型（2026-12-10 22:53 用户拍板"Zako 停流配 Zako / MTT 停流配 MTT"）。
    /// 纯函数：非无头返回空；Zako 按钮→Zako；MTT 按钮→MTT；prefer 空的旧无头入口→空（走原逻辑）。
    /// </summary>
    public static string HeadlessTargetKind(bool headless, bool headlessMtt, string prefer)
    {
        if (!headless) return "";
        if (headlessMtt) return "MTT";
        if (string.Equals(prefer, "Zako", StringComparison.OrdinalIgnoreCase)) return "Zako";
        if (string.Equals(prefer, "MTT", StringComparison.OrdinalIgnoreCase)) return "MTT";
        return "";
    }

    /// <summary>
    /// 该设备类型是否存在于已枚举的虚拟屏列表（安装检测，纯函数）。
    /// 设备实例被卸载（如 22:45 的 MTT ROOT\DISPLAY\0001 消失）时返回 false → 触发自动重装。
    /// </summary>
    public static bool HasVirtualDevice(IEnumerable<(string Kind, bool Enabled)> devices, string kind)
        => devices.Any(d => string.Equals(d.Kind, kind, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 目标设备是否已存在、但处于禁用——需要启用才能进 ApplyPlan 候选（2026-12-10 23:20）。
    /// 纯函数：只认"同类型且 enabled=false"；不存在(空列表)返回 false（不存在属重装逻辑，不属启用逻辑）。
    /// </summary>
    public static bool NeedsEnable(IEnumerable<(string Kind, bool Enabled)> devices, string kind)
        => devices.Any(d => string.Equals(d.Kind, kind, StringComparison.OrdinalIgnoreCase) && !d.Enabled);

    /// <summary>
    /// 停流后是否需要"补屏"（方案三，2026-12-10 22:06 用户拍板"接受自动补屏"）。
    /// 纯函数：DXGI 已连桌面 output 连续多次为 0 才需要补；读不到/有屏都不补（保守，避免误动设备）。
    /// 判据复用 DxgiScan.IsStableZero，与启动前 DXGI 门同一套。
    /// </summary>
    public static bool NeedsScreenBridge(IReadOnlyList<int> attachedOutputsPerSample, int tailCount)
        => DxgiScan.IsStableZero(attachedOutputsPerSample, tailCount);

    /// <summary>
    /// 方案三执行体：停流稳定后，用 DXGI（达芬奇同款 API）连续采样判断有没有屏。
    ///   · 有屏（≥1 output）→ 直接放行启动（22:06 MTT 串流那种）；
    ///   · 0 屏（22:00 Zako sealed 收屏那种）→ 用现成 MTT bringup 补屏（bindToCompute:false，
    ///     挂亮机卡、GL 由 ICD 引到 V100，= 18:08/22:06 成功配置），补完再检测，有屏才放行；
    ///   · 补屏失败 / 补完仍 0 屏 → 返回 false，调用方放弃启动（不硬启、不碰 Zako）。
    /// 全程不碰 Zako（Sunshine 归属，硬约束）。只补 MTT（工具箱自己的屏）。
    /// </summary>
    /// <summary>
    /// 自动检测并重建虚拟屏驱动（2026-12-10 22:53 用户拍板）。
    /// 设备实例被卸载（如 22:45 MTT ROOT\DISPLAY\0001 消失）时，调 ActionCatalog 的公开安装入口重装，
    /// 不复制重装逻辑（CODEBUDDY.md 一处实现铁律）。重装后重新枚举确认，仍没有则 false（调用方放弃启动）。
    /// kind="Zako" → display.install（用 Sunshine 18.2 驱动）；kind="MTT" → display.install.mtt。
    /// </summary>
    private static bool EnsureVddInstalled(string kind, Action<string> log)
    {
        if (string.IsNullOrEmpty(kind)) return true;

        DetectReport snap = DetectCore.Status();
        var dev = snap.VirtualDevs.FirstOrDefault(
            v => string.Equals(v.Kind, kind, StringComparison.OrdinalIgnoreCase));
        if (dev is null)
        {
            string actionId = kind.Equals("Zako", StringComparison.OrdinalIgnoreCase)
                ? "display.install" : "display.install.mtt";
            log($"  ⚠ {kind} 设备实例不存在（可能被卸载）——自动重装：{actionId}");
            ActionResult install = ActionCatalog.Execute(actionId, confirmed: true);
            foreach (string line in install.Lines) log("    " + line);
            if (!install.Ok)
            {
                log($"  ✗ {kind} 自动重装失败：{install.Message}");
                return false;
            }
            // 重装后重新枚举确认设备真的回来了（不信任安装的自我报告）
            DetectReport after = DetectCore.Status();
            dev = after.VirtualDevs.FirstOrDefault(
                v => string.Equals(v.Kind, kind, StringComparison.OrdinalIgnoreCase));
            if (dev is null)
            {
                log($"  ✗ {kind} 重装报告成功但设备仍未枚举到");
                return false;
            }
            log($"  ✓ {kind} 自动重装后设备已恢复");
        }
        else
        {
            log($"  ✓ {kind} 设备已在（自动检测通过）");
        }

        // 2026-12-10 23:20 用户拍板：MTT 装后默认禁用不出屏（install.mtt 的既有设计），
        // 所以"设备存在"≠"可配屏"——ApplyPlan/Plan 第105行规定 disabled 一票否决、不进候选。
        // 必须先把设备启用，配屏流程才走得下去。Zako 现在是 OK 启用态不会触发本步，
        // 但万一将来被禁用也能自愈（停流后安全门已放行，可安全 Enable）。
        if (NeedsEnable(new[] { (dev.Kind, dev.Enabled) }, kind))
        {
            log($"  ⚠ {kind} 设备存在但处于禁用（装后默认不出屏）——自动启用以配屏…");
            string enableMsg = DisplayCore.EnableDevice(dev.InstanceId);
            log("    " + enableMsg);
            if (!enableMsg.StartsWith("已", StringComparison.Ordinal))
            {
                log($"  ✗ {kind} 启用失败，已放弃启动（不硬启、达芬奇未启）。");
                return false;
            }
            Thread.Sleep(1500); // 等设备在显示拓扑里稳定
            DetectReport re = DetectCore.Status();
            bool nowEnabled = re.VirtualDevs.Any(
                v => string.Equals(v.Kind, kind, StringComparison.OrdinalIgnoreCase) && v.Enabled);
            if (!nowEnabled)
            {
                log($"  ✗ {kind} 启用后复核未生效，已放弃启动。请用「检测」复核设备状态。");
                return false;
            }
            log($"  ✓ {kind} 已启用，接下来由配屏流程出屏。");
        }
        return true;
    }

    private static bool EnsureScreenAfterStop(Action<string> log, Action<string> logMs)
    {
        const int samples = 3;
        const int delayMs = 600;

        // 第一次：DXGI 三次采样，看停流后有没有屏
        var counts = new List<int>();
        for (int s = 1; s <= samples; s++)
        {
            var dx = DxgiScan.Capture();
            int n = dx.Ok ? dx.AttachedOutputs : -1;
            counts.Add(n);
            log($"  停流后 DXGI 屏检测 {s}/{samples}：已连桌面 output = {(n < 0 ? "读不到" : n.ToString())}");
            if (s < samples) Thread.Sleep(delayMs);
        }
        bool readable = counts.All(c => c >= 0);
        string countsText = string.Join("/", counts);
        if (!NeedsScreenBridge(counts, samples))
        {
            log(readable
                ? $"✓ 停流后桌面有屏（{countsText}），直接启动达芬奇"
                : $"⚠ DXGI 采样不全可读（{countsText}），不补屏、不拦启动，交启动后日志门兜底");
            return true;
        }

        // 连续 3 次 0 output → sealed 把屏收走了，补一块 MTT 屏（工具箱自己的，不碰 Zako）
        logMs("  ■ 停流后 DXGI 连续 0 屏，自动补 MTT 屏（挂亮机卡，GL 由 ICD 引到 V100）[时序锚点:补屏]");
        var prep = DisplayCore.ApplyPlan("MTT", apply: true, bindToCompute: false);
        foreach (string step in prep.Steps) log("    " + step);
        log("  补屏结果：" + prep.Message);
        if (!prep.Ok)
        {
            log("  ✗ MTT 补屏失败，放弃启动（不硬启、不碰 Zako）。可连回串流后重试。");
            return false;
        }

        // 补完再检测一次（给设备一点稳定时间）
        Thread.Sleep(1200);
        var after = new List<int>();
        for (int s = 1; s <= samples; s++)
        {
            var dx = DxgiScan.Capture();
            after.Add(dx.Ok ? dx.AttachedOutputs : -1);
            if (s < samples) Thread.Sleep(delayMs);
        }
        if (NeedsScreenBridge(after, samples))
        {
            log($"  ✗ 补屏后 DXGI 仍连续 0 屏（{string.Join("/", after)}），放弃启动（不硬启）。");
            return false;
        }
        logMs($"  ✓ 补屏成功：DXGI 已连桌面 output = {string.Join("/", after)}，可以启动达芬奇 [时序锚点:补屏完成]");
        return true;
    }
}
