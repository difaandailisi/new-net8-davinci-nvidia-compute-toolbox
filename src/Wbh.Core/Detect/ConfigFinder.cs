using System.Security.Principal;
using Microsoft.Win32;

namespace Wbh.Core.Detect;

/// <summary>
/// 路径与配置探测：等价 common.ps1 的 Find-ResolveExe / Find-ZakoConfig /
/// Find-MttConfig / Find-PythonExe / Get-XmlValue。全部只读。
/// </summary>
public static class ConfigFinder
{
    /// <summary>从 vdd_settings.xml 读 &lt;tag&gt; 的值，等价 Get-XmlValue 的正则。</summary>
    public static string XmlValue(string path, string tag)
    {
        try
        {
            string content = File.ReadAllText(path);
            string open = "<" + tag + ">";
            string close = "</" + tag + ">";
            int start = content.IndexOf(open, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return "";
            start += open.Length;
            int end = content.IndexOf(close, start, StringComparison.OrdinalIgnoreCase);
            if (end < 0) return "";
            return content[start..end].Trim();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Find-ResolveExe：注册表卸载项 + 所有盘符常见路径（不写死盘符 E:）。
    /// </summary>
    public static List<string> FindResolveExe()
    {
        var found = new List<string>();

        foreach (char ch in "CDEFGHIJKLMNOPQRSTUVWXYZ")
        {
            string root = ch + @":\";
            if (!Directory.Exists(root)) continue;

            foreach (string rel in new[]
            {
                @"Program Files\Blackmagic Design\DaVinci Resolve\Resolve.exe",
                @"Program Files (x86)\Blackmagic Design\DaVinci Resolve\Resolve.exe",
            })
            {
                string p = Path.Combine(root, rel);
                if (File.Exists(p)) PushUnique(found, p);
            }
        }

        foreach (string hive in new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        })
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(hive);
            if (root is null) continue;

            foreach (string keyName in root.GetSubKeyNames())
            {
                using var sub = root.OpenSubKey(keyName);
                if (sub is null) continue;

                string display = sub.GetValue("DisplayName") as string ?? "";
                if (!display.Contains("davinci resolve", StringComparison.OrdinalIgnoreCase)) continue;

                string loc = sub.GetValue("InstallLocation") as string ?? "";
                if (string.IsNullOrEmpty(loc)) continue;

                string p = Path.Combine(loc, "Resolve.exe");
                if (File.Exists(p)) PushUnique(found, p);
            }
        }

        return found;
    }

    private static void PushUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
    }

    /// <summary>
    /// 第三方远程串流栈是否安装：注册表卸载项 DisplayName + 常见安装目录。
    /// 2026-12-08 用户要求检测 UU / 荣耀是否安装。只读，不写注册表。
    /// 返回命中的证据串（如卸载项名或目录路径），没找到返回空串。
    /// displayNameAny / dirRelAny 为关键词任一命中即可。
    /// </summary>
    public static string FindInstallEvidence(string[] displayNameAny, string[] dirRelAny)
    {
        var hits = new List<string>();

        foreach (string hive in new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        })
        {
            try
            {
                using var root = Registry.LocalMachine.OpenSubKey(hive);
                if (root is null) continue;
                foreach (string keyName in root.GetSubKeyNames())
                {
                    using var sub = root.OpenSubKey(keyName);
                    if (sub is null) continue;
                    string display = sub.GetValue("DisplayName") as string ?? "";
                    if (string.IsNullOrWhiteSpace(display)) continue;
                    if (displayNameAny.Any(k => display.Contains(k, StringComparison.OrdinalIgnoreCase)))
                        PushUnique(hits, "卸载项：" + display);
                }
            }
            catch { /* 注册表读失败不阻断，按未命中处理 */ }
        }

        foreach (char ch in "CDEFGHIJKLMNOPQRSTUVWXYZ")
        {
            string drive = ch + @":\";
            if (!Directory.Exists(drive)) continue;
            foreach (string rel in dirRelAny)
            {
                string p = Path.Combine(drive, rel);
                if (Directory.Exists(p)) PushUnique(hits, "目录：" + p);
            }
        }

        return string.Join("；", hits);
    }

    /// <summary>Find-ZakoConfig：Program Files / x86 / ProgramData 下的 Sunshine\config\vdd_settings.xml</summary>
    public static VddConfig? FindZakoConfig()
    {
        string? pf = Environment.GetEnvironmentVariable("ProgramFiles");
        string? pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        string? pd = Environment.GetEnvironmentVariable("ProgramData");

        var cands = new List<string>();
        if (!string.IsNullOrEmpty(pf)) cands.Add(Path.Combine(pf, "Sunshine", "config", "vdd_settings.xml"));
        if (!string.IsNullOrEmpty(pf86)) cands.Add(Path.Combine(pf86, "Sunshine", "config", "vdd_settings.xml"));
        if (!string.IsNullOrEmpty(pd)) cands.Add(Path.Combine(pd, "Sunshine", "config", "vdd_settings.xml"));

        return LoadFirst(cands);
    }

    /// <summary>Find-MttConfig：C:\VirtualDisplayDriver + Program Files + ProgramData</summary>
    public static VddConfig? FindMttConfig()
    {
        string? pf = Environment.GetEnvironmentVariable("ProgramFiles");
        string? pd = Environment.GetEnvironmentVariable("ProgramData");

        var cands = new List<string>
        {
            @"C:\VirtualDisplayDriver\vdd_settings.xml",
        };
        if (!string.IsNullOrEmpty(pf)) cands.Add(Path.Combine(pf, "VirtualDisplayDriver", "vdd_settings.xml"));
        if (!string.IsNullOrEmpty(pd)) cands.Add(Path.Combine(pd, "VirtualDisplayDriver", "vdd_settings.xml"));

        return LoadFirst(cands);
    }

    private static VddConfig? LoadFirst(IEnumerable<string> candidates)
    {
        foreach (string p in candidates)
        {
            if (!File.Exists(p)) continue;
            return new VddConfig
            {
                Path = p,
                Count = XmlValue(p, "count"),
                FriendlyName = XmlValue(p, "friendlyname"),
            };
        }
        return null;
    }

    /// <summary>Find-PythonExe：PATH + LOCALAPPDATA 常见位置。</summary>
    public static string? FindPython()
    {
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVar))
        {
            foreach (string dir in pathVar.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                foreach (string name in new[] { "python.exe", "python3.exe" })
                {
                    string p = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(p)) return p;
                }
            }
        }

        string? local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrEmpty(local))
        {
            string baseDir = Path.Combine(local, "Programs", "Python");
            if (Directory.Exists(baseDir))
            {
                foreach (string sub in Directory.GetDirectories(baseDir))
                {
                    string p = Path.Combine(sub, "python.exe");
                    if (File.Exists(p)) return p;
                }
            }
        }
        return null;
    }

    /// <summary>管理员判定：WindowsPrincipal.IsInRole，零 raw FFI。</summary>
    public static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
