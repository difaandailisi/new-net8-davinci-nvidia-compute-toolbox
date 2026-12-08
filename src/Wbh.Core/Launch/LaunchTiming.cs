using System.Text.Json.Serialization;
using Wbh.Core.State;

namespace Wbh.Core.Launch;

/// <summary>本机固化耗时（等价 timing.ps1 的 launch-timing.json）。</summary>
public sealed class LaunchTimingRecord
{
    [JsonPropertyName("measuredSeconds")] public double MeasuredSeconds { get; set; }
    [JsonPropertyName("waitSeconds")] public int WaitSeconds { get; set; }
    [JsonPropertyName("verified")] public bool Verified { get; set; }
    [JsonPropertyName("verdict")] public string Verdict { get; set; } = "";
    [JsonPropertyName("glDevice")] public string GlDevice { get; set; } = "";
    [JsonPropertyName("measuredAt")] public string MeasuredAt { get; set; } = "";
    [JsonPropertyName("lastRunSeconds")] public double LastRunSeconds { get; set; }
}

public sealed class LaunchHistoryRow
{
    [JsonPropertyName("at")] public string At { get; set; } = "";
    [JsonPropertyName("verdict")] public string Verdict { get; set; } = "";
    [JsonPropertyName("seconds")] public double Seconds { get; set; }
    [JsonPropertyName("gl")] public string Gl { get; set; } = "";
    [JsonPropertyName("mode")] public string Mode { get; set; } = "";
}

/// <summary>启动时限解析：显式 &gt; 本机固化 &gt; 默认保守 150 秒。</summary>
public sealed record WaitLimit(int Seconds, string Source);

public static class LaunchTiming
{
    private const string TimingFile = "launch-timing.json";
    private const string HistoryFile = "launch-history.jsonl";

    public static LaunchTimingRecord? Get()
    {
        LaunchTimingRecord? t = WbhState.ReadJson<LaunchTimingRecord>(TimingFile);
        if (t is null || t.MeasuredSeconds <= 0 || !t.Verified) return null;
        return t;
    }

    public static int RecommendedWait(double measured)
    {
        double v = Math.Ceiling(measured * 1.6 + 20);
        return (int)Math.Clamp(v, 60, 240);
    }

    public static WaitLimit Resolve(int explicitSeconds)
    {
        if (explicitSeconds > 0) return new WaitLimit(explicitSeconds, "显式 --wait");
        LaunchTimingRecord? t = Get();
        if (t is not null)
        {
            int w = t.WaitSeconds;
            if (w < 60 || w > 240) w = RecommendedWait(t.MeasuredSeconds);
            return new WaitLimit(w, $"本机实测固化（{t.MeasuredAt}，实测 {t.MeasuredSeconds} 秒）");
        }
        return new WaitLimit(150, "默认保守上限（首次运行，将实测并固化）");
    }

    /// <summary>
    /// 只有 verdict=SUCCESS 才固化。基线取历次成功的最小值，防止"越固化越长"：
    /// 本次更慢保留旧值；明显更快（&gt;10%）才下调；略快不动。
    /// </summary>
    public static void SaveSuccess(double measuredSeconds, string verdict, string glDevice, out int waitSeconds)
    {
        LaunchTimingRecord? old = Get();
        double baseline = measuredSeconds;

        if (old is not null && old.MeasuredSeconds > 0)
        {
            double prev = old.MeasuredSeconds;
            if (measuredSeconds < prev * 0.9) baseline = measuredSeconds;
            else baseline = prev;
        }

        waitSeconds = RecommendedWait(baseline);
        var record = new LaunchTimingRecord
        {
            MeasuredSeconds = Math.Round(baseline, 1),
            WaitSeconds = waitSeconds,
            Verified = true,
            Verdict = verdict,
            GlDevice = glDevice,
            MeasuredAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            LastRunSeconds = Math.Round(measuredSeconds, 1),
        };
        WbhState.WriteJson(TimingFile, record);
    }

    /// <summary>每次启动都记一条（成功/失败都记），供“启动历史”对比黑屏耗时。</summary>
    public static void AppendHistory(string verdict, double seconds, string gl, string mode)
    {
        WbhState.AppendJsonl(HistoryFile, new LaunchHistoryRow
        {
            At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Verdict = verdict,
            Seconds = Math.Round(seconds, 1),
            Gl = gl,
            Mode = mode,
        });
    }

    public static IReadOnlyList<string> ReadHistory() => WbhState.ReadJsonl(HistoryFile);
}
