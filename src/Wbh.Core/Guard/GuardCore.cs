using System.Diagnostics;
using Wbh.Core.Detect;
using Wbh.Core.Launch;
using Wbh.Core.State;
using Wbh.Core.Vdd;

namespace Wbh.Core.Guard;

public sealed class GuardResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public List<string> Steps { get; set; } = new();
    public bool ZakoSkipped { get; set; }
}

/// <summary>
/// 紧急守卫 + 退出守卫 + 看门狗 + 串流模式。
/// 三个"必须退出"判据一个都不能丢：
///   1. 热键守卫在 finally 里 UnregisterHotKey，收到停止标志就退出
///   2. 达芬奇已退出且无启动任务持续 30 秒 -> 自动退出（非 Persist 模式）
///   3. 看门狗用内核 WaitForSingleObject 等宿主 PID，宿主一消失就收守卫，零 CPU
/// </summary>
public static class GuardCore
{
    private static readonly object HotkeyLock = new();

    /// <summary>
    /// 立即执行一次紧急恢复（无需守卫进程，CLI/GUI 都能直接调）。
    /// 顺序：杀 Resolve -> 恢复物理屏 -> 按串流保护决定是否拆 Zako -> 禁用本次 MTT -> 清标志。
    /// 绝不禁用 VDD 驱动本身（本机曾因禁用虚拟显示驱动导致系统卡死）。
    /// </summary>
    public static GuardResult RecoverNow()
    {
        var result = new GuardResult { Ok = true };
        void Step(string s) { result.Steps.Add(s); }

        // 1) 只杀 Resolve / DaVinciResolve 进程，不碰系统其它进程
        Process[] targets = Process.GetProcesses()
            .Where(p => p.ProcessName.Equals("Resolve", StringComparison.OrdinalIgnoreCase)
                        || p.ProcessName.Equals("DaVinciResolve", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (targets.Length == 0) Step("Resolve 进程不存在（可能已经退出）");
        foreach (Process p in targets)
        {
            try { p.Kill(entireProcessTree: true); Step($"已强制结束 Resolve PID={p.Id}"); }
            catch (Exception ex) { Step($"结束 Resolve 失败 PID={p.Id}：{ex.Message}"); }
            finally { p.Dispose(); }
        }

        // 2) 恢复物理屏
        try
        {
            LaunchCore.RestorePhysicalDisplay();
            Step("已执行 DisplaySwitch /extend（恢复物理屏）");
        }
        catch (Exception ex)
        {
            result.Ok = false;
            Step("DisplaySwitch /extend 失败：" + ex.Message);
        }

        // 3) Zako：只有真在串流或 stream-mode 置位时才不拆
        StreamSafety safety = DisplaySafety.Check();
        // 2026-12-08 修：统一判据，超时僵尸标志自动复位，防 Zako 被永久跳过。
        bool streamLocked = DisplaySafety.StreamModeLocked(out string streamLockReason);
        Step("串流标志判据：" + streamLockReason);
        if (WbhState.Exists(WbhState.ZakoActive))
        {
            if (streamLocked || safety.Streaming)
            {
                result.ZakoSkipped = true;
                Step($"串流保护锁定（stream-mode={streamLocked}, 活动串流={safety.Streaming}）：跳过 Zako DESTROYMONITOR，标志保留");
            }
            else
            {
                try
                {
                    ZakoCommandResult r = ZakoCommands.DestroyMonitor();
                    Step($"Zako DESTROYMONITOR：{(r.Success ? "OK" : r.Message)}");
                    if (!r.Success) result.Ok = false;
                }
                catch (Exception ex) { Step("Zako DESTROYMONITOR 失败：" + ex.Message); }

                // 2026-12-08 补：紧急恢复之前只销毁虚拟屏，不复位绑卡。
                // 结果是 Zako 仍绑在算卡上（friendlyname=V100），交还 Sunshine 后会用
                // 无 NVENC 的 V100 编码 —— 与正常清理/手动解绑的行为不一致。
                // 这里补齐"配置复位 + RELOAD_DRIVER"，与 DisplayCore.Unbind / CleanCore 对齐。
                // 注意：串流中或 stream-mode 置位时上面已整个跳过，不会碰 Sunshine 的 Zako。
                DetectReport report = DetectCore.Status();
                if (report.ZakoConfig is { } zakoCfg)
                {
                    foreach (XmlConfig.WriteResult w in XmlConfig.ResetNoMonitor(zakoCfg.Path, dryRun: false))
                    {
                        Step("Zako " + w.Message);
                        if (!w.Success) result.Ok = false;
                    }
                }
                else Step("找不到 Zako 配置文件，跳过配置复位");

                try
                {
                    ZakoCommandResult reload = ZakoCommands.ReloadDriver();
                    Step($"Zako RELOAD_DRIVER：{(reload.Success ? "OK" : reload.Message)}");
                    if (!reload.Success) result.Ok = false;
                }
                catch (Exception ex) { Step("Zako RELOAD_DRIVER 失败：" + ex.Message); }

                WbhState.Remove(WbhState.ZakoActive);
            }
        }

        // 3b) MTT：禁用本次接管的虚拟屏（幂等），绝不动驱动本身
        if (WbhState.Exists(WbhState.MttActive))
        {
            string raw = WbhState.Read(WbhState.MttActive);
            string dev = "";
            foreach (string part in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("DEV=", StringComparison.OrdinalIgnoreCase)) dev = part[4..];
            }
            if (!string.IsNullOrEmpty(dev))
            {
                string msg = DisplayCore.RestartDisableOnly(dev);
                Step($"MTT 禁用：{msg}");
            }
            else Step("MTT 标志存在但无设备实例，跳过禁用");
            WbhState.Remove(WbhState.MttActive);
        }

        // 4) 清标志，让守卫/下次启动回到干净状态
        foreach (string flag in new[]
        {
            WbhState.LaunchActive, WbhState.EmergencyStop, WbhState.EmergencyGuardPid,
        })
        {
            WbhState.Remove(flag);
        }
        Step("已清理启动/守卫标志");

        result.Message = result.Ok
            ? "紧急恢复完成：达芬奇已关闭，物理屏已恢复。未保存的工程修改可能丢失。"
            : "紧急恢复部分失败，请检查上面的步骤";
        if (result.ZakoSkipped) result.Message += "；Sunshine 正在串流，Zako 虚拟屏未动。";
        return result;
    }

    /// <summary>
    /// 热键守卫主循环。阻塞直到：热键触发 / 停止标志 / 达芬奇退出且无任务持续 30 秒。
    /// persist=true 时不因空闲自动退出（菜单手动启动的常驻守卫）。
    /// </summary>
    /// <summary>
    /// 热键守卫。hostPid > 0 时每轮盯宿主进程：主 GUI 无论正常关闭还是被强杀，
    /// 一旦消失守卫 250ms 内自退——不依赖 EmergencyStop 标志（强关时那标志根本来不及写）。
    /// hostPid = 0 表示手动 guard.on 的常驻守卫，不盯宿主，只能靠热键/guard.off 退出。
    /// </summary>
    public static GuardResult RunHotkeyGuard(bool persist, int idleExitSeconds = 30, int hostPid = 0)
    {
        var result = new GuardResult { Ok = true };
        bool registered = false;
        DateTime? idleSince = null;
        Process? host = null;
        if (hostPid > 0)
        {
            try { host = Process.GetProcessById(hostPid); }
            catch { /* 宿主已不在：下面的循环首轮就会退出 */ }
        }

        lock (HotkeyLock)
        {
            try
            {
                uint mods = GuardNative.ModControl | GuardNative.ModShift | GuardNative.ModAlt;
                registered = GuardNative.RegisterHotKey(
                    IntPtr.Zero, GuardNative.HotkeyId, mods, GuardNative.VkQ);

                if (!registered)
                    result.Steps.Add("注册全局热键失败（可能被其它软件占用）。可用 CLI recover-now 代替。");
                else
                    result.Steps.Add("紧急守卫已就绪：Ctrl+Shift+Alt+Q = 杀达芬奇 + 恢复物理屏");

                while (true)
                {
                    if (GuardNative.PeekMessage(out GuardNative.MSG msg, IntPtr.Zero, 0, 0, GuardNative.PmRemove)
                        && msg.message == GuardNative.WmHotkey
                        && msg.wParam.ToInt32() == GuardNative.HotkeyId)
                    {
                        result.Steps.Add("收到 Ctrl+Shift+Alt+Q");
                        GuardResult recover = RecoverNow();
                        result.Steps.AddRange(recover.Steps);
                        result.Ok = recover.Ok;
                        break;
                    }

                    if (WbhState.Exists(WbhState.EmergencyStop))
                    {
                        WbhState.Remove(WbhState.EmergencyStop);
                        result.Steps.Add("收到停止指令，守卫退出");
                        break;
                    }

                    // 宿主消失兜底：强关窗口/崩溃时 Closing 事件不触发、EmergencyStop 没写，
                    // 光靠标志守卫会成孤儿。这里直接看宿主进程在不在（客观事实，不依赖标志）。
                    if (host is not null)
                    {
                        try
                        {
                            host.Refresh();
                            if (host.HasExited)
                            {
                                result.Steps.Add($"宿主进程 {hostPid} 已退出，守卫自动退出（孤儿兜底）");
                                break;
                            }
                        }
                        catch
                        {
                            result.Steps.Add($"宿主进程 {hostPid} 已消失，守卫自动退出（孤儿兜底）");
                            break;
                        }
                    }

                    if (!persist)
                    {
                        bool active = WbhState.Exists(WbhState.LaunchActive);
                        bool resolveRunning = Process.GetProcessesByName("Resolve").Length > 0;
                        if (!active && !resolveRunning)
                        {
                            idleSince ??= DateTime.Now;
                            if ((DateTime.Now - idleSince.Value).TotalSeconds > idleExitSeconds)
                            {
                                result.Steps.Add("达芬奇已退出且无启动任务，守卫自动退出");
                                break;
                            }
                        }
                        else idleSince = null;
                    }

                    Thread.Sleep(250);
                }
            }
            finally
            {
                // 必须退出：无论何种路径都注销热键，不留孤儿
                if (registered) GuardNative.UnregisterHotKey(IntPtr.Zero, GuardNative.HotkeyId);
                WbhState.Remove(WbhState.EmergencyGuardPid);
                host?.Dispose();
            }
        }

        result.Message = "守卫已退出";
        return result;
    }

    /// <summary>
    /// 看门狗：内核等待宿主 PID，宿主一消失就立刻清掉本次守卫标志后退出。
    /// 零 CPU，杜绝"点 X 强关窗口后守卫成孤儿"。
    /// </summary>
    public static GuardResult RunWatchdog(int hostPid, int pollMs = 1000)
    {
        var result = new GuardResult { Ok = true };
        Process? host = null;
        try { host = Process.GetProcessById(hostPid); }
        catch { result.Message = "宿主进程已不存在，看门狗无需启动"; return result; }

        using (host)
        {
            while (true)
            {
                host.Refresh();
                if (host.HasExited) break;

                // 会话守卫标志被主动清除也表示正常收尾
                if (!WbhState.Exists(WbhState.SessionGuards)) break;
                Thread.Sleep(pollMs);
            }
        }

        // 宿主消失：清掉本次会话拉起的守卫标志
        foreach (string flag in new[]
        {
            WbhState.SessionGuards, WbhState.EmergencyStop, WbhState.EmergencyGuardPid,
        })
        {
            WbhState.Remove(flag);
        }
        result.Message = "宿主已退出，看门狗已收掉守卫并退出";
        result.Steps.Add(result.Message);
        return result;
    }

    /// <summary>串流模式开关：置位后任何清理/守卫都不碰 Zako。</summary>
    public static GuardResult SetStreamMode(bool on)
    {
        if (on) WbhState.Write(WbhState.StreamMode, "on " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        else WbhState.Remove(WbhState.StreamMode);

        return new GuardResult
        {
            Ok = true,
            Message = on ? "已开启串流模式：所有清理/守卫都不碰 Zako" : "已关闭串流模式",
        };
    }
}
