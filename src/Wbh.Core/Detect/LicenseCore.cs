using System.Net.Sockets;
using Microsoft.Win32;

namespace Wbh.Core.Detect;

/// <summary>
/// 达芬奇 Studio 订阅激活状态：两级判据，照搬 Rust 版 license.rs（用户 2026-12-07 规范）。
/// 纯 C# 原生，不调用 PowerShell / sc.exe / tasklist。
///
/// 强判：127.0.0.1:1144 脚本 API 端口可连 = Studio 实锤
///       （仅 Studio + Preferences→General 开了 External scripting=Local 才监听；21.1+ 免费版无脚本能力）。
/// 弱判：Resolve_License.txt / 加密狗服务与驱动 / Resolve.exe ProductName 含 Studio。
/// 多显卡必须有 Studio，否则免费版只支持单 GPU、启动只会白黑屏 —— 给出门禁提示。
/// </summary>
public static class LicenseCore
{
    public const int ScriptApiPort = 1144;

    /// <summary>探测 127.0.0.1:1144 是否可连（600ms 短超时，不卡界面）。</summary>
    public static bool ScriptApiOpen()
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var task = client.ConnectAsync("127.0.0.1", ScriptApiPort);
            return task.Wait(TimeSpan.FromMilliseconds(600)) && client.Connected;
        }
        catch { return false; }
    }

    /// <summary>用户指定的规范路径：%PROGRAMDATA%\Blackmagic Design\DaVinci Resolve\Support\Resolve_License.txt</summary>
    public static string LicenseFilePath()
    {
        string pd = Environment.GetEnvironmentVariable("PROGRAMDATA") ?? @"C:\ProgramData";
        return Path.Combine(pd, "Blackmagic Design", "DaVinci Resolve", "Support", "Resolve_License.txt");
    }

    /// <summary>只读探测加密狗痕迹：驱动文件 + 服务注册表。返回(是否找到, 证据)。</summary>
    private static (bool, string) DetectDongle()
    {
        string sys32 = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        string drivers = Path.Combine(sys32, "System32", "drivers");
        string[] prefixes = { "sentinel", "wibukey", "aksusb", "cmemuwa", "hasplms" };
        try
        {
            foreach (string f in Directory.EnumerateFiles(drivers, "*.sys"))
            {
                string n = Path.GetFileName(f).ToLowerInvariant();
                if (prefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    return (true, "驱动 " + Path.GetFileName(f));
            }
        }
        catch { }
        try
        {
            using RegistryKey? svcs = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (svcs is not null)
            {
                foreach (string dog in new[] { "CodeMeter", "WibuKey", "Sentinel", "hasplms" })
                {
                    try { if (svcs.OpenSubKey(dog) is not null) return (true, dog + " 服务已注册"); }
                    catch { }
                }
            }
        }
        catch { }
        return (false, "");
    }

    /// <summary>Resolve.exe 是否在跑（进程名枚举，不靠 tasklist 文本）。</summary>
    private static bool ResolveRunning()
    {
        try { return System.Diagnostics.Process.GetProcessesByName("Resolve").Length > 0; }
        catch { return false; }
    }

    /// <summary>Resolve.exe 的 ProductName（含 Studio 即弱判证据）。</summary>
    private static string ProductName(IReadOnlyList<string> resolvePaths)
    {
        if (resolvePaths.Count == 0) return "";
        try
        {
            var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(resolvePaths[0]);
            return fvi.ProductName ?? "";
        }
        catch { return ""; }
    }

    /// <summary>两级判据主入口。</summary>
    public static LicenseInfo Detect(IReadOnlyList<string> resolvePaths, bool multiGpu)
    {
        var info = new LicenseInfo();

        // 弱判
        string lp = LicenseFilePath();
        info.LicenseFilePath = lp;
        info.LicenseFile = File.Exists(lp);
        var (dongle, dongleEvidence) = DetectDongle();
        info.UsbDongle = dongle;
        info.ProductName = ProductName(resolvePaths);
        bool productStudio = info.ProductName.Contains("Studio", StringComparison.OrdinalIgnoreCase);
        bool weakPositive = info.LicenseFile || info.UsbDongle || productStudio;

        // 强判（无论 Resolve 在不在都探一次）
        info.ResolveRunning = ResolveRunning();
        info.ScriptApiOpen = ScriptApiOpen();

        // 组合判定（逐条对齐 Rust 版）
        if (info.ScriptApiOpen)
        {
            info.Edition = "Studio";
            info.Level = "strong";
            info.StudioConfirmed = true;
            info.Detected = true;
            info.Evidence = "script_api";
            info.Note = "强判实锤：127.0.0.1:1144 可连（仅 Studio + 开了 External scripting=Local 才监听）。多显卡可用。";
        }
        else if (info.LicenseFile || info.UsbDongle)
        {
            info.Edition = "Studio";
            info.Level = "weak";
            info.StudioConfirmed = false;
            info.Detected = true;
            var ev = new List<string>();
            if (info.LicenseFile) ev.Add("license_file");
            if (info.UsbDongle) ev.Add("usb_dongle");
            info.Evidence = string.Join("+", ev);
            string running = info.ResolveRunning
                ? "Resolve 在运行但 1144 不通"
                : "Resolve 未运行（启动后再强判）";
            string dog = string.IsNullOrEmpty(dongleEvidence) ? "" : "（dongle 证据：" + dongleEvidence + "）";
            info.Note = "弱判：找到 licence/dongle" + dog + "，判为 Studio；但 " + running
                        + "。若启动后仍不通，去 Preferences→General 打开 External scripting=Local。";
        }
        else if (info.ResolveRunning && !weakPositive)
        {
            info.Edition = "Free";
            info.Level = "weak";
            info.StudioConfirmed = false;
            info.Detected = true;
            info.Evidence = "no_license_no_script";
            info.Note = "Resolve 在运行但 1144 不通、且无 licence/dongle —— 判为免费版（21.1+ 免费版无脚本能力）。多显卡不要用免费版，会白黑屏。";
        }
        else
        {
            info.Edition = "Unknown";
            info.Level = "none";
            info.StudioConfirmed = false;
            info.Detected = false;
            info.Evidence = "none";
            info.Note = "Resolve 未启动且无 licence/dongle。启动 Resolve 后再强判，或先看是否装了 Studio。";
        }

        // 多显卡门禁：多卡且 Studio 未实锤 → 明确警告
        if (multiGpu)
        {
            if (info.Edition == "Studio" && info.StudioConfirmed)
                info.MultiGpuGate = "";
            else if (info.Edition == "Free")
                info.MultiGpuGate = "多显卡达芬奇必须 Studio（免费版 Win/Linux 只支持单 GPU）。检测到免费版，直接启动只会白黑屏 —— 请先升级 Studio 再启动。";
            else
                info.MultiGpuGate = "多显卡达芬奇必须 Studio，当前未实锤（层级=" + info.Level
                                    + "，licence=" + info.LicenseFile + "，dongle=" + info.UsbDongle
                                    + "，1144=" + info.ScriptApiOpen + "）。建议先启动 Resolve 再跑一次检测确认，避免白黑屏。";
        }

        return info;
    }
}
