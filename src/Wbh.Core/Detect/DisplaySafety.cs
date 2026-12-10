using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Wbh.Core.Detect;

/// <summary>Sunshine 串流安全判据结果。</summary>
public sealed record StreamSafety(
    bool Streaming,
    string Reason,
    string Client,
    string LogPath,
    bool SunshineRunning = true)
{
    /// <summary>是否允许对 Zako 执行写操作。</summary>
    public bool CanTouchZako => !Streaming;

    /// <summary>没串流且 Sunshine 根本没开 —— 打分制据此给 Zako 加权（空闲可借给达芬奇）。</summary>
    public bool ZakoIdle => !Streaming && !SunshineRunning;
}

/// <summary>
/// 串流安全门。判据只读日志尾部事件，绝不用进程名判断"正在串流"——
/// Sunshine 是常驻服务，进程一直在，用进程名会永远误判。
///
/// 保守策略：进程在但日志找不到/读不了 → 按串流保护（不碰 Zako）。
/// 代价是虚拟屏可能残留，但绝不会在串流中抢走 Zako。
/// </summary>
public static class DisplaySafety
{
    public static StreamSafety Check()
    {
        bool processRunning = Process.GetProcessesByName("sunshine").Length > 0;
        if (!processRunning)
        {
            // Sunshine 根本没开 → ZakoIdle=true，打分制可据此给 Zako 加权
            return new StreamSafety(false, "Sunshine 未运行", "", "", SunshineRunning: false);
        }

        string? logPath = FindSunshineLog();
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
        {
            return new StreamSafety(
                true,
                "⚠ 保守保护：Sunshine 进程在但找不到日志，按串流保护（不碰 Zako）",
                "", logPath ?? "");
        }

        try
        {
            // Sunshine 正在写日志时文件会被占用，File.ReadAllLines 默认 FileShare.Read 会抛
            // IOException，导致安全门永远误判成"串流中"。必须显式共享读。
            string[] lines;
            using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                var all = new List<string>();
                while (reader.ReadLine() is { } line) all.Add(line);
                lines = all.ToArray();
            }
            // 必须扫全文，不能只看尾部 200 行：长串流时"Starting streaming session"
            // 可能远在几百行之前，后面全是无关日志；只看尾部会漏判成"没串流"，
            // 从而在串流中误碰 Zako（安全问题）。日志已全读入，扫全文零额外成本。
            int start = 0;
            string lastEvent = "";
            string client = "";

            // 2026-12-08 实测：本机 Foundation 定制版 Sunshine 用的词是
            // "New streaming session started [active sessions: 1]"，不是原版的
            // "Starting streaming session"。旧判据只认原版词 → 全文找不到 → 永远判"没串流"
            // → 场景硬规则失效 → 工具箱在串流中接管 Zako、RELOAD_DRIVER 重建 720p 拓展屏。
            // 两种词都认；停止事件同理认 "Stopping streaming session" / "CLIENT DISCONNECTED"。
            // 注意顺序：先判 start 再判 stop，同一行不会两者都含。
            for (int i = start; i < lines.Length; i++)
            {
                string line = lines[i];
                bool isStart = line.Contains("Starting streaming session", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("New streaming session started", StringComparison.OrdinalIgnoreCase);
                bool isStop = line.Contains("Stopping streaming session", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("CLIENT DISCONNECTED", StringComparison.OrdinalIgnoreCase);

                if (isStart)
                {
                    lastEvent = "start";
                    client = ExtractAfter(line, "client_name=");
                }
                else if (isStop)
                {
                    // 定制版可能在"最后一条会话结束"后紧接着又 New streaming session started（断线重连）。
                    // 全文顺序扫描，最后出现的事件为准——新 start 会覆盖这里的 stop。
                    lastEvent = "stop";
                }
            }

            if (lastEvent == "start")
            {
                return new StreamSafety(true, "日志显示有活动串流会话", client, logPath);
            }
            return new StreamSafety(false, "Sunshine 运行中但无活动串流会话", "", logPath);
        }
        catch
        {
            return new StreamSafety(
                true,
                "⚠ 保守保护：日志读取失败，按串流保护（不碰 Zako）",
                "", logPath);
        }
    }

    /// <summary>
    /// UU / GameViewer 虚拟屏当前是否在出屏（=UU 正在串流的可靠信号）。
    ///
    /// 2026-12-08 通用模式等待门用：UU 的进程(healthd/server)和驱动是常驻的，
    /// 不能判"正在串流"；但 UU 串流时 GameViewer 虚拟屏会出现在 GDI 活动输出里，
    /// 停流后消失。复用 HardwareScan.EnumerateActiveOutputs()（只读），按 DeviceString
    /// 含 GameViewer 判出屏，不重扫 SetupAPI。
    /// </summary>
    public static bool UuVirtualDisplayOnScreen()
    {
        try
        {
            foreach (var o in Wbh.Core.Hardware.HardwareScan.EnumerateActiveOutputs())
            {
                if (o.DeviceString.Contains("GameViewer", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { /* 枚举失败按"没出屏"处理，避免卡住等待门 */ }
        return false;
    }

    /// <summary>
    /// Sunshine 是否已完成"停流后的显示设备恢复"。
    ///
    /// 2026-12-08 22:52 实测（归档日志 sunshine.log00003）：
    ///   03:13:17.356 Stopping streaming session（工具箱判"停流"的信号）
    ///   03:13:17.578 正在恢复显示设备设置 (原因: 串流结束)
    ///   03:13:17.768 显示设备配置已恢复  ← 显示拓扑真正稳定的时刻
    /// 原等待门只认 stop 事件 + 固定等 3 秒，起点是"停流日志"而非"恢复完成"，
    /// 属于盲等；本方法补上真信号，供通用模式等待门把盲等改成等真信号。
    ///
    /// 只读日志，不改任何判据；返回 (是否在停流后恢复完成, 详情, 恢复日志行号)。
    /// 找不到/读不了 → false（保守：不当作已恢复）。
    /// </summary>
    public static (bool Restored, string Detail, int LineNo) DisplayRestored()
    {
        string? logPath = FindSunshineLog();
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
            return (false, "找不到 Sunshine 日志", 0);

        try
        {
            string[] lines;
            using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                var all = new List<string>();
                while (reader.ReadLine() is { } line) all.Add(line);
                lines = all.ToArray();
            }

            // 扫全文，取最后一个"恢复完成"事件（最新状态为准）。
            // 改版中文词 "显示设备配置已恢复"；原版英文可能是 "Display settings restored" /
            // "Restoring display settings" —— 只认"完成"语义，不认"正在恢复"（起点不算完成）。
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                bool done = line.Contains("显示设备配置已恢复", StringComparison.Ordinal)
                         || line.Contains("Display settings restored", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("display device configuration restored", StringComparison.OrdinalIgnoreCase);
                if (!done) continue;
                string stamp = line.Length >= 22 ? line[1..Math.Min(24, line.Length)] : "";
                return (true, $"显示恢复完成[{stamp}]", i + 1);
            }
            return (false, "日志中未找到显示恢复完成事件", 0);
        }
        catch
        {
            return (false, "Sunshine 日志读取失败", 0);
        }
    }

    /// <summary>
    /// 当前是否有任何串流占用显示拓扑（Sunshine 日志会话 或 UU 虚拟屏出屏）。
    /// 通用串流模式等待门用：两个信号都可能抢 /external 独占，停任一个都不够，必须都停。
    /// </summary>
    public static bool AnyStreamActive(out string detail)
    {
        StreamSafety sun = Check();
        bool uu = UuVirtualDisplayOnScreen();
        if (sun.Streaming && uu) detail = "Sunshine 串流 + UU 虚拟屏出屏";
        else if (sun.Streaming) detail = string.IsNullOrWhiteSpace(sun.Client) ? sun.Reason : $"Sunshine 串流（{sun.Client}）";
        else if (uu) detail = "UU 虚拟屏出屏（GameViewer 正在串流）";
        else detail = "无活动串流";
        return sun.Streaming || uu;
    }

    /// <summary>
    /// stream-mode 标志是否作为"锁定 Zako"的有效依据（2026-12-08 修复卡死）。
    ///
    /// 旧逻辑只用 WbhState.Exists(flag)：一旦置位就永远 true，用户忘了点"关闭串流模式"
    /// 会让 Zako 在所有清理/守卫里被永久跳过（实测 03:56 置位，11:42 仍锁着）。
    ///
    /// 新判据（时间戳 + 实时会话双向对齐）：
    ///   1) 实时日志有活动串流 → 有效（不管 flag 多旧，确实在串流就保护）；
    ///   2) 无活动串流但 flag 新鲜（&lt;2 小时）→ 有效（尊重"先置位再开串流"的预置习惯）；
    ///   3) 无活动串流且 flag 超 2 小时 / 时间戳不可解析 → 自动复位标志并返回 false。
    /// 这样"预置位"和"会话间短暂断线"都不会误清，隔夜残留的僵尸标志也不会卡死。
    /// </summary>
    public static bool StreamModeLocked(out string reason)
    {
        const string flag = "stream-mode.flag";
        string raw = Wbh.Core.State.WbhState.Read(flag);
        if (string.IsNullOrWhiteSpace(raw))
        {
            reason = "未置位";
            return false;
        }

        // 实时会话优先：确实在串流就保护，标志多旧都算数。
        StreamSafety live = Check();
        if (live.Streaming)
        {
            reason = "标志置位 + 日志显示活动串流";
            return true;
        }

        // 解析 "on yyyy-MM-dd HH:mm:ss"；解析不出来按陈旧处理。
        int idx = raw.IndexOf(' ');
        DateTime stamp = DateTime.MinValue;
        bool parsed = idx > 0 && DateTime.TryParse(raw[(idx + 1)..], out stamp);
        TimeSpan age = parsed ? DateTime.Now - stamp : TimeSpan.MaxValue;
        if (age < TimeSpan.FromHours(2))
        {
            reason = "标志新鲜（<2h），暂按串流模式保护";
            return true;
        }

        Wbh.Core.State.WbhState.Remove(flag);
        reason = parsed
            ? "日志无活动串流且标志超 2 小时，已自动复位（防卡死）"
            : "标志无有效时间戳，已按陈旧自动复位";
        return false;
    }

    private static string? FindSunshineLog()
    {
        string? pf = Environment.GetEnvironmentVariable("ProgramFiles");
        string? pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        string? pd = Environment.GetEnvironmentVariable("ProgramData");

        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(pf))
        {
            candidates.Add(Path.Combine(pf, "Sunshine", "config", "sunshine.log"));
            candidates.Add(Path.Combine(pf, "Sunshine", "sunshine.log"));
        }
        if (!string.IsNullOrEmpty(pf86))
        {
            candidates.Add(Path.Combine(pf86, "Sunshine", "config", "sunshine.log"));
            candidates.Add(Path.Combine(pf86, "Sunshine", "sunshine.log"));
        }
        if (!string.IsNullOrEmpty(pd))
            candidates.Add(Path.Combine(pd, "Sunshine", "config", "sunshine.log"));

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string ExtractAfter(string line, string key)
    {
        int i = line.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return "";
        string rest = line[(i + key.Length)..];
        int end = rest.IndexOfAny(new[] { ',', ']', ' ' });
        return (end >= 0 ? rest[..end] : rest).Trim().Trim('"');
    }
}
