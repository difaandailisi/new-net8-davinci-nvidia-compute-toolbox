using Microsoft.Win32;

namespace Wbh.Core.Detect;

/// <summary>
/// NVIDIA 卡驱动模式探测（WDDM / TCC），照搬 Rust 版 drivermode.rs（用户规范）。
///
/// 关键纠正（用户实测）：V100 SXM2 是 WDDM 版 —— SXM2 只是封装/无物理输出口，
/// 不等于 TCC。GDI 里读不到它 ≠ TCC，绝不能用 GDI 可见性反推驱动模式。
/// 正确判据：nvidia-smi -q 的 "Driver Model → Current : WDDM/TCC"。
/// 辅助：注册表 TCCSupported（是否支持 TCC）/ VgaCompatible（有无 VGA 输出口）。
/// </summary>
public static class DriverModeCore
{
    private const string DisplayClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>定位 nvidia-smi.exe：System32 → Program Files → 注册表 InstallPath → PATH。</summary>
    private static string FindSmi()
    {
        string root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var cands = new List<string>
        {
            Path.Combine(root, "System32", "nvidia-smi.exe"),
        };
        string? pf = Environment.GetEnvironmentVariable("ProgramFiles");
        if (pf is not null)
            cands.Add(Path.Combine(pf, "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe"));
        try
        {
            foreach (string key in new[]
            {
                @"SOFTWARE\NVIDIA Corporation\Global",
                @"SOFTWARE\WOW6432Node\NVIDIA Corporation\Global",
            })
            {
                using RegistryKey? sub = Registry.LocalMachine.OpenSubKey(key);
                string? ip = sub?.GetValue("InstallPath") as string;
                if (!string.IsNullOrEmpty(ip)) cands.Add(Path.Combine(ip, "nvidia-smi.exe"));
            }
        }
        catch { }
        foreach (string c in cands) if (File.Exists(c)) return c;
        return "nvidia-smi.exe";
    }

    /// <summary>带超时执行子进程，返回 stdout；超时返回空串并终止（不卡界面）。</summary>
    private static string Run(string path, string args, int seconds)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(path, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            var started = System.Diagnostics.Process.Start(psi);
            if (started is null) return "";
            using var p = started;
            string outText = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(seconds * 1000)) { try { p.Kill(); } catch { } return ""; }
            return outText;
        }
        catch { return ""; }
    }

    /// <summary>解析 nvidia-smi -q 输出，按型号名顺序返回 WDDM/TCC。</summary>
    private static List<string> ParseModes(string text)
    {
        var modes = new List<string>();
        bool inDriverModel = false;
        foreach (string raw in text.Split('\n'))
        {
            string t = raw.Trim();
            if (t.StartsWith("Driver Model", StringComparison.OrdinalIgnoreCase))
            { inDriverModel = true; continue; }
            if (inDriverModel && t.StartsWith("Current", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = t.Split(':');
                if (parts.Length > 1)
                {
                    string v = parts[1].Trim();
                    if (v.Equals("WDDM", StringComparison.OrdinalIgnoreCase)
                        || v.Equals("TCC", StringComparison.OrdinalIgnoreCase))
                        modes.Add(v.ToUpperInvariant());
                }
                inDriverModel = false;
            }
        }
        return modes;
    }

    private static List<string> QueryGpuNames(string smi)
    {
        string outText = Run(smi, "--query-gpu=name --format=csv,noheader", 6);
        return outText.Split('\n').Select(s => s.Trim())
            .Where(s => s.Length > 0).ToList();
    }

    /// <summary>读某显示类实例的注册表标志：返回 (TCCSupported, VgaCompatible, DriverVersion)。</summary>
    private static (bool, bool, string) RegFlags(string instanceIndex)
    {
        try
        {
            using RegistryKey? sub = Registry.LocalMachine.OpenSubKey(
                DisplayClassPath + "\\" + instanceIndex);
            if (sub is null) return (false, false, "");
            uint tcc = (uint)(sub.GetValue("TCCSupported") ?? 0u);
            uint vga = (uint)(sub.GetValue("VgaCompatible") ?? 0u);
            string ver = (sub.GetValue("DriverVersion") as string) ?? "";
            return (tcc != 0, vga != 0, ver);
        }
        catch { return (false, false, ""); }
    }

    /// <summary>按 DriverDesc 找注册表实例号（如 0003）。</summary>
    private static string FindKeyByDesc(string driverDesc)
    {
        try
        {
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(DisplayClassPath);
            if (root is null) return "";
            foreach (string key in root.GetSubKeyNames())
            {
                if (!key.All(char.IsDigit)) continue;
                using RegistryKey? sub = root.OpenSubKey(key);
                string? desc = sub?.GetValue("DriverDesc") as string;
                if (!string.IsNullOrEmpty(desc)
                    && desc.Equals(driverDesc, StringComparison.OrdinalIgnoreCase))
                    return key;
            }
        }
        catch { }
        return "";
    }

    /// <summary>
    /// 给 GpuInfo 列表里的 NVIDIA 卡填驱动模式 + 注册表辅助证据。
    /// 只改 IsCompute 的卡；其它卡不动。
    /// </summary>
    public static void Fill(List<GpuInfo> gpus)
    {
        var nvidia = gpus.Where(g => g.IsCompute
            && g.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)).ToList();
        if (nvidia.Count == 0) return;

        string smi = FindSmi();
        List<string> names = QueryGpuNames(smi);
        List<string> modes = ParseModes(Run(smi, "-q", 8));

        foreach (GpuInfo g in nvidia)
        {
            // nvidia-smi 的 --query-gpu=name 与 -q 的 Current 顺序一致；
            // 按型号名匹配下标，匹配不到就按顺序兜底。
            int idx = names.FindIndex(n => n.Equals(g.Name, StringComparison.OrdinalIgnoreCase)
                                           || g.Name.Contains(n, StringComparison.OrdinalIgnoreCase)
                                           || n.Contains(g.Name, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = modes.Count > 0 ? 0 : -1;

            string mode = idx >= 0 && idx < modes.Count ? modes[idx] : "";
            g.DriverMode = string.IsNullOrEmpty(mode) ? "未知" : mode;
            g.DriverModeSource = string.IsNullOrEmpty(mode) ? "nvidia-smi 不可用" : "nvidia_smi";

            string key = FindKeyByDesc(g.Name);
            if (!string.IsNullOrEmpty(key))
            {
                var (tcc, vga, ver) = RegFlags(key);
                g.TccSupported = tcc;
                g.VgaCompatible = vga;
                if (string.IsNullOrEmpty(g.DriverVersion) && !string.IsNullOrEmpty(ver))
                    g.DriverVersion = ver;
            }
        }
    }
}
