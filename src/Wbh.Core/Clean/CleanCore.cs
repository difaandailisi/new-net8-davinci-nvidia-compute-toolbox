using System.Diagnostics;
using Wbh.Core.Detect;
using Wbh.Core.Hardware;
using Wbh.Core.Launch;
using Wbh.Core.State;
using Wbh.Core.Vdd;

namespace Wbh.Core.Clean;

public sealed class CleanResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public List<string> Steps { get; set; } = new();
    public bool ZakoSkipped { get; set; }
    public int Failures { get; set; }
}

/// <summary>
/// 清理与恢复。合并 reset-stuck / screen-clean / play-clean / history：
///   ClearVirtual  - 播放就绪后清虚拟屏（默认不出屏，播完恢复）
///   ResetStuck    - 一键清残留（标志文件 + 多余进程 + 虚拟屏）
///   History       - 启动历史（成功/失败都记，最多 200 行）
///
/// 幂等：重复调用无害。串流保护优先：stream-mode 或活动串流时 Zako 完全不碰。
/// 绝不禁用 VDD 驱动本身（本机曾因禁用虚拟显示驱动导致系统卡死）。
/// </summary>
public static class CleanCore
{
    /// <summary>
    /// 播放就绪后自动清虚拟屏。GL context 在启动瞬间已固化到算卡，
    /// 之后禁用 MTT / Zako 回 default 都不影响本次播放（用户实测）。
    /// </summary>
    public static CleanResult ClearVirtual(int delaySeconds = 12, bool apply = true)
    {
        var result = new CleanResult { Ok = true };
        void Step(string s) { result.Steps.Add(s); }

        if (!apply)
        {
            result.Message = $"[DryRun] 将缓冲 {delaySeconds} 秒后清虚拟屏（MTT 回 default+禁用设备；Zako 回 default+DESTROYMONITOR，串流中跳过）";
            return result;
        }

        if (delaySeconds > 0)
        {
            Step($"缓冲 {delaySeconds} 秒（让你先进项目点播放确认画面在动）");
            Thread.Sleep(TimeSpan.FromSeconds(delaySeconds));
        }

        DetectReport report = DetectCore.Status();

        // --- MTT：恢复默认配置 + 禁用设备实例 ---
        if (report.MttConfig is { } mttCfg)
        {
            foreach (XmlConfig.WriteResult r in XmlConfig.ResetNoMonitor(mttCfg.Path, dryRun: false))
            {
                Step(r.Message);
                if (!r.Success) result.Failures++;
            }
        }
        // 2026-12-10 MTT 卡死事故：禁用虚拟设备 = 这块适配器整个从系统消失。
        // 如果此刻物理屏还没回来（/extend 没生效、物理屏被关、或它本来就没接），
        // 桌面会变成 0 块屏 —— 用户点不了、看不见，唯一恢复手段是重启电脑。
        // 所以：先确认有物理输出在线，再禁；没有就跳过并说清原因。
        // 保留一块看不见的虚拟屏，永远比把用户锁死安全。
        bool mttKept = false;
        List<VirtualDeviceInfo> mttEnabled = report.VirtualDevs
            .Where(v => v.Kind == "MTT" && v.Enabled).ToList();

        if (mttEnabled.Count > 0 && !HardwareScan.HasPhysicalOutput())
        {
            mttKept = true;
            Step("⚠ 物理屏当前不在线，暂不禁用 MTT（禁了桌面会变成 0 块屏，只能重启）");
            Step("  在线屏：" + HardwareScan.DescribeScreens());
            Step("  下一步：确认物理屏恢复后，再点一次「清理虚拟屏」即可收回");
        }
        else
        {
            foreach (VirtualDeviceInfo d in mttEnabled)
            {
                string msg = DisplayCore.RestartDisableOnly(d.InstanceId);
                Step("MTT 禁用：" + msg);
                if (msg.StartsWith("禁用设备失败", StringComparison.Ordinal)) result.Failures++;
            }
        }
        WbhState.Remove(WbhState.MttActive);

        // --- Zako：串流保护优先 ---
        StreamSafety safety = DisplaySafety.Check();
        // 2026-12-08 修：改走统一判据，超时的僵尸 stream-mode 标志会自动复位，
        // 不再让 Zako 在所有清理里被永久跳过。
        bool streamLocked = DisplaySafety.StreamModeLocked(out string streamLockReason);
        Step("串流标志判据：" + streamLockReason);
        if (WbhState.Exists(WbhState.ZakoActive) || report.ZakoConfig is not null)
        {
            if (streamLocked || safety.Streaming)
            {
                result.ZakoSkipped = true;
                Step(streamLocked
                    ? "串流模式保护有效：Zako 完全不碰"
                    : $"检测到活动串流会话（{safety.Client}）：Zako 完全不碰");
            }
            else
            {
                Step("Sunshine 无活动串流会话，安全清理 Zako 虚拟屏");
                if (report.ZakoConfig is { } zakoCfg)
                {
                    foreach (XmlConfig.WriteResult r in XmlConfig.ResetNoMonitor(zakoCfg.Path, dryRun: false))
                    {
                        Step(r.Message);
                        if (!r.Success) result.Failures++;
                    }
                }
                // 幂等：只有确实创建过虚拟屏（ZakoActive 标志）才销毁。
                // 之前只要装了 Zako 驱动就销毁，"无 monitor 可销毁"被算成失败——
                // 用户实测的"清理完成但有 1 项失败"就是这个误报。
                if (WbhState.Exists(WbhState.ZakoActive))
                {
                    ZakoCommandResult destroy = ZakoCommands.DestroyMonitor();
                    ZakoCommandResult reload = ZakoCommands.ReloadDriver();
                    Step($"Zako DESTROYMONITOR：{(destroy.Success ? "OK" : destroy.Message)}");
                    Step($"Zako RELOAD_DRIVER：{(reload.Success ? "OK" : reload.Message)}");
                    if (!destroy.Success || !reload.Success) result.Failures++;
                }
                else
                {
                    Step("Zako 虚拟屏未激活（无 ZakoActive 标志），跳过销毁（幂等）");
                }
                WbhState.Remove(WbhState.ZakoActive);
            }
        }

        // 清残留标志
        WbhState.Remove(WbhState.LaunchActive);
        WbhState.Remove(WbhState.SessionGuards);
        WbhState.Remove(WbhState.ExitGuardPid);

        // 明确区分三种结果，不再笼统说"已清理"（用户反馈：不知道到底清没清）
        bool didMtt = report.MttConfig is not null;
        bool didZako = result.Steps.Any(s => s.Contains("Zako") || s.Contains("串流"));
        result.Ok = result.Failures == 0;
        if (result.Failures > 0)
        {
            result.Message = $"清理时有 {result.Failures} 项失败，其余已完成——请展开步骤明细";
        }
        else if (result.ZakoSkipped)
        {
            result.Message = "Zako 因串流保护未动；其余虚拟屏已检查（未串流时可再清）";
        }
        else if (!didMtt && !didZako)
        {
            result.Message = "无需清理：本机未检测到已配置的虚拟屏（本来就是干净的）";
        }
        else if (mttKept)
        {
            result.Message = "物理屏不在线，MTT 保留未禁（避免桌面 0 块屏）；其余已复位";
        }
        else
        {
            result.Message = "已执行清理：虚拟屏配置已复位，桌面恢复默认";
        }
        return result;
    }

    /// <summary>
    /// 省心模式两段式的第一段：只结束退出守卫，热键守卫保留到缓冲结束。
    /// 退出守卫按 PID 文件结束，绝不误杀别的进程。
    /// </summary>
    public static CleanResult StopExitGuardOnly()
    {
        var result = new CleanResult { Ok = true };
        string raw = WbhState.Read(WbhState.ExitGuardPid);
        if (int.TryParse(raw.Trim(), out int pid) && pid > 0)
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                result.Steps.Add($"已结束退出守卫 PID={pid}");
            }
            catch (Exception ex)
            {
                result.Steps.Add($"退出守卫 PID={pid} 已不在运行或无法结束：{ex.Message}");
            }
        }
        else result.Steps.Add("没有记录到退出守卫 PID，跳过");

        WbhState.Remove(WbhState.ExitGuardPid);
        result.Message = "退出守卫已结束，热键守卫保留到缓冲结束";
        return result;
    }

    /// <summary>
    /// 一键清残留：卡住/异常退出后的兜底。清标志、结束孤儿守卫、恢复物理屏、清虚拟屏。
    /// 与紧急恢复的区别：这里不做热键消息循环，供 CLI/GUI 直接调用。
    /// </summary>
    public static CleanResult ResetStuck(bool apply)
    {
        var result = new CleanResult { Ok = true };
        void Step(string s) { result.Steps.Add(s); }

        string[] flags =
        {
            WbhState.LaunchActive, WbhState.SessionGuards, WbhState.ExitGuardPid,
            WbhState.EmergencyStop, WbhState.EmergencyGuardPid,
        };

        if (!apply)
        {
            result.Message = "[DryRun] 将清理标志：" + string.Join(", ", flags) + "，恢复物理屏，并清虚拟屏";
            return result;
        }

        foreach (string flag in flags)
        {
            if (WbhState.Exists(flag)) { WbhState.Remove(flag); Step("已清除标志 " + flag); }
        }

        try
        {
            LaunchCore.RestorePhysicalDisplay();
            Step("已执行 DisplaySwitch /extend（恢复物理屏）");
        }
        catch (Exception ex) { result.Ok = false; Step("恢复物理屏失败：" + ex.Message); }

        CleanResult virtualClean = ClearVirtual(delaySeconds: 0, apply: true);
        result.Steps.AddRange(virtualClean.Steps);
        result.ZakoSkipped = virtualClean.ZakoSkipped;
        if (!virtualClean.Ok) result.Ok = false;

        bool hadFlag = result.Steps.Any(s => s.StartsWith("已清除标志"));
        result.Message = result.Ok
            ? (hadFlag
                ? "已清理：发现并清除了残留标志，虚拟屏已复位"
                : "无需清理：未发现残留标志，虚拟屏本来就是干净的")
            : "清理部分失败，见步骤明细";
        return result;
    }

    /// <summary>启动历史：每次启动都记一条，成功/失败都记，最多 200 行。</summary>
    public static IReadOnlyList<string> History() => LaunchTiming.ReadHistory();
}
