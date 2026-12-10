using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Wbh.Core.State;

namespace Wbh.Core.Detect;

/// <summary>
/// 达芬奇"当前会话"健康度的唯一实时判据（2026-12-09）。
///
/// 为什么要有这一层：旧的"没有 FULL 报错"其实有两个漏洞——
///   1. 启动循环只读本次新增字节，观测窗口结束（项目管理器就绪 + 沉降）后就不再看，
///      用户进项目点播放才弹的 FULL 完全看不到；
///   2. 静态检测读日志尾部 64KB，会把上一次会话的 cudaErrorOperatingSystem
///      算到本次头上（本机 840KB 日志里跨了十几个会话，实测会误判）。
///
/// 本判据的做法：
///   - FULL 错误字符串集合只有这一份（IsFullError），启动流程与静态检测都复用；
///   - 用达芬奇每次启动必写的 BMD_BUILD_UUID 做会话锚点，只判"最后一段会话"；
///   - 用 zako-active/mtt-active flag 的 PID 判定当前进程是否由本工具箱启动；
///     手动启动的照样读日志，但标注 observe-only，不伪称工具箱结果。
///
/// 全部只读：不碰进程、不碰屏幕、不写状态。
/// </summary>
public static class ResolveHealthCore
{
    /// <summary>
    /// FULL 错误标记 —— 唯一集合。启动循环、启动前门禁、实时快照共用。
    /// 2026-12-09 合并：启动循环原来只认前两项，门禁只认后两项，判据漂移。
    /// </summary>
    public static readonly string[] FullMarkers =
    {
        "cudaErrorOperatingSystem",   // 实测：DVIP OpenGL→CUDA interop 注册失败
        "GPU memory is full",         // 达芬奇字面显存不足弹窗
        "FULL_ERROR",                 // 工具箱/脚本自己的 verdict 文案，兼容旧日志
    };

    /// <summary>唯一 FULL 判据：命中任一标记即为真（不区分大小写）。</summary>
    public static bool IsFullError(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (string marker in FullMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 双屏未初始化警告 —— 唯一集合（2026-12-09 20:48 假死实测原文）。
    /// 达芬奇在启动后检测到新显示器，但拒绝在运行中重新初始化 dual screen mode，
    /// 此时它的 UI.MultiScreen 处于不一致状态；再禁用它正在用的虚拟屏 → 进程假死。
    /// </summary>
    public const string DualScreenMarker = "dual screen mode is not initialized";

    /// <summary>
    /// 本次达芬奇会话是否出现"双屏未初始化"警告。清屏前的安全门判据。
    ///
    /// 会话切片复用 Snapshot 的 BMD_BUILD_UUID 锚点，不跨会话（本机日志含十几个会话，
    /// 旧判据曾把上一次的错误算到本次头上）。
    ///
    /// 保守原则：日志不存在 / 读不到 / 找不到会话锚点 → 一律按"有警告"返回 true，
    /// 让调用方跳过清屏。宁可虚拟屏多留一会儿，不能误关导致达芬奇假死。
    /// </summary>
    public static bool HasDualScreenWarning(out string evidence)
    {
        evidence = "";
        string path = ResolveLogPath;
        if (!File.Exists(path))
        {
            evidence = "日志文件不存在，保守按有警告处理";
            return true;
        }

        string tail = ReadTail(path);
        if (string.IsNullOrEmpty(tail))
        {
            evidence = "日志读不到内容，保守按有警告处理";
            return true;
        }

        int anchor = tail.LastIndexOf(SessionAnchor, StringComparison.OrdinalIgnoreCase);
        if (anchor < 0)
        {
            evidence = "找不到会话锚点，保守按有警告处理";
            return true;
        }

        int lineStart = tail.LastIndexOf('\n', anchor);
        string session = lineStart >= 0 ? tail[(lineStart + 1)..] : tail[anchor..];
        foreach (string line in session.Split('\n'))
        {
            if (!line.Contains(DualScreenMarker, StringComparison.OrdinalIgnoreCase)) continue;
            evidence = $"{ExtractTimestamp(line)} | {line.Trim()}";
            return true;
        }

        evidence = "本次会话内未出现双屏警告";
        return false;
    }

    /// <summary>
    /// 2026-12-09 B 方案补丁2：轮询等双屏警告落盘。
    /// /extend 接回物理屏后，达芬奇的警告日志比工具箱动作晚约 1 秒才写出
    /// （实测 21:50:49 清屏、21:50:50 警告落盘），只读一次会判早、误放行。
    /// 这里在窗口期内每 250ms 读一次，命中即返回 true；超时则用最后一次结果。
    /// 判据本体仍是 HasDualScreenWarning（会话切片 + 保守回退），本方法只负责"多读几次"。
    /// </summary>
    public static bool WaitForDualScreenWarning(out string evidence,
        int windowMs = 3000, int intervalMs = 250)
    {
        evidence = "";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int poll = 0;
        while (true)
        {
            bool hit = HasDualScreenWarning(out evidence);
            if (hit)
            {
                evidence = $"（第 {++poll} 次轮询，{sw.ElapsedMilliseconds}ms）" + evidence;
                return true;
            }
            if (sw.ElapsedMilliseconds >= windowMs) return false;
            System.Threading.Thread.Sleep(intervalMs);
        }
    }

    /// <summary>
    /// 方法二判据②（2026-12-10 用户拍板）：达芬奇此刻是否"活跃"——排除 20:48 那种内核态假死。
    /// 硬信号 = 进程 Responding=True + 有可见主窗口。
    ///
    /// 特意【不用】日志里的 "Application state changed to Inactive" 当假死判据：
    /// 2026-12-09 23:41 实测那句只是正常窗口失焦，Active/Inactive 高频交替
    /// （23:41:33 Inactive → 23:41:43 Active → 又 Inactive）。拿它判断会误伤。
    /// 日志最后写入时间只作证据展示、不作硬门槛：达芬奇空闲会自己进 sleep mode，日志会停写。
    /// </summary>
    public sealed record AliveInfo(bool Alive, bool Responding, bool HasVisibleWindow,
        string LogLastWrite, string Evidence);

    public static AliveInfo IsAlive()
    {
        bool responding = false, hasWindow = false;
        string logLast = "";
        try
        {
            Process[] procs = Process.GetProcessesByName("Resolve");
            foreach (Process p in procs)
            {
                try
                {
                    if (p.Responding) responding = true;
                    if (p.MainWindowHandle != IntPtr.Zero) hasWindow = true;
                }
                catch { /* 进程刚退出，忽略这一个 */ }
                finally { p.Dispose(); }
            }
        }
        catch { /* 枚举失败按不活跃处理，保守不动手 */ }
        try
        {
            string path = ResolveLogPath;
            if (File.Exists(path)) logLast = File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch { /* 日志被占用不影响判据 */ }

        bool alive = responding && hasWindow;
        string ev = $"Responding={responding}；可见主窗口={hasWindow}；日志最后写入={logLast}";
        return new AliveInfo(alive, responding, hasWindow, logLast, ev);
    }

    /// <summary>日志路径唯一定义；LaunchCore 也引用这里，避免路径两处漂移。</summary>
    public static string ResolveLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Blackmagic Design", "DaVinci Resolve", "Support", "logs", "davinci_resolve.log");

    private const int TailBytes = 2 * 1024 * 1024;  // 尾部 2MB：本机 840KB 覆盖全部会话
    private const string SessionAnchor = "BMD_BUILD_UUID";  // 每次启动必写，实测锚点

    /// <summary>
    /// 当前达芬奇会话的实时快照。computeGpus 可空：只关心 FULL/就绪时不必传拓扑。
    /// </summary>
    public static ResolveHealthInfo Snapshot(List<string>? computeGpus = null)
    {
        var info = new ResolveHealthInfo
        {
            ObservedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };

        // ---- 进程 ----
        Process[] procs;
        try { procs = Process.GetProcessesByName("Resolve"); }
        catch { procs = Array.Empty<Process>(); }
        var pids = new List<int>();
        foreach (Process p in procs)
        {
            try { pids.Add(p.Id); } catch { /* 进程刚退出 */ }
            p.Dispose();
        }
        info.Pids = pids.ToArray();
        info.ProcessRunning = pids.Count > 0;
        if (!info.ProcessRunning)
        {
            info.Human = "达芬奇未运行 —— 没有可判定的会话";
            return info;
        }

        // ---- 启动归属：PID flag 匹配 ----
        string ownerFlag = "";
        foreach (int pid in pids)
        {
            if (WbhState.PidMatches(WbhState.ZakoActive, pid)) { ownerFlag = "zako-active.flag"; break; }
            if (WbhState.PidMatches(WbhState.MttActive, pid)) { ownerFlag = "mtt-active.flag"; break; }
        }
        info.StartedByToolbox = ownerFlag.Length > 0;
        info.OwnershipEvidence = ownerFlag.Length > 0
            ? $"{ownerFlag} 的 PID 与当前 Resolve 进程匹配（PID={string.Join(",", pids)}）"
            : $"zako/mtt active flag 的 PID 均不匹配当前 Resolve 进程（PID={string.Join(",", pids)}）";
        info.Reliability = info.StartedByToolbox ? "trusted-toolbox" : "observe-only";

        // ---- 日志 ----
        string path = ResolveLogPath;
        if (!File.Exists(path))
        {
            info.Human = "达芬奇在运行，但找不到日志文件，无法判定（不臆测为成功）";
            return info;
        }
        try { info.LogLastWrite = File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss"); }
        catch { /* 文件被占用，不影响读取 */ }

        string tail = ReadTail(path);
        if (string.IsNullOrEmpty(tail))
        {
            info.Human = "达芬奇在运行，但日志读不到内容，无法判定（不臆测为成功）";
            return info;
        }

        int anchor = tail.LastIndexOf(SessionAnchor, StringComparison.OrdinalIgnoreCase);
        if (anchor < 0)
        {
            // 没有会话锚点：退回整段尾部，但明确标注不可靠，绝不冒充"本次会话"
            info.SessionAnchorFound = false;
            AnalyzeSession(tail, computeGpus, info);
            info.Human = $"⚠ 日志里找不到会话锚点（{SessionAnchor}），以下取自尾部原文、无法确认属于本次会话，仅供观察；{info.Human}";
            return info;
        }

        info.SessionAnchorFound = true;
        int lineStart = tail.LastIndexOf('\n', anchor);
        string session = lineStart >= 0 ? tail[(lineStart + 1)..] : tail[anchor..];
        string firstLine = session.Split('\n').FirstOrDefault() ?? "";
        info.SessionStart = ExtractTimestamp(firstLine);
        AnalyzeSession(session, computeGpus, info);
        BuildHuman(info);
        return info;
    }

    /// <summary>在给定会话文本里解析 GL / FULL / 就绪。不跨会话，这是修掉误判的关键。</summary>
    private static void AnalyzeSession(string session, List<string>? computeGpus, ResolveHealthInfo info)
    {
        Match gl = Regex.Match(session, @"Initialized OpenGL[^\r\n]*device '([^']+)'");
        if (gl.Success)
        {
            info.HasGl = true;
            info.GlDevice = gl.Groups[1].Value;   // 会话内第一条 = 启动瞬间固化的落点
            if (computeGpus is not null && computeGpus.Count > 0)
            {
                (info.GlOnCompute, info.GlHuman) = DetectCore.JudgeGl(info.GlDevice, computeGpus);
            }
        }

        foreach (string line in session.Split('\n'))
        {
            if (!IsFullError(line)) continue;
            info.FullError = true;
            string evidence = $"{ExtractTimestamp(line)} | {line.Trim()}";
            if (!info.FullEvidence.Contains(evidence)) info.FullEvidence.Add(evidence);
        }
        if (info.FullEvidence.Count > 3)
            info.FullEvidence = info.FullEvidence.TakeLast(3).ToList();  // 保留最近的，防刷屏

        info.ProjectManagerReady =
            session.Contains("Launching project manager", StringComparison.OrdinalIgnoreCase)
            || session.Contains("OpenGL interop was initialized", StringComparison.OrdinalIgnoreCase);
    }

    private static void BuildHuman(ResolveHealthInfo info)
    {
        string trust = info.StartedByToolbox
            ? "由本工具箱启动（可信）"
            : "非本工具箱启动 —— 仅供观察，不代表本工具流程结果";

        string gl = info.HasGl
            ? (info.GlOnCompute ? $"GL 落算卡（{info.GlDevice}）" : $"GL 落错卡（{info.GlDevice}）")
            : "本次会话尚无 GL 落点记录";

        string full = info.FullError
            ? $"⚠ 本次会话发现 {info.FullEvidence.Count}+ 条 FULL 错误标记"
            : "✓ 本次会话内未发现 FULL 错误标记（不含会话结束后的播放阶段）";

        info.Human = $"{trust}；会话起点 {info.SessionStart}；{gl}；{full}；观测于 {info.ObservedAt}";
    }

    private static string ReadTail(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long skip = Math.Max(0, fs.Length - TailBytes);
            fs.Seek(skip, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return sr.ReadToEnd();
        }
        catch { return ""; }
    }

    /// <summary>从达芬奇日志行里取时间戳，例如 "2026-12-09 13:31:15,900"。</summary>
    private static string ExtractTimestamp(string line)
    {
        if (string.IsNullOrEmpty(line)) return "";
        Match m = Regex.Match(line, @"\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}(?:,\d{3})?");
        return m.Success ? m.Value : "";
    }
}
