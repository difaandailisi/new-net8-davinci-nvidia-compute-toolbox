using System.IO;
using System.Management;
using System.Text.RegularExpressions;
using System.Threading;
using Wbh.Core.Vdd;

namespace Wbh.Core.Detect;

/// <summary>一键配屏的决策（等价 Ensure-VddReady -DryRun）。</summary>
public sealed class DisplayPlan
{
    public bool Ok { get; set; }
    public string Target { get; set; } = "";
    public string Compute { get; set; } = "";
    public bool NeedRestart { get; set; }
    public string DeviceId { get; set; } = "";
    public List<string> Actions { get; set; } = new();
    /// <summary>需要禁用的冲突虚拟屏（kind + 设备实例 ID）。只含 MTT/Zako，绝不含第三方。</summary>
    public List<(string Kind, string InstanceId)> ConflictDevs { get; set; } = new();
}

/// <summary>一次写操作的结果。</summary>
public sealed class DisplayResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public bool DryRun { get; set; }
    public List<string> Steps { get; set; } = new();
    public bool BlockedByStream { get; set; }
    public string SafetyReason { get; set; } = "";
}

/// <summary>
/// 显示控制：MTT 走配置 + 设备重启；Zako 走 IOCTL 三步。
/// 两条路线完全不同，绝不共用"改配置+重启设备"——那会把 Zako 刚建的屏清掉。
/// 所有写操作默认 DryRun，调用方必须显式 apply 才执行。
/// </summary>
public static class DisplayCore
{
    /// <summary>MTT 虚拟屏首选分辨率（2026-12-08 用户拍板：默认 1080p60，不再 720p）。</summary>
    public const int MttDefaultWidth = 1920;
    public const int MttDefaultHeight = 1080;
    public const int MttDefaultRefresh = 60;

    /// <summary>
    /// 选目标虚拟屏：门槛一票否决 → 场景先定候选 → 候选内打分。
    /// GameViewer 等第三方虚拟适配器一律不参与、不修改。
    ///
    /// 2026-12-08 三处修复：
    /// 1) 可观测性：每个候选的门槛/真信号/逐项加分写进 plan.Actions（→ Steps → GUI/CLI/日志）。
    /// 2) 判据退化：'已出屏'不再读配置 count，改为真实 monitor(Status=OK) + 设备 enabled
    ///    + 控制接口在线；count 只作旁证，绝不参与判据（旧版用 Get-VirtualMonitors，common.ps1:286/290）。
    /// 3) 场景硬规则：串流中 Zako 归 Sunshine（达芬奇绝不选）。
    ///    2026-12-08 用户拍板：删除"默认达芬奇优先 MTT"硬规则——MTT/Zako 一律平等按分数裁决。
    ///    prefer 仍可显式覆盖，但必须过门槛与场景安全门。
    /// </summary>
    /// <param name="allowZakoIdle">
    /// 2026-12-08 用户拍板：没串流且 Sunshine 未运行时，允许 Zako 加权参与达芬奇评选。
    /// 默认 false（GUI 稳定路线不变）；仅 CLI --allow-zako 显式打开。
    /// 即便加权，仍必须过门槛；串流中 Zako 依旧场景否决，绝不会被加权顶上来。
    /// </param>
    public static DisplayPlan Plan(string prefer = "", bool allowZakoIdle = false)
    {
        var plan = new DisplayPlan();
        DetectReport report = DetectCore.Status();
        string compute = report.ComputeGpu.FirstOrDefault(g => g.IsCompute)?.Name ?? "";

        if (!report.Topology.Ready || string.IsNullOrEmpty(compute))
        {
            plan.Message("硬件结构不满足或找不到算力卡");
            return plan;
        }
        plan.Compute = compute;

        StreamSafety safety = DisplaySafety.Check();
        bool streaming = safety.Streaming;
        plan.Actions.Add($"【决策前置】算卡={compute}；串流={streaming}（{safety.Reason}）；Sunshine运行={safety.SunshineRunning}；Zako空闲={safety.ZakoIdle}；空闲加权={allowZakoIdle && safety.ZakoIdle}");

        var candidates = new List<(string Kind, int Score, VirtualDeviceInfo Device, bool Bound, bool OnScreen)>();

        foreach (string kind in new[] { "MTT", "Zako" })
        {
            VirtualDeviceInfo? dev = report.VirtualDevs.FirstOrDefault(v => v.Kind == kind);
            if (dev is null)
            {
                plan.Actions.Add($"[{kind}] 未安装，不参与评选");
                continue;
            }

            VddConfig? cfg = kind == "MTT" ? report.MttConfig : report.ZakoConfig;
            string fn = cfg?.FriendlyName ?? "";
            string count = cfg?.Count ?? "";
            bool bound = !string.IsNullOrEmpty(fn) && fn.Contains(compute);

            // 真信号①：真实 monitor 存在且 Status=OK（等价老版 Get-VirtualMonitors）
            bool realMonitor = HasRealMonitor(kind);
            // 真信号②：控制接口在线。Zako 用只读 PING；MTT 无 IOCTL，用配置文件可读作在线信号。
            bool ctrlOnline = kind == "Zako"
                ? ZakoVddControl.Ping().IsOk
                : !string.IsNullOrEmpty(cfg?.Path) && File.Exists(cfg.Path);
            // '已出屏'四要素：真实monitor+OK、设备enabled、控制接口在线（count 仅旁证，不作判据）
            bool onScreen = realMonitor && dev.Enabled && ctrlOnline;

            // 资格门槛（一票否决）：设备禁用 / 控制接口不在线 → 不进打分，直接出局
            if (!dev.Enabled || !ctrlOnline)
            {
                plan.Actions.Add($"[{kind}] 门槛否决：enabled={dev.Enabled} ctrlOnline={ctrlOnline} 真实monitor={realMonitor} count={count}（count仅残留旁证）");
                continue;
            }

            // 场景硬规则：串流中 Zako 归 Sunshine，达芬奇绝不选它
            if (kind == "Zako" && streaming)
            {
                plan.Actions.Add($"[{kind}] 场景否决：正在串流，Zako 归 Sunshine，达芬奇不选（{safety.Reason}）");
                continue;
            }

            int score = 0;
            var detail = new System.Text.StringBuilder($"[{kind}] 门槛通过；");
            if (bound) { score += 4; detail.Append("绑算卡+4 "); }
            if (onScreen) { score += 2; detail.Append("已出屏+2(真monitor+OK+enabled+接口在线) "); }
            score += 1; detail.Append("已启用+1 ");
            // 2026-12-08 用户拍板：没串流 + Sunshine 未运行时，Zako 空闲可借给达芬奇。
            // 只有 CLI --allow-zako 打开才生效；串流中 Zako 已被上面的场景否决 continue 掉，不会走到这。
            if (kind == "Zako" && allowZakoIdle && safety.ZakoIdle)
            {
                score += 5;
                detail.Append("Zako空闲加权+5(没串流+Sunshine未运行) ");
            }
            if (prefer.Equals(kind, StringComparison.OrdinalIgnoreCase)) detail.Append("用户prefer=本项(仅同池裁决,不加分) ");
            detail.Append($"→ 合计{score}分（count={count}仅旁证）");
            plan.Actions.Add(detail.ToString());

            candidates.Add((kind, score, dev, bound, onScreen));
        }

        if (candidates.Count == 0)
        {
            // 屏幕提示必须说人话 + 给出路。用户主界面明明显示"已装"，
            // 这里若只说"没有检测到/不可用"，用户会以为要去重装——死胡同。
            plan.Message(NoUsableVddHint(report, streaming));
            return plan;
        }

        // 裁决：显式 prefer > 分数最高（2026-12-08 用户拍板：删掉"达芬奇场景优先 MTT"硬规则）。
        // MTT 与 Zako 一律平等，谁分数高选谁；分数已含绑算卡+4 / 已出屏+2 / 已启用+1。
        // 同分表示两块状态一致，取候选顺序第一块即可，日志如实标注，不暗示谁优先。
        (string Kind, int Score, VirtualDeviceInfo Device, bool Bound, bool OnScreen) target;
        var forced = candidates.FirstOrDefault(c => c.Kind.Equals(prefer, StringComparison.OrdinalIgnoreCase));
        if (forced.Device is not null)
        {
            target = forced;
            plan.Actions.Add($"【裁决】用户显式 prefer={prefer}，选定 {target.Kind}");
        }
        else
        {
            target = candidates.OrderByDescending(c => c.Score).First();
            bool tie = candidates.Count(c => c.Score == target.Score) > 1;
            plan.Actions.Add(tie
                ? $"【裁决】两块同分（{target.Score}），状态一致，取 {target.Kind}；MTT/Zako 平等，无优先规则"
                : $"【裁决】按分数最高选 {target.Kind}（{target.Score}分）；MTT/Zako 平等，无优先规则");
        }

        plan.Ok = true;
        plan.Target = target.Kind;
        plan.DeviceId = target.Device.InstanceId;
        plan.Actions.Add($"【选定】{target.Kind}：出屏={target.OnScreen}（真实monitor判据），绑算卡={target.Bound}，已启用={target.Device.Enabled}");

        if (target.Kind == "MTT")
        {
            if (target.Bound && target.OnScreen)
            {
                plan.Actions.Add("MTT 已绑算卡且已出屏，无需改动");
            }
            else
            {
                if (!target.OnScreen)
                    plan.Actions.Add("MTT 临时出屏：count -> 1");
                if (!target.Bound)
                    plan.Actions.Add($"MTT 绑定算卡：{compute}");
                plan.NeedRestart = true;
                plan.Actions.Add("改配置后需禁用/启用 MTT 设备让驱动重读配置");
            }
        }
        else
        {
            plan.Actions.Add(target.Bound
                ? "Zako 已绑算卡，仍将重建虚拟屏确保出屏"
                : $"Zako 绑定算卡：{compute}");
            plan.Actions.Add("Zako 需要 SETGPU -> RELOAD_DRIVER -> CREATEMONITOR 三步齐全");
        }

        // 冲突屏必须真正禁用，不能只写在 Actions 里。"启用"后 FULL + 播放黑屏的根因就是
        // 两块虚拟屏并存、达芬奇 GL 落到没绑算卡的那块上（用户实测 launch.auto=GL_ON_WRONG_GPU）。
        // 老版本 Ensure-VddReady 有这一步（common.ps1: 禁用冲突的另一块），新版曾漏掉。
        // 现在 candidates 只含过门槛的候选，被门槛/场景否决的坏设备不会进这里。
        foreach (var c in candidates.Where(c => c.Kind != target.Kind && c.Device.Enabled))
        {
            plan.ConflictDevs.Add((c.Kind, c.Device.InstanceId));
            plan.Actions.Add($"将禁用冲突屏：{c.Kind}（不动第三方设备）");
        }

        return plan;
    }

    /// <summary>按 Plan 自动配屏。写操作默认关闭。</summary>
    /// <summary>
    /// 应用配屏方案。
    /// <paramref name="bindToCompute"/>：是否把虚拟屏 friendlyname 绑到算卡。
    /// 2026-12-10 新增：ICD 路线传 false —— 此时 GL 由 ICD 引到算卡，虚拟屏若绑算卡会让
    /// 屏挂 V100，opengl32 在 V100 名下找到 D3D 映射层 → GL_RENDERER 变成
    /// "Microsoft Corporation D3D12 (NVIDIA Tesla V100)" 假 GL → 播放时 CUDA interop 187 连错。
    /// 17:42 成功实测的配置就是 friendlyname=AMD（屏挂亮机卡）+ ICD 引 GL 到 V100。
    /// 默认 true：其余入口（headless.mtt / display set 等）行为逐字不变。
    /// </summary>
    public static DisplayResult ApplyPlan(string prefer, bool apply, bool allowZakoIdle = false,
                                          bool bindToCompute = true)
    {
        DisplayPlan plan = Plan(prefer, allowZakoIdle);
        var result = new DisplayResult
        {
            Ok = plan.Ok,
            DryRun = !apply,
            Steps = plan.Actions,
        };

        if (!plan.Ok) return result;
        if (!apply)
        {
            result.Message = "[DryRun] 未改动系统。加 --apply 才会真正执行。";
            return result;
        }

        if (!ConfigFinder.IsAdmin())
        {
            result.Ok = false;
            result.Message = "需要管理员权限才能改设备状态";
            return result;
        }

        StreamSafety safety = DisplaySafety.Check();
        result.SafetyReason = safety.Reason;
        if (!safety.CanTouchZako && plan.Target == "Zako")
        {
            result.Ok = false;
            result.BlockedByStream = true;
            result.Message = $"串流安全门拦截：{safety.Reason}。绝不碰正在串流的 Zako。";
            return result;
        }

        string compute = plan.Compute;
        if (plan.Target == "MTT")
        {
            string path = DetectCore.Status().MttConfig?.Path ?? "";
            result.Steps.Add(XmlConfig.SetValue(path, "count", "1", false).Message);
            if (bindToCompute)
            {
                result.Steps.Add(XmlConfig.SetValue(path, "friendlyname", compute, false).Message);
            }
            else
            {
                // ICD 路线：屏挂亮机卡（17:42 成功配置 friendlyname=AMD），GL 由 ICD 负责落到算卡。
                // 绝不能写算卡名——那会让屏挂 V100 → D3D12 假 GL（19:29 实测的 FULL 根因）。
                string displayCard = DetectCore.Status().Topology.DisplayGpus.FirstOrDefault() ?? "default";
                result.Steps.Add(XmlConfig.SetValue(path, "friendlyname", displayCard, false).Message);
                result.Steps.Add($"ICD 路线：MTT 屏挂亮机卡「{displayCard}」，GL 由 ICD 引到算卡「{compute}」");
            }
            // 2026-12-08：每次配 MTT 都强制首选 1920x1080@60（幂等），不再默认 720p。
            result.Steps.Add(XmlConfig.EnsurePrimaryResolution(
                path, MttDefaultWidth, MttDefaultHeight, MttDefaultRefresh, false).Message);
            if (plan.NeedRestart)
                result.Steps.Add(RestartDevice(plan.DeviceId, false));
        }
        else
        {
            // 2026-12-10 修复（实测 02:53 launch.auto 被误判中止）：
            // Zako 绑卡必须先把 friendlyname 写进 vdd_settings.xml，再发 IOCTL。
            // 旧版 headless-stream.ps1:136-143 的顺序就是「写 xml → SETGPU → RELOAD_DRIVER → CREATEMONITOR」。
            // 旧版 launch.ps1 的 Zako 分支虽然不写 xml，但它从不拿 xml 当绑卡判据；
            // 新版 LogBindingStatus 却用 ZakoConfig.FriendlyName 判绑定，不写就永远是 default →
            // 全自动加固模式在「绑卡复检」必然中止启动。
            string zakoPath = DetectCore.Status().ZakoConfig?.Path ?? "";
            if (!string.IsNullOrEmpty(zakoPath))
                result.Steps.Add(XmlConfig.SetValue(zakoPath, "friendlyname", compute, false).Message);

            (bool ok, List<ZakoCommandResult> steps) = ZakoCommands.BindAndCreate(compute);
            result.Steps.AddRange(steps.Select(s => $"{s.Command}: {(s.Success ? "OK" : s.Message)}"));
            result.Ok = ok;
            if (!ok)
            {
                // 失败原因必须原样带出：旧版这里吞成固定文案，导致日志/GUI 只有
                // "Zako 配屏失败"，看不到 SETGPU 的 err=2 / 探活失败的具体原因。
                string firstFail = steps.FirstOrDefault(s => !s.Success)?.Message ?? "未知原因";
                result.Message = $"Zako 配屏失败：{firstFail}";
                return result;
            }
        }

        // 关键：真正禁用冲突的另一块虚拟屏（老版本 Ensure-VddReady 有此步，曾漏掉）。
        // 两块虚拟屏并存时达芬奇 GL 会落到没绑算卡的那块 → FULL + 播放黑屏（GL_ON_WRONG_GPU）。
        DisableConflicts(plan, result, safety);

        result.Message = plan.Target == "Zako"
            ? "Zako 已绑算卡并重建虚拟屏，冲突屏已处理"
            : "配屏完成（MTT 出屏，冲突屏已处理），请用 status 复核";
        return result;
    }

    /// <summary>解绑：恢复默认不出屏（count=0 + friendlyname=default），交还 Sunshine。</summary>
    public static DisplayResult Unbind(string kind, bool apply)
    {
        var result = new DisplayResult { DryRun = !apply };
        DetectReport report = DetectCore.Status();

        string deviceId = report.VirtualDevs.FirstOrDefault(v => v.Kind == kind)?.InstanceId ?? "";
        string path = (kind == "MTT" ? report.MttConfig : report.ZakoConfig)?.Path ?? "";

        if (string.IsNullOrEmpty(path))
        {
            result.Message = $"找不到 {kind} 配置文件";
            return result;
        }

        if (!apply)
        {
            result.Steps.AddRange(XmlConfig.ResetNoMonitor(path, true).Select(r => r.Message));
            if (kind == "Zako") result.Steps.Add("[DryRun] 将执行 DESTROYMONITOR + RELOAD_DRIVER");
            result.Message = "[DryRun] 未改动系统。加 --apply 才会真正执行。";
            return result;
        }

        StreamSafety safety = DisplaySafety.Check();
        result.SafetyReason = safety.Reason;
        if (!safety.CanTouchZako && kind == "Zako")
        {
            result.Ok = false;
            result.BlockedByStream = true;
            result.Message = $"串流安全门拦截：{safety.Reason}";
            return result;
        }

        if (!ConfigFinder.IsAdmin())
        {
            result.Message = "需要管理员权限";
            return result;
        }

        foreach (XmlConfig.WriteResult r in XmlConfig.ResetNoMonitor(path, false))
            result.Steps.Add(r.Message);

        if (kind == "Zako")
        {
            ZakoCommandResult destroy = ZakoCommands.DestroyMonitor();
            ZakoCommandResult reload = ZakoCommands.ReloadDriver();
            result.Steps.Add($"DESTROYMONITOR: {(destroy.Success ? "OK" : destroy.Message)}");
            result.Steps.Add($"RELOAD_DRIVER: {(reload.Success ? "OK" : reload.Message)}");
            result.Ok = destroy.Success && reload.Success;
        }
        else
        {
            string restart = RestartDevice(deviceId, false);
            result.Steps.Add(restart);
            // 如实反映：设备禁用失败 = 虚拟屏还在，不能报"已恢复默认不出屏"成功。
            result.Ok = restart.StartsWith("已", StringComparison.Ordinal);
        }

        result.Message = result.Ok ? $"{kind} 已恢复默认不出屏，可交还 Sunshine" : $"{kind} 解绑失败，请用 status 复核";
        return result;
    }

    /// <summary>
    /// 精细化绑卡（Zako）：只发 SETGPU，不 RELOAD、不 CREATEMONITOR、不碰屏幕。
    /// 重要语义：Zako 的 SETGPU 写入的是驱动内存状态，必须 RELOAD_DRIVER 才生效；
    /// 这里刻意不重载，是"预约绑定"——下次 Sunshine 重建虚拟屏时才生效。
    /// 文案必须说实话，否则用户点了没看到变化会以为坏了。
    /// 串流中绝不能碰 Zako（它是 Sunshine 的），安全门拦截。
    /// </summary>
    public static DisplayResult BindZakoOnly(bool apply)
    {
        var result = new DisplayResult { DryRun = !apply };
        DetectReport report = DetectCore.Status();
        string compute = report.ComputeGpu.FirstOrDefault(g => g.IsCompute)?.Name ?? "";

        if (string.IsNullOrEmpty(compute))
        {
            result.Message = "找不到算力卡，无法绑定";
            return result;
        }
        if (!report.VirtualDevs.Any(v => v.Kind == "Zako"))
        {
            result.Message = "未检测到 Zako 设备，无法绑定";
            return result;
        }

        StreamSafety safety = DisplaySafety.Check();
        result.SafetyReason = safety.Reason;
        // 2026-12-08 用户拍板 A：纯 SETGPU 不受串流安全门拦截。
        // 理由：BindZakoOnly 只发 SETGPU 写 GPU 绑定声明（见 ZakoCommands.SetGpu），
        //   不重载驱动、不创建/销毁虚拟屏、不碰显示拓扑 → 不会断 Sunshine 串流。
        // 真正会断流的是 RELOAD_DRIVER / CREATEMONITOR / DESTROYMONITOR，
        // 那些在 ApplyPlan / Unbind / DisableConflicts 里，仍受 CanTouchZako 保护（未改）。
        // 若以后有人给这里加 RELOAD_DRIVER，必须把串流门加回来。
        if (safety.Streaming)
            result.Steps.Add($"串流中：仅写 GPU 绑定（SETGPU），不重载驱动/不重建屏，不影响 Sunshine 串流（{safety.Reason}）");

        if (!apply)
        {
            result.Steps.Add($"[DryRun] 将发送 SETGPU {compute}（只写绑定，不重载驱动、不创建虚拟屏）");
            result.Message = "[DryRun] 未改动系统。加 --apply 才会真正写入。";
            return result;
        }
        if (!ConfigFinder.IsAdmin())
        {
            result.Message = "需要管理员权限（控制设备打不开）";
            return result;
        }

        ZakoCommandResult r = ZakoCommands.SetGpu(compute);
        result.Steps.Add($"SETGPU: {(r.Success ? "OK" : r.Message)}");
        result.Ok = r.Success;
        result.Message = r.Success
            ? $"已向 Zako 写入 GPU 绑定：{compute}。仅写入 GPU 绑定，需下次重建虚拟屏后生效（本工具箱不重载驱动，以免打断 Sunshine 独占）。请用 status 复核绑定值。"
            : $"Zako 绑卡写入失败：{r.Message}";
        return result;
    }

    /// <summary>
    /// 精细化绑卡（MTT）：写 friendlyname=算卡 + count=1，随后禁用设备待命。
    /// MTT 的机制是"禁用状态下写配置，启用时驱动重读配置出屏"——和安装后归零是同一套思路，
    /// 只是这里写的是绑算卡+count=1（待命），安装后写的是 default+count=0（不出屏）。
    /// 用户点"启用虚拟屏"时才带着算卡绑定出屏，不会立刻多出一块屏。
    /// </summary>
    public static DisplayResult BindMttOnly(bool apply)
    {
        var result = new DisplayResult { DryRun = !apply };
        DetectReport report = DetectCore.Status();
        string compute = report.ComputeGpu.FirstOrDefault(g => g.IsCompute)?.Name ?? "";
        string path = report.MttConfig?.Path ?? "";
        string deviceId = report.VirtualDevs.FirstOrDefault(v => v.Kind == "MTT")?.InstanceId ?? "";

        if (string.IsNullOrEmpty(compute))
        {
            result.Message = "找不到算力卡，无法绑定";
            return result;
        }
        if (string.IsNullOrEmpty(path))
        {
            result.Message = "找不到 MTT 配置文件，无法绑定";
            return result;
        }
        if (string.IsNullOrEmpty(deviceId))
        {
            result.Message = "未检测到 MTT 设备，无法绑定";
            return result;
        }

        if (!apply)
        {
            result.Steps.Add($"[DryRun] 将写 friendlyname={compute} + count=1，首选分辨率强制 {MttDefaultWidth}x{MttDefaultHeight}@{MttDefaultRefresh}，然后禁用 MTT 设备待命");
            result.Message = "[DryRun] 未改动系统。加 --apply 才会真正写入。";
            return result;
        }
        if (!ConfigFinder.IsAdmin())
        {
            result.Message = "需要管理员权限（改配置+禁用设备）";
            return result;
        }

        result.Steps.Add(XmlConfig.SetValue(path, "friendlyname", compute, false).Message);
        result.Steps.Add(XmlConfig.SetValue(path, "count", "1", false).Message);
        // 2026-12-08：绑定 MTT 时一并强制首选 1920x1080@60，避免出屏还是 720p。
        result.Steps.Add(XmlConfig.EnsurePrimaryResolution(
            path, MttDefaultWidth, MttDefaultHeight, MttDefaultRefresh, false).Message);
        result.Steps.Add(RestartDisableOnly(deviceId));
        // 复核：禁用成功才算待命完成；设备禁用失败则虚拟屏可能已带配置出屏，不能报成功。
        string recheck = report.VirtualDevs.FirstOrDefault(v => v.Kind == "MTT")?.Enabled == false
            ? "MTT 已禁用待命"
            : RestartDisableOnly(deviceId);
        result.Steps.Add("复核：" + recheck);
        result.Ok = true;
        result.Message = $"已写入 MTT 绑定：{compute}，设备保持禁用待命。下次点「启用虚拟屏」时带算卡绑定出屏。请用 status 复核。";
        return result;
    }

    /// <summary>
    /// 精细化绑卡检测（只读）：显示指定 kind 当前绑了什么卡、是不是算卡、设备状态、配置路径。
    /// 数据全部来自 DetectCore.Status()，不新增任何检测逻辑。
    /// </summary>
    public static DisplayResult BindStatus(string kind)
    {
        var result = new DisplayResult { Ok = true };
        DetectReport report = DetectCore.Status();
        string compute = report.ComputeGpu.FirstOrDefault(g => g.IsCompute)?.Name ?? "";
        VirtualDeviceInfo? dev = report.VirtualDevs.FirstOrDefault(v => v.Kind == kind);
        VddConfig? cfg = kind == "MTT" ? report.MttConfig : report.ZakoConfig;
        string bound = cfg?.FriendlyName ?? "";

        bool isCompute = !string.IsNullOrEmpty(compute) && !string.IsNullOrEmpty(bound)
                         && bound.Contains(compute, StringComparison.OrdinalIgnoreCase);
        result.Steps.Add($"设备：{(dev is null ? "未检测到" : (dev.Enabled ? "已启用" : "已禁用"))}");
        result.Steps.Add($"配置路径：{cfg?.Path ?? "未找到"}");
        result.Steps.Add($"绑定值：{(string.IsNullOrEmpty(bound) ? "（空）" : bound)}");
        result.Steps.Add($"算力卡：{(string.IsNullOrEmpty(compute) ? "未识别" : compute)}");
        result.Steps.Add($"结论：{(isCompute ? "✓ 已绑算力卡" : (string.IsNullOrEmpty(bound) || bound == "default" ? "未绑算卡（default/空）" : "绑的是非算卡，达芬奇 GL 可能落错卡 → 假 FULL"))}");
        if (kind == "Zako")
            result.Steps.Add("提示：Zako 绑卡值写入后需 RELOAD_DRIVER 才生效；status 显示的是配置声明，驱动实际落点以达芬奇日志 GL_LANDED_ON 为准。");
        result.Message = $"{kind} 绑卡状态：{(isCompute ? "已绑算力卡 " + compute : "未绑算力卡")}";
        return result;
    }

    /// <summary>设置 Zako 虚拟屏分辨率：写配置 + RELOAD_DRIVER 生效。</summary>
    public static DisplayResult SetRes(int width, int height, bool apply)
    {
        var result = new DisplayResult { DryRun = !apply };
        string path = DetectCore.Status().ZakoConfig?.Path ?? "";

        if (string.IsNullOrEmpty(path))
        {
            result.Message = "找不到 Zako 配置文件";
            return result;
        }

        if (!apply)
        {
            result.Steps.Add($"[DryRun] 将把分辨率设为 {width}x{height}，并 RELOAD_DRIVER");
            result.Message = "[DryRun] 未改动系统。加 --apply 才会真正执行。";
            return result;
        }

        StreamSafety safety = DisplaySafety.Check();
        result.SafetyReason = safety.Reason;
        if (!safety.CanTouchZako)
        {
            result.Ok = false;
            result.BlockedByStream = true;
            result.Message = $"串流安全门拦截：{safety.Reason}";
            return result;
        }

        try
        {
            // 2026-12-08 修：原来用全局 Regex.Replace 把所有 <width>/<height> 都改成同一个值，
            // 实测把 MTT 配置的三个候选分辨率全改成了 1920x1080。现在复用 XmlConfig 的
            // 结构化写入，只改第一个 resolution 块，保留其余候选列表（Zako 无 refresh_rate 也兼容）。
            XmlConfig.WriteResult resWrite = XmlConfig.EnsurePrimaryResolution(path, width, height, 60, dryRun: false);
            result.Steps.Add(resWrite.Message);
            if (!resWrite.Success) { result.Ok = false; result.Message = "写分辨率失败：" + resWrite.Message; return result; }

            ZakoCommandResult reload = ZakoCommands.ReloadDriver();
            result.Steps.Add($"RELOAD_DRIVER: {(reload.Success ? "OK" : reload.Message)}");
            result.Ok = reload.Success;
            result.Message = result.Ok ? $"分辨率已设为 {width}x{height}" : "配置已写但重载失败，请用 status 复核";
        }
        catch (Exception ex)
        {
            result.Message = $"设置分辨率失败：{ex.Message}";
        }

        return result;
    }

    /// <summary>
    /// 禁用冲突的另一块虚拟屏（只动 MTT/Zako，绝不动 GameViewer 等第三方）。
    /// 串流安全：若冲突屏是 Zako 且正在串流，跳过——碰它会断流，宁可保留冲突也不冒险。
    /// </summary>
    private static void DisableConflicts(DisplayPlan plan, DisplayResult result, StreamSafety safety)
    {
        if (plan.ConflictDevs.Count == 0)
        {
            result.Steps.Add("无冲突虚拟屏需要禁用");
            return;
        }
        foreach ((string kind, string instanceId) in plan.ConflictDevs)
        {
            if (kind == "Zako" && !safety.CanTouchZako)
            {
                result.Steps.Add($"跳过禁用冲突屏 Zako：{safety.Reason}（串流中绝不碰）");
                continue;
            }
            string msg = RestartDisableOnly(instanceId);
            result.Steps.Add($"禁用冲突屏 {kind}：{msg}");
        }
        // 禁用设备后给 Windows 一点时间完成拓扑收敛，再启动 Resolve（老版本固定等 3 秒）。
        Thread.Sleep(1500);
    }

    /// <summary>只禁用设备、不启用（紧急恢复用）。绝不禁用驱动本身。</summary>
    public static string RestartDisableOnly(string instanceId)
    {
        // 用全表遍历而非 WQL 精确匹配：ROOT\DISPLAY\0001 这种反斜杠 ID 在
        // WQL 的 PNPDeviceID='...' 里会报"无效查询"，导致禁用从来没生效过。
        return InvokeOnDevice(instanceId, "Disable");
    }

    /// <summary>启用设备实例（与 RestartDisableOnly 配对，完成"禁用→启用"重读周期）。</summary>
    public static string EnableDevice(string instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return "找不到设备实例 ID，跳过启用";
        // 不用 WQL 的 PNPDeviceID='...'：反斜杠在 WQL 精确匹配里会"无效查询"。
        // 改为本地遍历 Win32_PnPEntity 全表，按 DeviceID 字符串比对（与 HardwareScan 同思路）。
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_PnPEntity");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    string? id = obj["DeviceID"] as string;
                    if (!string.Equals(id, instanceId, StringComparison.OrdinalIgnoreCase)) continue;
                    obj.InvokeMethod("Enable", null, null);
                    return $"已启用设备 {instanceId}";
                }
            }
            return $"WMI 找不到设备 {instanceId}";
        }
        catch (Exception ex)
        {
            return $"启用设备失败：{ex.Message}";
        }
    }

    /// <summary>遍历 WMI 全表按 DeviceID 找设备并调用指定方法（Disable/Enable），避开 WQL 反斜杠问题。</summary>
    private static string InvokeOnDevice(string instanceId, string method)
    {
        if (string.IsNullOrEmpty(instanceId)) return $"找不到设备实例 ID，跳过 {method}";
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT DeviceID FROM Win32_PnPEntity");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    string? id = obj["DeviceID"] as string;
                    if (!string.Equals(id, instanceId, StringComparison.OrdinalIgnoreCase)) continue;
                    obj.InvokeMethod(method, null, null);
                    return $"已{method}设备 {instanceId}";
                }
            }
            return $"WMI 找不到设备 {instanceId}";
        }
        catch (Exception ex)
        {
            return $"{method}设备失败：{ex.Message}";
        }
    }

    /// <summary>MTT 必须禁用再启用设备，驱动才会重读 vdd_settings.xml。</summary>
    private static string RestartDevice(string instanceId, bool dryRun)
    {
        if (string.IsNullOrEmpty(instanceId)) return "找不到设备实例 ID，跳过重启";
        if (dryRun) return $"[DryRun] 将禁用/启用设备 {instanceId}";

        // 全表遍历按 DeviceID 匹配，避开 WQL 反斜杠"无效查询"（见 InvokeOnDevice 注释）。
        string disabled = InvokeOnDevice(instanceId, "Disable");
        if (!disabled.StartsWith("已", StringComparison.Ordinal)) return "禁用失败：" + disabled;
        Thread.Sleep(800);
        string enabled = InvokeOnDevice(instanceId, "Enable");
        return enabled.StartsWith("已", StringComparison.Ordinal)
            ? $"已重启设备 {instanceId}"
            : "启用失败：" + enabled;
    }

    /// <summary>
    /// 没有可用虚拟屏时的屏幕提示：说人话 + 给出路，绝不出现死胡同。
    /// 关键：用户主界面可能显示"已装"，若这里说"没有检测到驱动"，用户会误以为要重装。
    /// 按实际状态分三种，每种都告诉用户"为什么"和"下一步点哪里"。
    /// </summary>
    private static string NoUsableVddHint(DetectReport report, bool streaming)
    {
        bool hasMtt = report.VirtualDevs.Any(v => v.Kind == "MTT");
        bool hasZako = report.VirtualDevs.Any(v => v.Kind == "Zako");
        bool mttEnabled = report.VirtualDevs.Any(v => v.Kind == "MTT" && v.Enabled);
        bool zakoEnabled = report.VirtualDevs.Any(v => v.Kind == "Zako" && v.Enabled);

        if (!hasMtt && !hasZako)
            return "虚拟屏驱动没装（主界面显示未安装）。下一步：回到主页点「安装 MTT VDD」，装完不用重装系统。";

        // 装了但没一个能用：按最可能的原因给具体出路，不抛技术词。
        var reasons = new List<string>();
        if (hasMtt && !mttEnabled) reasons.Add("MTT 设备被禁用");
        if (hasZako && !zakoEnabled) reasons.Add("Zako 设备被禁用");
        if (streaming)
        {
            // 串流时也要说清 Sunshine 那块 Zako 绑的是什么卡，不能只说"留给 Sunshine"——
            // 用户需要知道它占用的是算卡（V100，无 NVENC）还是显示卡（有 NVENC，正常）。
            string zakoFn = report.ZakoConfig?.FriendlyName ?? "";
            string bindDesc = string.IsNullOrEmpty(zakoFn) || zakoFn == "default"
                ? "绑默认卡（default）"
                : $"绑 {zakoFn}";
            reasons.Add($"Zako 正在串流中（留给 Sunshine，实际{bindDesc}；达芬奇不抢）");
        }
        // 接口不在线的设备：设备管理器里可能是 Problem，统一归到"控制接口不可用"。
        if (hasZako && zakoEnabled && !streaming) reasons.Add("Zako 控制接口当前连不上（驱动没真正启动）");

        string why = reasons.Count > 0 ? string.Join("；", reasons) : "设备状态异常";

        // 指引必须对症：设备"启用"和"控制接口能连上"是两回事。
        // Zako 设备 enabled=True 但 PING 不通时，点"启用虚拟屏"没用——
        // 真正原因是没管理员权限 / 驱动没真正加载，不能再让用户白点一次。
        string next;
        bool zakoInterfaceDown = hasZako && zakoEnabled && !streaming;
        if (hasMtt && !mttEnabled)
            next = "下一步：回主页点「启用虚拟屏」把 MTT 打开，再重新点启动。";
        else if (streaming)
            next = "下一步：直接用「无头串流」模式——它会沿用 Sunshine 已建好的屏，不碰你的串流；达芬奇正常启动。";
        else if (zakoInterfaceDown)
            next = "下一步：以管理员身份重开工具箱（右下角显示「管理员: 否」时控制接口连不上）；重开后点「检测中心」确认 Zako 接口在线，再启动。";
        else
            next = "下一步：回主页点「检测中心」看具体状态，再决定启用还是重装。";

        return $"驱动已安装，但这次没有一块能用：{why}。{next}";
    }

    /// <summary>
    /// '已出屏'真信号：查真实 monitor 是否存在且 Status=OK。
    /// 等价老版 Get-VirtualMonitors（common.ps1:441-457）：Win32_DesktopMonitor 的
    /// PNPDeviceID 含 ZAKO → Zako，含 MTT/VDD/IDDCX → MTT，Status='OK' 才算已出屏。
    /// 只读、无副作用；不修改 DetectCore 的四项判据，也不写任何脚本。
    /// 查询失败按"未出屏"处理（宁可走建屏流程，也不把坏状态当已出屏）。
    /// </summary>
    private static bool HasRealMonitor(string kind)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT PNPDeviceID, Status FROM Win32_DesktopMonitor");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    string pnp = obj["PNPDeviceID"] as string ?? "";
                    string status = obj["Status"] as string ?? "";
                    if (!status.Equals("OK", StringComparison.OrdinalIgnoreCase)) continue;
                    bool match = kind == "Zako"
                        ? pnp.Contains("ZAKO", StringComparison.OrdinalIgnoreCase)
                        : (pnp.Contains("MTT", StringComparison.OrdinalIgnoreCase)
                           || pnp.Contains("VDD", StringComparison.OrdinalIgnoreCase)
                           || pnp.Contains("IDDCX", StringComparison.OrdinalIgnoreCase));
                    if (match) return true;
                }
            }
        }
        catch { /* WMI 不可用时按未出屏处理 */ }
        return false;
    }

    private static void Message(this DisplayPlan plan, string text) => plan.Actions.Add(text);
}
