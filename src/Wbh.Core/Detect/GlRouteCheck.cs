using Microsoft.Win32;
using Wbh.Core.Hardware;

namespace Wbh.Core.Detect;

/// <summary>一块显示适配器的 OpenGL ICD 路由（只读快照）。</summary>
/// <param name="ClassIndex">注册表 {4d36e968}\000N 的 N。**仅作展示与排序，绝不当身份用**：
/// 它是驱动安装顺序，重装驱动 / 重启 / 换机器都会变。</param>
/// <param name="Desc">DriverDesc，用于人眼识别是哪张卡。</param>
/// <param name="InstanceId">由 Enum\...\Driver 反查到的设备实例；读不到则为空。</param>
public sealed record GlAdapterRoute(
    string ClassIndex,
    string Desc,
    string InstanceId,
    string Icd64,
    string Icd32,
    bool Icd64Exists,
    bool Icd32Exists);

/// <summary>
/// 一条全局 OpenGLDrivers 强制项（MSOGL 之类）。
/// 2026-12-10 实测踩到：只打印路径不查文件，会出现"路径已失效却当成有效"或
/// "明明有强制项，结论却说全机无 ICD"两种误判，所以必须带上 Exists 与厂商。
/// </summary>
/// <param name="Tag">x64 / x86：64 位进程（达芬奇）只看 x64。</param>
/// <param name="Key">子键名，正常为 MSOGL。</param>
/// <param name="Dll">DLL 的完整路径。</param>
/// <param name="Exists">该 DLL 此刻是否真的在磁盘上。</param>
/// <param name="Vendor">由 DLL 名推断的厂商：NVIDIA / AMD / Intel / 软件实现 / 未知。</param>
public sealed record GlobalIcdEntry(string Tag, string Key, string Dll, bool Exists, string Vendor);

/// <summary>一次路由检测的结果。Ok=true 表示"GL 最终能建在有硬件 ICD 的适配器上"（含全局强制）。</summary>
public sealed record GlRouteResult(
    bool Ok,
    string Verdict,
    List<GlAdapterRoute> Adapters,
    string GlobalIcd,
    List<string> Lines,
    GlobalIcdEntry? EffectiveGlobal);

/// <summary>
/// GL 路由检测（只读，不改任何系统状态）。
///
/// 存在意义（2026-12-10）：一次"达芬奇 FULL"排了两天，事后才发现真因是
/// **Resolve 的 UI GL 建在 AMD 上、而 CUDA 在 V100 上**，导致
/// `Failed to register OpenGL object for CUDA interop: cudaErrorOperatingSystem`
/// 反复刷屏，最终弹成"显存不足"。这类问题本该在启动前 3 秒内报出来，而不是启完读日志才猜。
///
/// 检测的是 WGL 选 ICD 的机制，不是猜：
///   ① 每块适配器的 OpenGLDriverName 指向哪个 DLL、文件是否还在（驱动升级后 DriverStore
///      的 hash 段会变，存下来的旧路径当场失效 —— 这就是"变序列号就出错"的另一半）；
///   ② 当前在线屏挂在哪个适配器上、那个适配器有没有 ICD；
///   ③ 没有 ICD 时 WGL 会回落到"第一个能提供 ICD 的适配器"，谁排前面就落到谁身上。
///
/// 全部按"设备实例 / 硬件 ID / 当前注册表实况"解析，不存任何编号与路径，换机器可用。
/// </summary>
public static class GlRouteCheck
{
    private const string DisplayClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private static readonly string[] GlobalIcdPaths =
    {
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\OpenGLDrivers",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\OpenGLDrivers",
    };

    /// <summary>跑一次完整检测。只读：读完即返回，不写注册表、不碰设备、不启停任何东西。</summary>
    public static GlRouteResult Inspect()
    {
        var lines = new List<string>();
        var adapterRoutes = new List<GlAdapterRoute>();

        List<GlobalIcdEntry> globals = ReadGlobalIcd(out List<string> globalLines);
        string globalIcd = globals.Count > 0
            ? string.Join("；", globals.Select(g => g.Dll).Distinct())
            : "";

        // 64 位进程（达芬奇）只吃 x64 那条；x86 只影响 32 位程序，不能混为一谈。
        GlobalIcdEntry? effective = globals.FirstOrDefault(g => g.Tag == "x64" && g.Exists)
                                   ?? globals.FirstOrDefault(g => g.Tag == "x64");
        bool anyGlobalFileMissing = globals.Any(g => !g.Exists);

        lines.Add("① 全局 OpenGLDrivers（有内容 = 强制指定，优先级最高，直接压过适配器自带 ICD）");
        foreach (string s in globalLines) lines.Add("   " + s);
        lines.Add("");

        lines.Add("② 适配器 ICD 清单（按注册表顺序展示；编号不作身份）");
        List<SetupAdapter> setup = HardwareScan.EnumerateDisplayAdapters();
        var classToInstance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (SetupAdapter sa in setup)
        {
            string ci = ClassIndexForInstance(sa.InstanceId);
            if (ci.Length > 0 && !classToInstance.ContainsKey(ci)) classToInstance[ci] = sa.InstanceId;
        }

        foreach (GlAdapterRoute a in ReadClassAdapters(classToInstance))
        {
            adapterRoutes.Add(a);
            lines.Add($"   [{a.ClassIndex}] {a.Desc}");
            lines.Add($"        实例   = {(string.IsNullOrEmpty(a.InstanceId) ? "（未反查到）" : a.InstanceId)}");
            lines.Add($"        ICDx64 = {(string.IsNullOrEmpty(a.Icd64) ? "（无）" : a.Icd64)}" +
                      (string.IsNullOrEmpty(a.Icd64) ? "" : a.Icd64Exists ? "  [OK 文件存在]" : "  [失效 文件不在]"));
            if (!string.IsNullOrEmpty(a.Icd32))
                lines.Add($"        ICDx86 = {a.Icd32}" + (a.Icd32Exists ? "  [OK 文件存在]" : "  [失效 文件不在]"));
        }
        lines.Add("");

        // 在线屏 → 它挂在哪个适配器上 → 那块适配器有没有 ICD
        List<ActiveOutput> outputs = HardwareScan.EnumerateActiveOutputs();
        lines.Add("③ 在线屏与其 ICD 归属（决定 GL 能不能建在这块屏上）");

        bool anyAttachedHasIcd = false;
        var attachedDescs = new List<string>();

        if (outputs.Count == 0)
        {
            lines.Add("   在线屏 0 块（无头模式）：GL 无窗口可挂，此项不适用");
        }
        else
        {
            foreach (ActiveOutput o in outputs)
            {
                // GDI 的 DeviceID 只是前缀（PCI\VEN_x&DEV_y&SUBSYS_z&REV)，
                // 不能直接当 Enum 路径用；必须先与 SetupAPI 的完整实例 ID 对上。
                SetupAdapter? match = setup.FirstOrDefault(s => HardwareScan.DeviceIdsMatch(s.InstanceId, o.DeviceId));
                string classIdx = match is null ? ClassIndexForInstance(o.DeviceId) : ClassIndexForInstance(match.InstanceId);
                GlAdapterRoute? a = adapterRoutes.FirstOrDefault(r => r.ClassIndex == classIdx);
                bool hasIcd = a is not null && a.Icd64Exists;
                if (hasIcd) anyAttachedHasIcd = true;

                lines.Add($"   {o.DeviceName} | {o.Width}x{o.Height}@{o.Refresh} | 适配器实例 {(match?.InstanceId ?? o.DeviceId)}");
                lines.Add($"      → class {classIdx} {(a is null ? "（清单里没找到）" : a.Desc)}");
                lines.Add(hasIcd
                    ? $"      → 该适配器自带 ICD：{a!.Icd64}"
                    : "      → [缺失] 该适配器没有可用 ICD：WGL 只能回落到别的适配器");
                attachedDescs.Add(a?.Desc ?? o.DeviceString);
            }
        }
        lines.Add("");

        // 回落候选：注册表顺序里第一个"ICD 文件确实存在"的适配器
        GlAdapterRoute? fallback = adapterRoutes
            .Where(r => r.Icd64Exists)
            .OrderBy(r => r.ClassIndex, StringComparer.Ordinal)
            .FirstOrDefault();

        string verdict;
        bool ok;

        // 判定顺序：全局强制 > 在线屏自带 ICD > 回落候选。
        // 2026-12-10 修：原来先判适配器，导致"全局已强制 NVIDIA"时仍报 OK=False，
        // 结论还会写成"会退到软件实现，必然异常" —— 与实况完全相反，属于误诊。
        if (effective is not null && effective.Exists)
        {
            ok = true;
            verdict = $"全局强制生效：GL 会被强制走 {effective.Vendor}（{Path.GetFileName(effective.Dll)}，x64），"
                      + "不受在线屏所属适配器有没有 ICD 影响";
        }
        else if (effective is not null && !effective.Exists)
        {
            // 这一档比"没有强制项"更糟：opengl32 读到 MSOGL 会先去加载它，
            // 加载失败后不会老老实实回落到适配器 ICD，常见结果是软件实现或直接建上下文失败。
            ok = false;
            verdict = $"全局强制项存在但文件不在（{effective.Dll}）：opengl32 加载失败，不会回落到适配器 ICD，"
                      + "GL 大概率退成软件实现（GDI Generic）或直接建不出上下文";
        }
        else if (outputs.Count == 0)
        {
            ok = fallback is not null;
            verdict = ok
                ? "无头模式：无在线屏，GL 会落到首个有 ICD 的适配器 —— " + fallback!.Desc
                : "无头模式且没有任何可用 ICD：OpenGL 应用只能拿到系统软件实现";
        }
        else if (anyAttachedHasIcd)
        {
            ok = true;
            verdict = "在线屏所属适配器自带可用 ICD，GL 会建在该适配器上 —— " + string.Join("、", attachedDescs.Distinct());
        }
        else
        {
            ok = false;
            verdict = fallback is null
                ? "在线屏所属适配器没有 ICD，且全机找不到可用 ICD：OpenGL 会退到软件实现，必然异常"
                : "在线屏所属适配器没有 ICD → WGL 会回落到首个可用 ICD 的适配器 —— " + fallback.Desc
                  + "（若它不是算力卡，就会出现 GL 建于 A 卡、CUDA 建于算力卡的 interop 失败）";
        }

        lines.Add("④ 结论");
        lines.Add("   " + verdict);

        if (effective is not null && effective.Exists)
        {
            lines.Add($"   即：②③ 里适配器的 ICD 空不空都无所谓了 —— 全局项（{effective.Key}）已经在最前面把 GL 抢走。");
            if (anyGlobalFileMissing)
                lines.Add("   注意：另有一条全局项的文件不存在（见 ① 的 [失效] 标记），它可能正是你上次出问题的原因。");
        }
        else if (!string.IsNullOrEmpty(globalIcd))
        {
            lines.Add($"   注意：全局 OpenGLDrivers 有值（{globalIcd}），但 64 位那一条不可用，上面对适配器 ICD 的推断仍然成立。");
        }

        return new GlRouteResult(ok, verdict, adapterRoutes, globalIcd, lines, effective);
    }

    /// <summary>纯文本报告，供 CLI / 工具直接打印。</summary>
    public static string Report()
    {
        GlRouteResult r = Inspect();
        return "=== GL 路由检测（只读，不改任何东西） ===\n" + string.Join("\n", r.Lines);
    }

    /// <summary>当前在线屏所属适配器是否自带可用 ICD。给启动前预判用，只读。</summary>
    public static bool AttachedOutputsHaveIcd() => Inspect().Ok;

    // ------------------------------------------------------------------

    private static List<GlAdapterRoute> ReadClassAdapters(Dictionary<string, string> classToInstance)
    {
        var list = new List<GlAdapterRoute>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(DisplayClassPath);
            if (root is null) return list;

            foreach (string sub in root.GetSubKeyNames())
            {
                if (!sub.All(char.IsAsciiDigit)) continue;   // 排除 Properties/Configuration 之类
                using var k = root.OpenSubKey(sub);
                if (k is null) continue;

                string desc = k.GetValue("DriverDesc") as string ?? "(无描述)";
                // 2026-12-10 修（本检测曾长期误报"适配器无 ICD"）：
                //   Vista+ 真正被 opengl32 采用的是 OpenGLVendorName；OpenGLDriverName 是 XP 时代老写法。
                //   icd-ab.ps1 把 OpenGLDriverName 删掉（挪到 _OpenGLDriverName），导致本检测恒读空，
                //   把"已经设好 ICD"误报成"没有 ICD"，进而得出错误结论。
                //   另：AMD 的原值是 REG_MULTI_SZ，`as string` 对数组返回 null —— 必须兼容多字符串。
                string icd64 = FirstIcd(k, "OpenGLVendorName", "OpenGLDriverName");
                string icd32 = FirstIcd(k, "OpenGLVendorNameWoW", "OpenGLDriverNameWoW");
                classToInstance.TryGetValue(sub, out string? inst);

                list.Add(new GlAdapterRoute(sub, desc, inst ?? "", icd64, icd32, IcdExists(icd64), IcdExists(icd32)));
            }
        }
        catch { /* 读不到就返回已读到的部分，不编造 */ }
        return list;
    }

    /// <summary>
    /// 按优先级取第一个非空的 ICD 路径。兼容 REG_SZ 与 REG_MULTI_SZ
    /// （AMD 的原值就是多字符串，直接 `as string` 会静默返回 null）。
    /// </summary>
    private static string FirstIcd(RegistryKey k, string primary, string fallback)
    {
        foreach (string name in new[] { primary, fallback })
        {
            object? v = k.GetValue(name);
            switch (v)
            {
                case string s when s.Trim().Length > 0:
                    return s;
                case string[] arr:
                    string? hit = arr.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
                    if (hit is not null) return hit;
                    break;
            }
        }
        return "";
    }

    /// <summary>由设备实例反查它落在哪个 class 索引上（Enum\&lt;实例&gt;\Driver = {guid}\000N）。</summary>
    public static string ClassIndexForInstance(string instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return "";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instanceId);
            string driver = k?.GetValue("Driver") as string ?? "";
            if (driver.Length == 0) return "";
            int slash = driver.LastIndexOf('\\');
            return slash >= 0 ? driver[(slash + 1)..] : driver;
        }
        catch { return ""; }
    }

    /// <summary>ICD 文件是否真的在磁盘上。裸 DLL 名按 System32 查，全路径直接查。</summary>
    private static bool IcdExists(string icd)
    {
        if (string.IsNullOrWhiteSpace(icd)) return false;
        if (icd.Contains('\\'))
        {
            try { return File.Exists(icd); } catch { return false; }
        }
        try { return File.Exists(Path.Combine(Environment.SystemDirectory, icd)); } catch { return false; }
    }

    /// <summary>
    /// 全局强制项：正常情况下应为空；有 MSOGL 等子键时，GL 会被强制走它。
    /// 每条都带"文件是否还在"与厂商，避免拿一条已失效的路径当成有效强制。
    /// </summary>
    private static List<GlobalIcdEntry> ReadGlobalIcd(out List<string> detail)
    {
        detail = new List<string>();
        var entries = new List<GlobalIcdEntry>();

        foreach (string path in GlobalIcdPaths)
        {
            bool wow = path.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase);
            string tag = wow ? "x86" : "x64";
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(path);
                if (k is null) { detail.Add($"{tag}：键不存在（无强制，WGL 按适配器 ICD 走）"); continue; }

                string[] subs = k.GetSubKeyNames();
                if (subs.Length == 0) { detail.Add($"{tag}：空（无强制，WGL 按适配器 ICD 走）"); continue; }

                foreach (string s in subs)
                {
                    using var sk = k.OpenSubKey(s);
                    string dll = sk?.GetValue("DLL") as string ?? "";
                    bool exists = IcdExists(dll);
                    string vendor = VendorOf(dll);
                    entries.Add(new GlobalIcdEntry(tag, s, dll, exists, vendor));

                    detail.Add(string.IsNullOrEmpty(dll)
                        ? $"{tag}：{s} →（DLL 值为空）"
                        : $"{tag}：{s} → {dll}");
                    if (!string.IsNullOrEmpty(dll))
                        detail.Add($"      {vendor}｜" + (exists ? "[OK 文件存在]" : "[失效 文件不在]"));
                }
            }
            catch (Exception ex) { detail.Add($"{tag}：读取失败（{ex.Message}）"); }
        }

        return entries;
    }

    /// <summary>由 ICD 的 DLL 名推断厂商。只认名字特征，认不出就明说未知，不猜。</summary>
    private static string VendorOf(string dll)
    {
        string f = Path.GetFileName(dll ?? "").ToLowerInvariant();
        if (f.Length == 0) return "未知";
        if (f.Contains("nvoglv")) return "NVIDIA";
        if (f.Contains("atig6") || f.Contains("atio6") || f.Contains("amdvlk") || f.Contains("amdxc")) return "AMD";
        if (f.Contains("ig") && (f.Contains("icd") || f.Contains("dim"))) return "Intel";
        if (f.Contains("opengl32")) return "软件实现";
        return "未知";
    }
}
