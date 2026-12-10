using System.Diagnostics;
using System.Text;
using Wbh.Core.Detect;

namespace Wbh.Core.Route;

// =====================================================================================
// IcdGate —— 启动达芬奇之前/之后的**放行门**。
//
// 为什么必须有这道门（2026-12-10 三次 FULL 的共同教训）：
//   改完 ICD 不等于达芬奇就能跑。ICD 可能被别的程序改回、被驱动重装覆盖、
//   目标 dll 可能已被删除、GL 可能因为别的原因仍落在亮机卡上。
//   如果这些情况下照样启动达芬奇，用户看到的就是红框 FULL 或黑屏——
//   而黑屏时用户点不了也看不见，**唯一恢复手段是重启电脑**。
//   所以：**门不过，绝不启动。** 这是防黑屏/卡死唯一有效的手段。
//
// 两层门：
//   BeforeLaunch() —— 启动前：独立进程探测 GL 落点 + 确认 ICD 仍是我们要的值 + 达芬奇没在跑
//   AfterLaunch()  —— 启动后：只读**本次启动之后新增**的日志行，判四条
//
// -----------------------------------------------------------------------------------
// 判据全部来自 2026-12-10 的真实日志（不是推测）：
//
// 失败那一次（18:04，FULL）：
//   18:04:54  Initialized OpenGL 4.5 (requested 4.5) on device 'ATI Technologies Inc. AMD Radeon RX 580 2048SP'
//   18:04:55  WARN | GPU.MultiBoardMgr | OpenGL context is not running on the GPU marked as Main Display GPU.
//   18:05:21  Launching main window          ← ★ 失败时也打印，绝不能当判据
//   另有 5 条 Failed to register OpenGL object for CUDA interop: cudaErrorOperatingSystem
//
// 成功那一次（18:20）：
//   18:20:03  Initialized OpenGL 4.5 (requested 4.5) on device 'NVIDIA Corporation Tesla V100-SXM2-16GB/PCIe/SSE2'
//   18:20:40  Launching main window
//   无 not running on the GPU / 无 cudaErrorOperatingSystem
//
// → 唯一可靠的判别是「GL device 字符串是不是目标卡」+「有没有那两条失败标志」。
// =====================================================================================

/// <summary>一次门禁判定的结果。</summary>
/// <summary>
/// 探针失败是否属于"建不了 GL 上下文"（显示栈被串流独占），而非"GL 落错卡"等真故障。
/// 抽成纯函数供离线正反用例验证——这类判据一旦写错，会把 FULL 误放行。
/// </summary>
public static class ProbeFailureKind
{
    public static bool IsContextCreationFailure(GlProbeResult probe)
    {
        if (probe.Ok) return false;
        string m = (probe.Message ?? "");
        // wglCreateContext 失败，Win32=127（ERROR_PROC_NOT_FOUND，串流独占时实测）
        return m.Contains("wglCreateContext 失败", StringComparison.Ordinal)
            && (m.Contains("127", StringComparison.Ordinal) || probe.ExitCode == 4);
    }
}

public sealed class GateResult
{
    /// <summary>是否放行。</summary>
    public bool Passed { get; set; }

    /// <summary>
    /// 是否已经得出结论。false = 超时/日志还没出现关键行，此时 Passed 不可信，
    /// 调用方**不能**把它当成"通过"。
    /// </summary>
    public bool Conclusive { get; set; }

    public string Message { get; set; } = "";

    /// <summary>逐条校验记录（通过项也记，出问题时要能复盘）。</summary>
    public List<string> Checks { get; set; } = new();

    /// <summary>失败原因。非空即不放行。</summary>
    public List<string> Fails { get; set; } = new();

    /// <summary>日志里实际看到的关键行（原文，便于对账）。</summary>
    public List<string> Observed { get; set; } = new();

    /// <summary>启动前那次独立进程探测的结果。</summary>
    public GlProbeResult? Probe { get; set; }

    /// <summary>
    /// 降级放行 = GL 探针没测成（串流独占显示栈），但 ICD 注册表已确认指向目标，
    /// 依据"注册表证据 + 启动后日志门兜底"放行。**必须显式显示，不能伪装成全过。**
    /// </summary>
    public bool Degraded { get; set; }

    public string Report()
    {
        var sb = new StringBuilder();
        string head = Passed
            ? (Degraded ? "⚠️ 门禁降级放行" : "✅ 门禁通过")
            : (Conclusive ? "⛔ 门禁未通过" : "⚠️ 门禁未得出确定结论");
        sb.AppendLine(head + (string.IsNullOrEmpty(Message) ? "" : "：" + Message));
        foreach (string c in Checks) sb.AppendLine("   · " + c);
        foreach (string f in Fails) sb.AppendLine("   ⛔ " + f);
        foreach (string o in Observed) sb.AppendLine("   日志：" + o);
        return sb.ToString().TrimEnd();
    }
}

public static class IcdGate
{
    // ------------------------------------------------------------------ 判据常量
    // 这些字符串是达芬奇日志里的**原文**，改一个字就判不出来。
    // 之所以硬编码它们（而不是"模糊匹配"）：它们是外部程序的输出契约，
    // 模糊匹配会把"别的 WARN"误当失败，或把真失败漏掉。

    /// <summary>★ 失败标志（18:04 FULL 那次出现）。出现即判死。</summary>
    private const string FailMarker_NotOnMainGpu =
        "OpenGL context is not running on the GPU marked as Main Display GPU";

    /// <summary>★ 失败标志：CUDA interop 注册失败（18:04 那次 5 条）。</summary>
    private const string FailMarker_CudaInterop =
        "Failed to register OpenGL object for CUDA interop";

    /// <summary>GL 上下文建好的行，device 名在同一行里。</summary>
    private const string Marker_GlInitialized = "Initialized OpenGL";

    /// <summary>主窗口起来了。**失败时也打印，不可单独作判据**，只用来确认"已经跑到终点"。</summary>
    private const string Marker_MainWindow = "Launching main window";

    /// <summary>显示器数量。0 块屏必然黑屏。</summary>
    private const string Marker_Monitors = "Detected ";

    /// <summary>
    /// 判据纯函数（2026-12-10 21:20 事故后加，总纲附录 I.9）：
    /// 达芬奇日志里**最后一次** `Detected N monitors` 是不是 0。
    /// 0 屏 → 达芬奇建不出有效几何 → GL 回落软件/映射层 → 真 FULL。
    /// 抽成纯函数供启动循环与离线正反用例共用，避免线上/测试两份判据漂移（CODEBUDDY.md 铁律）。
    /// 找不到该行 → 返回 false（不下结论，交给别的判据），不能默认判死。
    /// </summary>
    public static bool HasZeroMonitors(string logText)
    {
        if (string.IsNullOrEmpty(logText)) return false;
        int last = logText.LastIndexOf(Marker_Monitors, StringComparison.Ordinal);
        if (last < 0) return false;
        // 取 "Detected " 之后的数字，形如 "Detected 0 monitors:" / "Detected 1 monitors:"
        int p = last + Marker_Monitors.Length;
        int start = p;
        while (p < logText.Length && char.IsDigit(logText[p])) p++;
        if (p == start) return false; // 没读到数字，不下结论
        return string.Compare(logText, start, "0", 0, 1, StringComparison.Ordinal) == 0;
    }

    // ------------------------------------------------------------------ 日志位置

    /// <summary>达芬奇主日志。**累积追加**（16:42 / 18:05 / 18:09 / 18:20 的会话都在同一个文件里）。</summary>
    public static string DefaultLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Blackmagic Design", "DaVinci Resolve", "Support", "logs", "davinci_resolve.log");

    /// <summary>
    /// 记下日志当前的字节长度。**必须在启动达芬奇之前调用**，
    /// 之后只分析这个位置之后新增的内容——否则会把上一次会话的失败标志算到这一次头上。
    /// </summary>
    public static long MarkLogStart(string? logPath = null)
    {
        string p = logPath ?? DefaultLogPath;
        try
        {
            var fi = new FileInfo(p);
            return fi.Exists ? fi.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    // ------------------------------------------------------------------ 门 1：启动前

    /// <summary>
    /// 启动达芬奇**之前**的门。全部通过才允许启动。
    /// 顺序刻意如此：先查"能不能测"（达芬奇没在跑、方案可行），再花 20 秒做真实探测。
    /// </summary>
    public static GateResult BeforeLaunch(RoutePlan plan, string? probeExe = null)
    {
        var r = new GateResult();

        if (plan is null || !plan.Feasible)
        {
            r.Conclusive = true;
            r.Fails.Add($"方案不可行（{RoutePlan.KindName(plan?.Kind ?? RouteKind.Unknown)}），不能启动达芬奇。");
            r.Message = "方案未通过";
            return r;
        }

        // 1. 达芬奇不能在跑：GL 上下文一旦建好就定了，此时探测测的是旧状态
        if (Process.GetProcessesByName("Resolve").Length > 0)
        {
            r.Conclusive = true;
            r.Fails.Add("达芬奇正在运行：GL 上下文已建立，此时探测无意义，请先完全退出。");
            r.Message = "达芬奇在运行";
            return r;
        }
        r.Checks.Add("达芬奇未运行");

        // 2. IcdSwap 方案必须"确实已经改好"，不能靠"打算改"
        bool icdValueConfirmed = plan.Kind != RouteKind.IcdSwap; // NoChange 无需改，视为已确认
        if (plan.Kind == RouteKind.IcdSwap && plan.DisplayOwner is not null)
        {
            string cur = IcdApplier.ReadCurrentValue(plan.DisplayOwner, plan.TargetClassKey);
            if (!string.Equals(cur, plan.IcdPath, StringComparison.OrdinalIgnoreCase))
            {
                r.Conclusive = true;
                r.Fails.Add($"ICD 当前并未指向目标卡（现在是 {Short(cur)}，应为 {Short(plan.IcdPath)}）：先 Apply 再启动。");
                r.Message = "ICD 未生效";
                return r;
            }
            icdValueConfirmed = true;
            r.Checks.Add($"ICD 已指向目标：{Short(cur)}");
        }

        // 3. 真实探测：独立进程建 GL 上下文，看它落在哪块卡
        GlProbeResult probe = IcdApplier.Probe(probeExe);
        r.Probe = probe;
        if (!probe.Ok)
        {
            // 2026-12-10 20:52 实测：Zako 串流中 Sunshine 独占显示栈，探针建不了 GL（Win32=127），
            // 但达芬奇自己的进程能建，且 GL 落真 V100（20:09 同名场景已证）。
            // 这时探针失败是"测不了"，不是"测出来落错卡"——不能误杀。
            // 只有【错误确属 wglCreateContext + 正在串流 + ICD 注册表已确认指向目标】三者齐备才降级放行，
            // 且必须靠启动后日志门兜底；降级状态显式标记，绝不伪装成"全过"。
            if (icdValueConfirmed && ProbeFailureKind.IsContextCreationFailure(probe) && DisplaySafety.Check().Streaming)
            {
                r.Passed = true;
                r.Conclusive = true;
                r.Degraded = true;
                r.Message = "GL 探针被串流独占阻断，依据 ICD 注册表证据降级放行（启动后日志门兜底）";
                r.Checks.Add("探针失败：" + probe.Message + "（串流独占显示栈，非 ICD 问题）");
                r.Checks.Add("ICD 注册表已确认指向目标：" + Short(plan.IcdPath));
                r.Checks.Add("串流中：达芬奇自有进程可建 GL 上下文（20:09 实测），启动后必须查日志确认落点");
                return r;
            }
            r.Conclusive = true;
            r.Fails.Add("GL 探测失败：" + (string.IsNullOrEmpty(probe.Message) ? $"exit={probe.ExitCode}" : probe.Message));
            r.Message = "探测失败";
            return r;
        }
        r.Checks.Add($"GL_RENDERER={probe.Renderer}");

        if (plan.GlHost is not null && !IcdApplier.TextLooksLikeCard(probe.Renderer + " " + probe.Vendor, plan.GlHost))
        {
            r.Conclusive = true;
            r.Fails.Add($"GL 落在「{probe.Renderer}」，不是目标卡「{plan.GlHost.Name}」——启动必 FULL。");
            r.Message = "GL 落错卡";
            return r;
        }
        r.Checks.Add($"GL 落在目标卡：{plan.GlHost?.Name}");

        r.Passed = true;
        r.Conclusive = true;
        r.Message = "启动前门禁全部通过";
        return r;
    }

    // ------------------------------------------------------------------ 门 2：启动后

    /// <summary>
    /// **唯一的日志判据实现**。在线（AfterLaunch 轮询）和离线（日志回放 / 自测）都走这里，
    /// 避免"线上判据"和"测试判据"两份代码不一致——那种 bug 最难查。
    ///
    /// 优先级刻意是"失败标志先判"：FULL 那一次日志里同时有
    /// `Initialized OpenGL ... on device 'ATI ...'` 和失败标志，谁先判谁赢，所以必须先判失败。
    /// </summary>
    public static GateResult Analyze(string logText, RoutePlan plan)
    {
        var r = new GateResult();
        if (string.IsNullOrEmpty(logText))
        {
            r.Message = "日志为空";
            return r;
        }

        // ① 失败标志（出现即判死）
        if (logText.Contains(FailMarker_NotOnMainGpu, StringComparison.Ordinal))
        {
            r.Conclusive = true;
            r.Passed = false;
            r.Fails.Add("日志出现「OpenGL context is not running on the GPU marked as Main Display GPU」——这就是 FULL 的根因行。");
            r.Observed.Add(Line(logText, FailMarker_NotOnMainGpu));
            r.Message = "GL 不在主显示 GPU 上";
            return r;
        }
        if (logText.Contains(FailMarker_CudaInterop, StringComparison.Ordinal))
        {
            r.Conclusive = true;
            r.Passed = false;
            r.Fails.Add("日志出现「Failed to register OpenGL object for CUDA interop」——GL 与 CUDA 不在同一块卡。");
            r.Observed.Add(Line(logText, FailMarker_CudaInterop));
            r.Message = "CUDA interop 失败";
            return r;
        }
        if (HasZeroMonitors(logText))
        {
            r.Conclusive = true;
            r.Passed = false;
            r.Fails.Add("日志显示「Detected 0 monitors」——达芬奇看不到任何屏，会黑屏。");
            r.Observed.Add(Line(logText, "Detected 0 monitors"));
            r.Message = "无显示器";
            return r;
        }

        // ② GL 上下文落在哪块卡（取最后一次，多会话时以最新为准）
        int gi = logText.LastIndexOf(Marker_GlInitialized, StringComparison.Ordinal);
        bool glOk = false;
        if (gi >= 0)
        {
            string line = LineAt(logText, gi);
            string device = DeviceOf(line);
            r.Observed.Add(line);
            if (plan.GlHost is not null && !IcdApplier.TextLooksLikeCard(device, plan.GlHost))
            {
                r.Conclusive = true;
                r.Passed = false;
                r.Fails.Add($"达芬奇的 GL 上下文落在「{device}」，不是目标卡「{plan.GlHost.Name}」。");
                r.Message = "GL 落错卡";
                return r;
            }
            glOk = true;
            r.Checks.Add($"达芬奇 GL 落在目标卡：{device}");
        }

        // ③ 主窗口（只表示"跑到终点"，失败时也打印，不可单独作判据）
        bool mainWindow = logText.Contains(Marker_MainWindow, StringComparison.Ordinal);
        if (mainWindow) r.Observed.Add(Line(logText, Marker_MainWindow));

        if (glOk && mainWindow)
        {
            r.Conclusive = true;
            r.Passed = true;
            r.Message = "GL 在目标卡上，主窗口已起来，无 FULL 标志";
            return r;
        }

        // 未到终点：不下结论（Passed=false 是保守值，调用方必须看 Conclusive）
        r.Passed = false;
        r.Message = glOk
            ? "GL 已落在目标卡，但还没等到「Launching main window」"
            : "日志里还没出现 GL 上下文行";
        return r;
    }

    /// <summary>
    /// 启动达芬奇**之后**的门：只读 <paramref name="logOffset"/> 之后新增的日志。
    /// 一出现失败标志立刻返回（不等超时）；成功判据见 <see cref="Analyze"/>。
    /// </summary>
    public static GateResult AfterLaunch(RoutePlan plan, long logOffset,
                                         int timeoutMs = 120000, int pollMs = 800, string? logPath = null)
    {
        string path = logPath ?? DefaultLogPath;

        var sw = Stopwatch.StartNew();
        var buffer = new StringBuilder();
        long readPos = logOffset;
        GateResult? last = null;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            string chunk = ReadFrom(path, ref readPos);
            if (chunk.Length > 0) buffer.Append(chunk);

            if (buffer.Length > 0)
            {
                GateResult a = Analyze(buffer.ToString(), plan);
                if (a.Conclusive) return a;
                last = a;
            }

            Thread.Sleep(pollMs);
        }

        // 超时：不宣称成功，也不宣称失败——把"看到了什么"如实交回去
        GateResult r = last ?? new GateResult();
        r.Conclusive = false;
        r.Passed = false;
        r.Message = $"等了 {timeoutMs / 1000} 秒仍未到终点：" + (r.Message == "" ? "日志没有新增内容" : r.Message);
        return r;
    }

    // ------------------------------------------------------------------ 内部

    /// <summary>从 readPos 读到文件末尾。文件被截断/轮转（长度变小）时从头读。</summary>
    private static string ReadFrom(string path, ref long readPos)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return "";
            if (fi.Length < readPos) readPos = 0;          // 轮转过
            if (fi.Length == readPos) return "";

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(readPos, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string s = sr.ReadToEnd();
            readPos = fs.Position;
            return s;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>取出包含关键词的那一整行（日志按行比对，不能只截片段）。</summary>
    private static string Line(string text, string keyword)
    {
        int i = text.IndexOf(keyword, StringComparison.Ordinal);
        return i < 0 ? "" : LineAt(text, i);
    }

    /// <summary>取出 index 所在的那一整行。</summary>
    private static string LineAt(string text, int index)
    {
        if (index < 0 || index >= text.Length) return "";
        int start = text.LastIndexOf('\n', index) + 1;
        int end = text.IndexOf('\n', index);
        if (end < 0) end = text.Length;
        return text[start..end].Trim();
    }

    /// <summary>
    /// 从 `Initialized OpenGL 4.5 (requested 4.5) on device 'XXX'` 里取出 XXX。
    /// 取不到就返回整行——宁可让判词看到多余信息，也不要在解析失败时误判成"通过"。
    /// </summary>
    private static string DeviceOf(string line)
    {
        const string key = "on device '";
        int i = line.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return line;
        int s = i + key.Length;
        int e = line.IndexOf('\'', s);
        return e > s ? line[s..e] : line[s..];
    }

    private static string Short(string? p)
    {
        if (string.IsNullOrEmpty(p)) return "（空）";
        string[] parts = p.Split('\\');
        return parts.Length <= 2 ? p : "...\\" + string.Join("\\", parts[^2..]);
    }
}
