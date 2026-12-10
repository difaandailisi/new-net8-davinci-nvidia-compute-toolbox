using System.Text;
using System.Text.Json;

namespace Wbh.Core.State;

/// <summary>
/// 跨 Core 状态文件。按锁定方案统一放 %APPDATA%\wbh\state\，
/// 与 flexi_logger 的 %APPDATA%\wbh\logs\ 物理隔离（旧脚本散落在工具箱根目录，
/// 提权后当前目录被重置到 System32 就会找不到——这里全部用绝对路径）。
///
/// 所有读写都加进程内锁；文件本身用 FileShare.Read 独占写，避免多实例并发写坏。
/// </summary>
public static class WbhState
{
    private static readonly object Gate = new();

    /// <summary>状态目录：%APPDATA%\wbh\state\</summary>
    public static string StateDir
    {
        get
        {
            string appdata = Environment.GetEnvironmentVariable("APPDATA")
                             ?? Path.Combine(Path.GetTempPath(), "wbh-appdata");
            return Path.Combine(appdata, "wbh", "state");
        }
    }

    public static string DataDir
    {
        get
        {
            string appdata = Environment.GetEnvironmentVariable("APPDATA")
                             ?? Path.Combine(Path.GetTempPath(), "wbh-appdata");
            return Path.Combine(appdata, "wbh", "data");
        }
    }

    // ---- 状态标志（对应旧脚本的 *.flag / *.pid）----

    public const string LaunchActive = "launch-active.flag";
    public const string ZakoActive = "zako-active.flag";
    public const string MttActive = "mtt-active.flag";
    public const string StreamMode = "stream-mode.flag";
    public const string SessionGuards = "session-guards.flag";
    public const string ExitGuardPid = "exit-guard.pid";
    public const string EmergencyGuardPid = "emergency-guard.pid";
    public const string EmergencyStop = "emergency-stop.flag";

    // 2026-12-11 新主页访问解锁：从系统浏览器打开过作者页 / GitHub 仓库各一次即解锁。
    // 不验星（仓库 0 星做门禁没人进得来），只看"确实打开过"。两个都在 = 新主页成为默认页。
    public const string UnlockAuthor = "unlock-author.flag";
    public const string UnlockRepo = "unlock-repo.flag";

    private static string PathOf(string name) => System.IO.Path.Combine(StateDir, name);

    private static void EnsureDir()
    {
        string dir = StateDir;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
    }

    /// <summary>写一个标志文件（文本内容，如 PID=1234 DEV=ROOT\DISPLAY\0002）。</summary>
    public static void Write(string name, string content)
    {
        lock (Gate)
        {
            EnsureDir();
            File.WriteAllText(PathOf(name), content, new UTF8Encoding(false));
        }
    }

    /// <summary>读标志内容；不存在返回空串。</summary>
    public static string Read(string name)
    {
        lock (Gate)
        {
            string p = PathOf(name);
            return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8).Trim() : "";
        }
    }

    public static bool Exists(string name)
    {
        lock (Gate) return File.Exists(PathOf(name));
    }

    public static void Remove(string name)
    {
        lock (Gate)
        {
            string p = PathOf(name);
            if (File.Exists(p)) File.Delete(p);
        }
    }

    /// <summary>给标志写 PID+可选设备号，格式与旧脚本一致，便于人工核对。</summary>
    public static void WritePidFlag(string name, int pid, string? deviceId = null)
    {
        string value = "PID=" + pid;
        if (!string.IsNullOrEmpty(deviceId)) value += " DEV=" + deviceId;
        Write(name, value);
    }

    /// <summary>
    /// 校验标志里的 PID 是否匹配。旧会话遗留的守卫醒来发现 PID 对不上会立刻退出，
    /// 绝不误清新会话——这是"守卫必须退出"的核心判据。
    /// </summary>
    public static bool PidMatches(string name, int pid)
    {
        string raw = Read(name);
        if (string.IsNullOrEmpty(raw)) return false;
        foreach (string part in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("PID=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(part[4..], out int value))
            {
                return value == pid;
            }
        }
        return false;
    }

    // ---- 持久化数据（启动时限、历史结果）----

    private static string DataPathOf(string name) => System.IO.Path.Combine(DataDir, name);

    private static void EnsureDataDir()
    {
        string dir = DataDir;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
    }

    public static T? ReadJson<T>(string name) where T : class
    {
        lock (Gate)
        {
            string p = DataPathOf(name);
            if (!File.Exists(p)) return null;
            try
            {
                string json = File.ReadAllText(p, Encoding.UTF8);
                return JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                });
            }
            catch
            {
                return null;
            }
        }
    }

    public static void WriteJson<T>(string name, T value)
    {
        lock (Gate)
        {
            EnsureDataDir();
            string json = JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(DataPathOf(name), json, new UTF8Encoding(false));
        }
    }

    /// <summary>追加一行 JSONL，并限制最多 200 行（防止无限增长）。</summary>
    public static void AppendJsonl<T>(string name, T value, int maxLines = 200)
    {
        lock (Gate)
        {
            EnsureDataDir();
            string p = DataPathOf(name);
            string line = JsonSerializer.Serialize(value);
            File.AppendAllText(p, line + Environment.NewLine, new UTF8Encoding(false));

            string[] all = File.ReadAllLines(p, Encoding.UTF8);
            if (all.Length > maxLines)
            {
                File.WriteAllLines(p, all.TakeLast(maxLines), new UTF8Encoding(false));
            }
        }
    }

    public static IReadOnlyList<string> ReadJsonl(string name, int takeLast = 200)
    {
        lock (Gate)
        {
            string p = DataPathOf(name);
            if (!File.Exists(p)) return Array.Empty<string>();
            return File.ReadAllLines(p, Encoding.UTF8).TakeLast(takeLast).ToList();
        }
    }
}
