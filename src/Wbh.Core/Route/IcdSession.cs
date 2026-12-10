// =====================================================================================
// IcdSession.cs —— ICD 会话（P1-1：-Keep 模式）
//
// 目标：把"改 ICD → 保持 → 还原"的生命周期从外部 PowerShell 脚本的 Wait-Process，
//       搬进产品代码。LaunchCore 启动达芬奇前 Begin()，确认退出后 End()。
//
// 为什么需要 Keep：
//   2026-12-10 18:04 踩过——脚本验完 GL 就自动回滚，结论却让用户"再用达芬奇终验"，
//   用户拿到的是 AMD 的 ICD → 必然 FULL。规则：回滚时机必须晚于被测对象用完。
//
// 三条硬约束：
//   ① Begin 里门禁不过，绝不保持（立即还原）
//   ② 演练 / 未确认，绝不保持（18:04 假 FULL 的根因）
//   ③ 崩溃 / 断电后 Applied=true 残留，由 Recover() 开机自愈
//
// 说明：会话状态不另起文件，就复用 IcdBackup.Applied —— 它本身就是"改过未还原"的
//       持久化标记。少一个状态源，就少一处漂移。
// =====================================================================================

using System;
using System.Collections.Generic;
using System.Text;
using Wbh.Core.Detect;

namespace Wbh.Core.Route;

/// <summary>Begin 的结果。Kept=true 表示 ICD 正在保持，调用方可以启动达芬奇。</summary>
public sealed class SessionBeginResult
{
    public bool Ok { get; set; }
    public bool Kept { get; set; }
    public string Message { get; set; } = "";
    /// <summary>本次路线方案。End() 若要看启动后日志门禁，需要它。</summary>
    public RoutePlan? Plan { get; set; }
    /// <summary>启动达芬奇**之前**记下的日志字节偏移。End() 只读这之后的新增内容。</summary>
    public long LogOffset { get; set; }
    public string StartedAt { get; set; } = "";
    public List<string> Log { get; set; } = new();

    public string Report()
    {
        var sb = new StringBuilder();
        sb.AppendLine((Ok ? "✅ " : "❌ ") + Message);
        sb.AppendLine(Kept
            ? "   状态：ICD 保持中（达芬奇可用；退出后必须调 End()）"
            : "   状态：未保持（ICD 已还原或根本没改）");
        foreach (string l in Log) sb.AppendLine("   " + l);
        return sb.ToString().TrimEnd();
    }
}

/// <summary>End 的结果。</summary>
public sealed class SessionEndResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string GlAfter { get; set; } = "";
    public GateResult? Gate { get; set; }
    public List<string> Log { get; set; } = new();

    public string Report()
    {
        var sb = new StringBuilder();
        sb.AppendLine((Ok ? "✅ " : "❌ ") + Message);
        if (!string.IsNullOrEmpty(GlAfter)) sb.AppendLine("   还原后 GL 落点：" + GlAfter);
        foreach (string l in Log) sb.AppendLine("   " + l);
        return sb.ToString().TrimEnd();
    }
}

public static class IcdSession
{
    /// <summary>
    /// 门禁之后的纯决策。**抽成函数是为了离线正反用例验证**——
    /// 18:04 那次事故就是"验完就回滚，却让用户继续使用"，这类错误必须能被单测挡住。
    /// </summary>
    /// <param name="gatePassed">启动前门禁是否通过</param>
    /// <param name="dryRun">是否演练（只校验，不改系统）</param>
    /// <param name="go">调用方是否确认真执行</param>
    /// <returns>Keep / Revert</returns>
    public static string DecideAfterGate(bool gatePassed, bool dryRun, bool go)
    {
        if (!gatePassed) return "Revert"; // 门禁不过：绝不保持，更绝不启动达芬奇
        if (dryRun) return "Revert";      // 演练：验完就还，绝不留脏状态
        if (!go) return "Revert";         // 未确认：不保持
        return "Keep";
    }

    /// <summary>
    /// 开始会话：开机自愈 → 求解 → 改 ICD → 启动前门禁 → 决定是否保持。
    /// **本方法不启动达芬奇**，调用方拿到 Kept=true 后再启动，结束后调 End()。
    /// </summary>
    public static SessionBeginResult Begin(bool go, bool dryRun = false, string? probeExe = null)
    {
        var r = new SessionBeginResult();

        // ---- ① 开机自愈：任何"改环境"动作之前，先处理上次残留 ----
        RecoverResult rec = IcdApplier.Recover(dryRun);
        r.Log.Add(rec.Report());
        if (!rec.Ok)
        {
            r.Message = "环境自愈失败，终止（不启动达芬奇）：" + rec.Message;
            return r;
        }

        // ---- ② 求解（纯计算，不碰系统）----
        // 串流过渡态下屏归属会短暂读不到（20:08/20:09 实测），只在 Unknown 时重采重试。
        // 注意：Capture 只读系统，重试没有副作用；但一旦得到可行方案就立即停，不空等。
        RoutePlan plan = IcdRouteCore.PlanWithRetry(
            () => EnvFingerprint.Capture(),
            attempts: 3, delayMs: 800,
            log: line => r.Log.Add(line));
        r.Plan = plan;
        r.Log.Add(plan.Report());
        if (!plan.Feasible)
        {
            r.Message = "路线不可行：" + plan.Headline;
            return r;
        }

        // ---- ③ 改 ICD（备份带 Kind / 六道门 / 回读）----
        ApplyResult ap = IcdApplier.Apply(plan, dryRun);
        r.Log.Add(ap.Report());
        if (!ap.Ok)
        {
            r.Message = "改 ICD 失败：" + ap.Message;
            return r;
        }

        // ---- ④ 演练到此为止：下面这道门要读真实注册表状态，dry-run 没写，跑了必然假失败 ----
        if (dryRun)
        {
            r.Ok = true;
            r.Kept = false;
            r.Message = "演练：写前校验全部通过，未写入、未保持（启动前门禁留到真实执行时再验）。";
            return r;
        }

        // ---- ⑤ 启动前门禁：不过门就绝不启动（防黑屏/卡死的唯一手段）----
        GateResult pre = IcdGate.BeforeLaunch(plan, probeExe);
        r.Log.Add(pre.Report());
        if (!pre.Passed)
        {
            r.Message = "启动前门禁未通过：" + pre.Message;
            // Apply 内部失败会自滚；这里门禁失败需要我们自己还
            if (ap.Changed) r.Log.Add(IcdApplier.Revert().Report());
            return r;
        }

        // ---- ⑥ 决策：未确认一律还原，绝不留下"改过但没人用"的状态 ----
        string action = DecideAfterGate(pre.Passed, dryRun, go);
        r.Log.Add("· 会话决策：" + action);
        if (action != "Keep")
        {
            if (ap.Changed) r.Log.Add(IcdApplier.Revert().Report());
            r.Ok = true;
            r.Kept = false;
            r.Message = dryRun
                ? "演练：门禁全过，已还原，未保持。"
                : "未确认执行：门禁全过，已还原，未保持。";
            return r;
        }

        // ---- ⑦ 保持：记日志起点必须在启动达芬奇之前 ----
        r.LogOffset = IcdGate.MarkLogStart();
        r.StartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        r.Ok = true;
        r.Kept = true;
        r.Message = "ICD 已保持指向计算卡，可启动达芬奇；退出后必须调 End() 还原。";
        return r;
    }

    /// <summary>
    /// 结束会话（产品同进程用）：按需判启动后日志 → 还原 ICD → 新进程复验。
    /// 会话句柄只在内存里，所以"判日志"必须在同进程做；还原不依赖句柄。
    /// </summary>
    public static SessionEndResult End(SessionBeginResult? session,
                                       bool checkLog = false, int timeoutMs = 180000)
    {
        GateResult? post = null;
        if (checkLog && session is not null && session.LogOffset > 0 && session.Plan is not null)
        {
            post = IcdGate.AfterLaunch(session.Plan, session.LogOffset, timeoutMs);
        }

        SessionEndResult r = Release();
        r.Gate = post;
        if (post is not null) r.Log.Insert(0, post.Report());
        return r;
    }

    /// <summary>
    /// 独立释放（CLI / 崩溃后 / 另一个进程用）：只还原 + 新进程复验。
    /// 不需要会话句柄——状态在备份文件里，Revert 本身幂等。
    /// </summary>
    public static SessionEndResult Release()
    {
        var r = new SessionEndResult();
        ApplyResult rv = IcdApplier.Revert();
        r.Log.Add(rv.Report());

        GlProbeResult g = IcdApplier.Probe();
        r.GlAfter = g.Ok ? g.Renderer : g.Message;
        r.Log.Add("还原后 GL 落点：" + r.GlAfter);

        r.Ok = rv.Ok;
        r.Message = rv.Ok ? "ICD 已还原，会话结束。" : "还原失败：" + rv.Message;
        return r;
    }

    /// <summary>异常路径强制还原（不管日志、不管会话句柄）。</summary>
    public static ApplyResult Abort(string reason)
    {
        ApplyResult rv = IcdApplier.Revert();
        rv.Log.Insert(0, "· 中止原因：" + reason);
        return rv;
    }

    /// <summary>当前会话状态（供 CLI / GUI 显示，不做判断依据）。</summary>
    public static string Status()
    {
        IcdBackup? bk = IcdApplier.LoadBackup();
        if (bk is null) return "无备份，未改过";
        return bk.Applied
            ? $"保持中（{bk.AppliedAt}｜{bk.AdapterName}｜class {bk.ClassKeyAtApply}）"
            : $"已还原（备份时间 {bk.TakenAt}）";
    }
}
