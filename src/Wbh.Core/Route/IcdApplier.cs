using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Wbh.Core.Detect;
using Wbh.Core.State;

namespace Wbh.Core.Route;

// =====================================================================================
// IcdApplier —— 真正动手改 OpenGL ICD 的那一层。**本文件是唯一允许写注册表的地方。**
//
// 铁律（全部是踩过的坑，不是理论）：
//
//   ① 备份必须记 ValueKind。
//      原厂 OpenGLVendorName 是 REG_MULTI_SZ（两条重复路径）。若还原时按 String 写，
//      PowerShell / 注册表 API 会用**空格**把数组拼成一个字符串 →
//      opengl32 拿去 LoadLibrary 得到 error 126（找不到模块）→ **整机 OpenGL 报废**。
//      所以备份存 {Name, Kind, Data}，还原严格按 Kind 写。
//
//   ② 原始备份只能写一次。
//      如果备份已存在且 Applied=true，说明当前值是我们改过的，**绝不能覆盖备份**，
//      否则第二次运行时会把"改后的值"当成"原厂值"存进去，原厂值就永久丢了。
//
//   ③ 写完必须回读校验，且必须用**独立进程**验 GL 落点。
//      opengl32 每个进程只读一次注册表，同进程再测读到的全是缓存，等于没测。
//
//   ④ 任何时候都要能还原。
//      RestoreIfDirty() 供启动时调用：只要备份里 Applied=true，就说明上次没善后
//      （崩溃 / 断电 / 强杀），开机第一件事是还原，不能让机器长期停在改过的状态。
// =====================================================================================

/// <summary>一个注册表值的完整快照（含类型）。还原时按 Kind 原样写回。</summary>
public sealed class RegValueSnapshot
{
    public string Name { get; set; } = "";
    /// <summary>MultiString / String / ExpandString / DWord / None（None=原本不存在，还原时删除）。</summary>
    public string Kind { get; set; } = "None";
    /// <summary>字符串类值的内容。MultiString 是多条，其余一条。</summary>
    public List<string> Strings { get; set; } = new();
    /// <summary>DWord 值。</summary>
    public int Dword { get; set; }
}

/// <summary>
/// ICD 备份。**身份用于判断"还是不是同一块卡"，编号（ClassKey）只用于本次定位。**
/// </summary>
public sealed class IcdBackup
{
    public string TakenAt { get; set; } = "";
    public string MachineName { get; set; } = "";

    /// <summary>适配器身份：实例 ID。还原时优先用它重新解析 class 键。</summary>
    public string AdapterInstanceId { get; set; } = "";
    public string AdapterName { get; set; } = "";

    /// <summary>改的时候用的 class 键（编号，可能已漂移）。</summary>
    public string ClassKeyAtApply { get; set; } = "";

    /// <summary>原厂值快照。</summary>
    public List<RegValueSnapshot> Values { get; set; } = new();

    /// <summary>是否处于"已改、未还原"状态。true 时启动必须先还原。</summary>
    public bool Applied { get; set; }
    public string AppliedAt { get; set; } = "";
    public string AppliedValue { get; set; } = "";
}

/// <summary>写前校验的结论。</summary>
public sealed class PrecheckResult
{
    public bool Passed { get; set; }
    public List<string> Passed_ { get; set; } = new();
    public List<string> Failed { get; set; } = new();
    public string TargetClassKey { get; set; } = "";
    public string CurrentValue { get; set; } = "";
    public string CurrentValueKind { get; set; } = "";
}

/// <summary>一次 Apply / Revert 的结果。</summary>
public sealed class ApplyResult
{
    public bool Ok { get; set; }
    public bool Changed { get; set; }
    public string Message { get; set; } = "";
    public List<string> Log { get; set; } = new();

    public string Report()
    {
        var sb = new StringBuilder();
        sb.AppendLine((Ok ? "✅ " : "❌ ") + Message);
        foreach (string l in Log) sb.AppendLine("   " + l);
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// 一次开机自救（Recover）的结果。
/// <see cref="State"/> 是给上层做分支用的稳定标识，不要用 Message 去判断。
/// </summary>
public sealed class RecoverResult
{
    /// <summary>Clean / Restored / Adopted / Repaired / Orphaned / BrokenIcd / Manual</summary>
    public string State { get; set; } = "Clean";

    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public List<string> Log { get; set; } = new();

    public string Report()
    {
        var sb = new StringBuilder();
        sb.AppendLine((Ok ? "✅ " : "❌ ") + Message);
        foreach (string l in Log) sb.AppendLine("   " + l);
        return sb.ToString().TrimEnd();
    }
}

public static class IcdApplier
{
    private const string ClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private const string BackupFile = "opengl-icd-backup.json";

    /// <summary>要备份 / 还原的值。Flags 与 Version 一并处理，避免只改一半。</summary>
    private static readonly string[] ManagedValues =
    {
        "OpenGLVendorName", "OpenGLVendorNameWoW", "OpenGLFlags", "OpenGLVersion",
    };

    // ------------------------------------------------------------------ 备份

    public static IcdBackup? LoadBackup() => WbhState.ReadJson<IcdBackup>(BackupFile);

    public static void ForgetBackup() => WbhState.Remove(BackupFile);

    // ------------------------------------------------------------------ 写前校验

    /// <summary>
    /// 写前校验。**全部通过才允许写。**
    /// 任何一项失败都返回 Passed=false，调用方必须放弃修改而不是"先改了再说"。
    /// </summary>
    public static PrecheckResult Precheck(RoutePlan plan)
    {
        var r = new PrecheckResult();

        if (plan.GlHost is null || plan.DisplayOwner is null)
        {
            r.Failed.Add("方案缺卡信息（GlHost / DisplayOwner 为空）");
            return r;
        }

        // 1. 目标 dll 存在
        if (string.IsNullOrEmpty(plan.IcdPath))
        {
            r.Failed.Add("目标 ICD 路径为空");
        }
        else if (!File.Exists(plan.IcdPath))
        {
            r.Failed.Add($"目标 ICD 文件不存在：{plan.IcdPath}");
        }
        else
        {
            r.Passed_.Add($"目标 dll 存在：{plan.IcdPath}");

            // 2. 架构必须与进程一致（32 位 dll 写进 64 位槽位 = 必然失败）
            string? arch = PeMachine(plan.IcdPath);
            bool is64 = Environment.Is64BitProcess;
            if (arch == "x64" && !is64) r.Failed.Add("目标 dll 是 64 位，但当前进程是 32 位");
            else if (arch == "x86" && is64) r.Failed.Add("目标 dll 是 32 位，但当前进程是 64 位");
            else if (arch is null) r.Failed.Add("目标 dll 不是有效的 PE 文件（无法判断架构）");
            else r.Passed_.Add($"架构匹配：{arch}");

            // 3. 能被映射（LOAD_LIBRARY_AS_DATAFILE 不执行 DllMain，安全）
            IntPtr h = LoadLibraryEx(plan.IcdPath, IntPtr.Zero, 0x00000002);
            if (h == IntPtr.Zero)
                r.Failed.Add($"LoadLibrary 失败（Win32 错误 {Marshal.GetLastWin32Error()}）");
            else
            {
                r.Passed_.Add("LoadLibrary 通过");
                FreeLibrary(h);
            }
        }

        // 4. 目标槽位存在，并读出当前值（备份要用）
        string? classKey = ResolveClassKey(plan.DisplayOwner.InstanceId, plan.TargetClassKey);
        if (string.IsNullOrEmpty(classKey))
        {
            r.Failed.Add("找不到目标适配器的 class 子键");
            return r;
        }
        r.TargetClassKey = classKey;
        r.Passed_.Add($"目标槽位：{plan.DisplayOwner.Name} → class {classKey}");

        using (RegistryKey? k = Registry.LocalMachine.OpenSubKey(ClassPath + "\\" + classKey))
        {
            if (k is null)
            {
                r.Failed.Add($"打不开注册表键 {ClassPath}\\{classKey}（需要管理员权限）");
                return r;
            }
            object? cur = k.GetValue("OpenGLVendorName", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            r.CurrentValue = cur switch
            {
                string[] arr => arr.FirstOrDefault() ?? "",
                string s => s,
                _ => "",
            };
            r.CurrentValueKind = cur is null ? "None" : k.GetValueKind("OpenGLVendorName").ToString();
            r.Passed_.Add($"当前 OpenGLVendorName（{r.CurrentValueKind}）= {Short(r.CurrentValue)}");
        }

        // 5. 目标适配器的 Flags / Ver 现状（只报告，不作为否决项：
        //    有些驱动本来就没有这两个值，照样能工作）
        r.Passed_.Add("Flags/Ver：写入时统一设为 OpenGLFlags=3 / OpenGLVersion=1");

        r.Passed = r.Failed.Count == 0;
        return r;
    }

    // ------------------------------------------------------------------ 应用

    /// <summary>
    /// 按方案写注册表。**只写一块适配器、只写 OpenGL* 四个值。**
    /// 写前自动备份（已存在未还原的备份则保留原厂值不覆盖），写后回读校验。
    /// </summary>
    public static ApplyResult Apply(RoutePlan plan, bool dryRun = false)
    {
        var res = new ApplyResult();
        if (plan.Kind != RouteKind.IcdSwap)
        {
            res.Message = $"方案不是 IcdSwap（当前 {RoutePlan.KindName(plan.Kind)}），不执行。";
            return res;
        }

        PrecheckResult pre = Precheck(plan);
        foreach (string s in pre.Passed_) res.Log.Add("· " + s);
        if (!pre.Passed)
        {
            foreach (string s in pre.Failed) res.Log.Add("⛔ " + s);
            res.Message = "写前校验未通过，已放弃修改（没有动任何东西）。";
            return res;
        }

        if (dryRun)
        {
            res.Ok = true;
            res.Message = "试运行：校验全部通过，未写入。";
            res.Log.Add($"将要写 {plan.DisplayOwner!.Name}（class {pre.TargetClassKey}）的 OpenGLVendorName = {plan.IcdPath}");
            return res;
        }

        // 权限门：**必须在碰备份文件之前拦住**。
        // 2026-12-10 18:50 踩过：非管理员时写入抛异常 → 备份已被标成 Applied=true →
        // 备份"说谎"（说改过，其实没改成），之后每次 Recover 都报"环境不干净"。
        if (!IsAdmin())
        {
            res.Message = "需要管理员权限才能写 HKLM 显示类注册表。请以管理员身份运行。";
            return res;
        }

        IcdBackup? bk = null;
        try
        {
            // ---- 备份：只在"没有未还原的备份"时写，保护原厂值 ----
            IcdBackup? old = LoadBackup();
            if (old is not null && old.Applied)
            {
                bk = old;
                res.Log.Add($"· 已有未还原的备份（{old.AppliedAt}），保留其中的原厂值，不覆盖");
            }
            else
            {
                bk = CaptureBackup(plan, pre.TargetClassKey);
                bk.Applied = false;          // ★ 先记 false：写成功之后才置 true（见下）
                WbhState.WriteJson(BackupFile, bk);
                res.Log.Add($"· 已备份原厂值 → {Path.Combine(WbhState.DataDir, BackupFile)}");
                foreach (RegValueSnapshot v in bk.Values)
                    res.Log.Add($"    {v.Name}：{v.Kind}｜{Describe(v)}");
            }

            // ---- 写入 ----
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ClassPath + "\\" + pre.TargetClassKey)
                                  ?? throw new InvalidOperationException("无法打开目标注册表键"))
            {
                // 关键：MultiString。写成 String 会让 opengl32 拿到带空格的拼接串 → error 126。
                k.SetValue("OpenGLVendorName", new[] { plan.IcdPath }, RegistryValueKind.MultiString);
                res.Log.Add($"· 已写 OpenGLVendorName（MultiString）= {Short(plan.IcdPath)}");

                // WoW 槽位只在 32 位 dll 确实存在时才写，否则会把 32 位应用打坏
                string wow = plan.IcdPathWow;
                if (!string.IsNullOrEmpty(wow) && File.Exists(wow))
                {
                    k.SetValue("OpenGLVendorNameWoW", new[] { wow }, RegistryValueKind.MultiString);
                    res.Log.Add($"· 已写 OpenGLVendorNameWoW = {Short(wow)}");
                }
                else
                {
                    res.Log.Add("· 跳过 WoW 槽位（没有对应的 32 位 dll）");
                }

                k.SetValue("OpenGLFlags", 3, RegistryValueKind.DWord);
                k.SetValue("OpenGLVersion", 1, RegistryValueKind.DWord);
                res.Log.Add("· 已写 OpenGLFlags=3 / OpenGLVersion=1");
            }

            // ---- 回读校验 ----
            string? readBack = ReadFirst("OpenGLVendorName", pre.TargetClassKey);
            bool kindOk = ReadKind("OpenGLVendorName", pre.TargetClassKey) == "MultiString";
            if (!string.Equals(readBack, plan.IcdPath, StringComparison.OrdinalIgnoreCase) || !kindOk)
            {
                res.Message = $"回读校验失败（kind={ReadKind("OpenGLVendorName", pre.TargetClassKey)}，值={Short(readBack)}），立即还原。";
                Revert();
                return res;
            }

            // ★ 写入 + 回读都成功，才承认"机器处于改过的状态"
            bk.Applied = true;
            bk.AppliedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            bk.AppliedValue = plan.IcdPath;
            WbhState.WriteJson(BackupFile, bk);

            res.Ok = true;
            res.Changed = true;
            res.Message = $"已把 {plan.DisplayOwner!.Name} 的 ICD 指向 {plan.GlHost!.Name}（回读校验通过）。";
            return res;
        }
        catch (Exception ex)
        {
            res.Message = "写入过程异常：" + ex.Message;
            // 写到一半失败也必须还原，绝不留半改状态
            try
            {
                ApplyResult rv = Revert();
                res.Log.Add(rv.Ok ? "· 已还原" : "· 还原失败：" + rv.Message);
            }
            catch (Exception ex2)
            {
                res.Log.Add("· 还原也抛异常：" + ex2.Message);
            }

            // 兜底：如果注册表其实还是原厂值（常见于"没权限、根本没写进去"），
            // 就把备份标回"未改"，避免备份说谎。
            try
            {
                IcdBackup? now = LoadBackup();
                if (now is not null && now.Applied && bk is not null)
                {
                    string cur = ReadFirst("OpenGLVendorName", pre.TargetClassKey) ?? "";
                    string orig = OriginalValue(bk);
                    if (string.Equals(cur, orig, StringComparison.OrdinalIgnoreCase))
                    {
                        now.Applied = false;
                        WbhState.WriteJson(BackupFile, now);
                        res.Log.Add("· 注册表仍是原厂值，已把备份状态改回「未改」");
                    }
                }
            }
            catch { /* 兜底失败就算了，不要盖掉原始异常 */ }

            return res;
        }
    }

    /// <summary>备份里 OpenGLVendorName 的原厂值（第一条）。</summary>
    private static string OriginalValue(IcdBackup bk)
    {
        RegValueSnapshot? v = bk.Values.FirstOrDefault(x => x.Name == "OpenGLVendorName");
        return v?.Strings.FirstOrDefault() ?? "";
    }

    /// <summary>当前进程是否管理员（写 HKLM 的显示类键必须有）。</summary>
    public static bool IsAdmin()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ 还原

    /// <summary>把备份里的原厂值原样写回。**严格按 Kind 写。**</summary>
    public static ApplyResult Revert()
    {
        var res = new ApplyResult();
        IcdBackup? bk = LoadBackup();
        if (bk is null)
        {
            res.Message = "没有备份，无需还原。";
            res.Ok = true;
            return res;
        }

        // class 键可能已经漂移，优先用实例 ID 重新解析
        string? classKey = ResolveClassKey(bk.AdapterInstanceId, bk.ClassKeyAtApply);
        if (string.IsNullOrEmpty(classKey))
        {
            res.Message = $"找不到 {bk.AdapterName} 的 class 子键，无法还原（实例 ID={bk.AdapterInstanceId}）。";
            return res;
        }

        if (!IsAdmin())
        {
            res.Message = "需要管理员权限才能还原注册表。请以管理员身份运行。";
            return res;
        }

        try
        {
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ClassPath + "\\" + classKey)
                                  ?? throw new InvalidOperationException("无法打开注册表键"))
            {
                foreach (RegValueSnapshot v in bk.Values)
                {
                    switch (v.Kind)
                    {
                        case "MultiString":
                            k.SetValue(v.Name, v.Strings.ToArray(), RegistryValueKind.MultiString);
                            break;
                        case "String":
                            k.SetValue(v.Name, v.Strings.FirstOrDefault() ?? "", RegistryValueKind.String);
                            break;
                        case "ExpandString":
                            k.SetValue(v.Name, v.Strings.FirstOrDefault() ?? "", RegistryValueKind.ExpandString);
                            break;
                        case "DWord":
                            k.SetValue(v.Name, v.Dword, RegistryValueKind.DWord);
                            break;
                        default:
                            // 原本不存在 → 删掉我们加的值
                            k.DeleteValue(v.Name, throwOnMissingValue: false);
                            break;
                    }
                    res.Log.Add($"· 还原 {v.Name}（{v.Kind}）");
                }
            }

            bk.Applied = false;
            WbhState.WriteJson(BackupFile, bk);

            res.Ok = true;
            res.Changed = true;
            res.Message = $"已还原 {bk.AdapterName}（class {classKey}）的原厂 OpenGL 设置。";
            return res;
        }
        catch (Exception ex)
        {
            res.Message = "还原失败：" + ex.Message;
            return res;
        }
    }

    /// <summary>
    /// 开机自救：上次改过但没还原（崩溃 / 断电 / 强杀）就立刻还原。
    /// 调用方应在任何"改环境"动作之前调用它。**内部就是 Recover()，只有一个实现。**
    /// </summary>
    public static ApplyResult RestoreIfDirty()
    {
        RecoverResult rr = Recover();
        return new ApplyResult
        {
            Ok = rr.Ok,
            Changed = rr.State is "Restored" or "Repaired",
            Message = rr.Message,
            Log = rr.Log,
        };
    }

    // ------------------------------------------------------------------ 开机自救（Recover）

    /// <summary>
    /// Recover —— 崩溃 / 断电 / 强杀 / 驱动重装之后，把机器恢复到"能正常用"的状态。
    ///
    /// 五种情况分开处理，**不是一律写回原厂值**（写回也可能是错的）：
    ///
    /// | 情况 | 判据 | 动作 | State |
    /// |---|---|---|---|
    /// | 本来就没改过 | 无备份 或 Applied=false | 不动 | Clean |
    /// | 改过且值还是我们写的 | 当前值 == AppliedValue | 按 Kind 写回原厂值 | Restored |
    /// | 值已被别人/驱动改回，且指向存在的 dll | 当前值 ≠ AppliedValue 且文件存在 | **只清标记，不动注册表** | Adopted |
    /// | 值已坏（空 / 指向不存在的文件） | 文件不存在 | 写回原厂值 | Repaired |
    /// | 卡都不见了（换卡/拔卡/驱动卸载） | 实例 ID 与旧 class 键都解析失败 | **不动**，报警 | Orphaned |
    ///
    /// 另外做一次全盘体检：任何适配器的 OpenGLVendorName 指向不存在的 dll → 报 BrokenIcd
    /// （这是 error 126 的来源：opengl32 拿到死路径 → 整机 OpenGL 报废）。
    /// </summary>
    public static RecoverResult Recover(bool dryRun = false)
    {
        var r = new RecoverResult();
        IcdBackup? bk = LoadBackup();

        // ---- 情况 1：没有未还原的改动 ----
        if (bk is null || !bk.Applied)
        {
            r.State = "Clean";
            r.Ok = true;
            r.Message = bk is null ? "没有备份，无需还原。" : "上次的改动已还原，无需处理。";
            ScanBrokenIcd(r);
            return r;
        }

        // ---- 卡还在吗 ----
        string? classKey = ResolveClassKey(bk.AdapterInstanceId, bk.ClassKeyAtApply);
        if (string.IsNullOrEmpty(classKey))
        {
            r.State = "Orphaned";
            r.Ok = false;
            r.Message = $"备份指向的适配器已不存在（{bk.AdapterName}），不敢往别的卡上写。";
            r.Log.Add($"实例 ID：{bk.AdapterInstanceId}");
            r.Log.Add($"旧 class 键：{bk.ClassKeyAtApply}");
            r.Log.Add("可能是换卡 / 拔卡 / 驱动卸载。请打开工具箱重新检测环境，再决定是否清理这份备份。");
            return r;
        }

        string cur = ReadFirst("OpenGLVendorName", classKey) ?? "";
        string kind = ReadKind("OpenGLVendorName", classKey);
        r.Log.Add($"适配器：{bk.AdapterName}（class {classKey}）");
        r.Log.Add($"当前值（{kind}）：{Short(cur)}");
        r.Log.Add($"改时写的值：{Short(bk.AppliedValue)}");

        bool stillOurs = !string.IsNullOrEmpty(bk.AppliedValue)
                         && string.Equals(cur, bk.AppliedValue, StringComparison.OrdinalIgnoreCase);
        bool curBroken = string.IsNullOrEmpty(cur) || !File.Exists(cur);

        // ---- 情况 1.5：注册表本来就是原厂值（备份状态说谎）→ 只清标记，不动注册表 ----
        // 触发场景：上次写的时候没权限 / 写失败但还原也失败，备份被标成 Applied=true。
        // 2026-12-10 18:50 实际发生过一次。这种"假脏"必须能自愈，否则每次开机都报"环境不干净"。
        string orig = OriginalValue(bk);
        if (!string.IsNullOrEmpty(orig) && string.Equals(cur, orig, StringComparison.OrdinalIgnoreCase))
        {
            bk.Applied = false;
            if (!dryRun) WbhState.WriteJson(BackupFile, bk);
            r.State = "Clean";
            r.Ok = true;
            r.Message = "注册表本来就是原厂值（上次的改动没写进去），只清理了状态标记。";
            ScanBrokenIcd(r);
            return r;
        }

        // ---- 情况 2：值已被别人改回，而且指向的文件是好的 → 不要多管闲事 ----
        if (!stillOurs && !curBroken)
        {
            bk.Applied = false;
            if (!dryRun) WbhState.WriteJson(BackupFile, bk);
            r.State = "Adopted";
            r.Ok = true;
            r.Message = "当前 ICD 已被驱动或别的程序改回，且指向的文件存在，不做改动。";
            r.Log.Add("（若强行写回原厂值，反而可能写入一个已被新驱动删除的旧路径）");
            ScanBrokenIcd(r);
            return r;
        }

        // ---- 情况 3 / 4：还原 ----
        if (dryRun)
        {
            r.State = stillOurs ? "Restored" : "Repaired";
            r.Ok = true;
            r.Message = "试运行：将按 Kind 还原原厂值，未写入。";
            return r;
        }

        ApplyResult rv = Revert();
        r.Log.AddRange(rv.Log);
        if (!rv.Ok)
        {
            r.State = "Manual";
            r.Ok = false;
            r.Message = "还原失败，需要手工处理：" + rv.Message;
            return r;
        }

        r.State = stillOurs ? "Restored" : "Repaired";
        r.Ok = true;
        r.Message = stillOurs
            ? $"发现上次未还原的改动，已还原 {bk.AdapterName} 的原厂设置。"
            : $"{bk.AdapterName} 的 ICD 指向了不存在的文件（OpenGL 会报 error 126），已还原原厂值。";
        ScanBrokenIcd(r);
        return r;
    }

    /// <summary>
    /// 体检：所有显示类适配器里，OpenGLVendorName 指向不存在文件的都列出来。
    /// **只报告，不改**——不知道原厂值是什么的情况下乱写更危险。
    /// </summary>
    private static void ScanBrokenIcd(RecoverResult r)
    {
        try
        {
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(ClassPath);
            if (root is null) return;

            foreach (string sub in root.GetSubKeyNames())
            {
                if (sub.Length != 4 || !sub.All(char.IsAsciiDigit)) continue;
                using RegistryKey? k = root.OpenSubKey(sub);
                if (k is null) continue;

                string? v = ReadFirstIn(k, "OpenGLVendorName");
                if (string.IsNullOrEmpty(v)) continue;      // 没配 OpenGL，正常（虚拟适配器就是这样）
                if (File.Exists(v)) continue;

                string desc = k.GetValue("DriverDesc") as string ?? "(未知适配器)";
                r.Log.Add($"⚠️ {desc}（class {sub}）的 OpenGLVendorName 指向不存在的文件：{Short(v)}");
                if (r.State == "Clean") r.State = "BrokenIcd";
                r.Ok = false;
                r.Message = "有适配器的 OpenGL ICD 指向了不存在的文件（OpenGL 会报 error 126）。";
            }
        }
        catch (Exception ex)
        {
            r.Log.Add("体检跳过：" + ex.Message);
        }
    }

    private static string? ReadFirstIn(RegistryKey k, string name)
    {
        object? v = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return v switch
        {
            string[] arr => arr.FirstOrDefault(),
            string s => s,
            _ => null,
        };
    }

    // ------------------------------------------------------------------ 独立进程复验

    /// <summary>
    /// 起独立进程跑 GlProbe，读 GL 落点。
    /// **必须独立进程**：opengl32 每进程只读一次注册表，同进程复测等于没测。
    /// </summary>
    public static GlProbeResult Probe(string? probeExe = null)
    {
        var res = new GlProbeResult();
        string exe = probeExe ?? FindProbe();
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            res.Message = "找不到 GlProbe.exe，无法复验。";
            return res;
        }

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("进程启动失败");
            string stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(20000);
            res.Raw = stdout.Trim();
            res.ExitCode = p.HasExited ? p.ExitCode : -1;
            foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                string k = line[..i].Trim();
                string v = line[(i + 1)..].Trim();
                if (k == "GL_VENDOR") res.Vendor = v;
                else if (k == "GL_RENDERER") res.Renderer = v;
                else if (k == "GL_VERSION") res.Version = v;
                else if (k == "ERROR") res.Message = v;
            }
            res.Ok = res.ExitCode == 0 && !string.IsNullOrEmpty(res.Renderer);
            return res;
        }
        catch (Exception ex)
        {
            res.Message = "探测失败：" + ex.Message;
            return res;
        }
    }

    /// <summary>GlProbe 放在主程序同目录（tools/dev/GlProbe/bin/... 只在开发期用）。</summary>
    private static string FindProbe()
    {
        string dir = AppContext.BaseDirectory;
        string p = Path.Combine(dir, "GlProbe.exe");
        if (File.Exists(p)) return p;
        // 开发期兜底①：从当前目录往上找兄弟项目（EnvProbe.exe 跑在 tools/dev/EnvProbe/bin/... 时命中）
        // 开发期兜底②：往上找到项目根（有 wbh.sln 那层）后，去 tools/dev/GlProbe/bin/... 找。
        // 2026-12-10 19:26 实测补②：wbh.dll 跑在 src/Wbh.App/bin/... 时，①够不到 tools/dev，
        // 门禁按设计拦住启动（没禁卡没切屏，安全），但报"找不到探针"是工具缺陷。
        string? cur = dir;
        for (int i = 0; i < 8 && cur is not null; i++)
        {
            string cand1 = Path.Combine(cur, "GlProbe", "bin", "Release", "net8.0-windows", "GlProbe.exe");
            if (File.Exists(cand1)) return cand1;
            string cand2 = Path.Combine(cur, "tools", "dev", "GlProbe", "bin", "Release", "net8.0-windows", "GlProbe.exe");
            if (File.Exists(cand2)) return cand2;
            cur = Directory.GetParent(cur)?.FullName;
        }
        return "";
    }

    // ------------------------------------------------------------------ 内部工具

    /// <summary>
    /// 判断探测结果是否"看起来就是目标卡"。**不认厂商名，只认卡名里的特征词。**
    /// 例：卡名 "NVIDIA Tesla V100-SXM2-16GB"，GL_RENDERER 是
    /// "Tesla V100-SXM2-16GB/PCIe/SSE2"（不含 "NVIDIA" 字样），所以必须按词匹配而不是整串。
    /// </summary>
    public static bool RendererLooksLike(GlProbeResult r, CardIdentity card) =>
        r.Ok && TextLooksLikeCard(r.Renderer + " " + r.Vendor, card);

    /// <summary>
    /// 一段文本（GL_RENDERER / 达芬奇日志里的 device 名）是不是在说这张卡。
    /// 单一实现：探针判词和日志判词共用，避免两处规则不一致（那会是最难查的 bug）。
    /// </summary>
    public static bool TextLooksLikeCard(string? text, CardIdentity? card)
    {
        if (string.IsNullOrEmpty(text) || card is null || string.IsNullOrEmpty(card.Name)) return false;
        string hay = text.ToUpperInvariant();
        foreach (string t in Tokens(card.Name))
            if (hay.Contains(t, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 读某块适配器当前的 OpenGLVendorName（MultiString 的第一条）。
    /// 供 Gate 判断"ICD 现在是不是我们要的值"、供 Recover 判断"现在处于什么状态"。
    /// </summary>
    public static string ReadCurrentValue(CardIdentity card, string? classKeyHint = null)
    {
        if (card is null) return "";
        string? ck = ResolveClassKey(card.InstanceId, classKeyHint ?? "");
        return ck is null ? "" : (ReadFirst("OpenGLVendorName", ck) ?? "");
    }

    private static readonly HashSet<string> GenericWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "NVIDIA", "AMD", "ATI", "INTEL", "CORPORATION", "GRAPHICS", "DISPLAY", "ADAPTER",
        "CARD", "VIDEO", "DEVICE", "MICROSOFT", "BASIC", "RENDER", "DRIVER", "GENERIC",
        "PNP", "MONITOR", "VIRTUAL", "SERIES", "FAMILY", "COMPATIBILITY", "PROFILE",
    };

    private static IEnumerable<string> Tokens(string? name)
    {
        if (string.IsNullOrEmpty(name)) yield break;
        foreach (string raw in name.Split(new[] { ' ', '-', '/', '(', ')', ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string t = raw.ToUpperInvariant();
            if (t.Length >= 3 && !GenericWords.Contains(t)) yield return t;
        }
    }

    private static IcdBackup CaptureBackup(RoutePlan plan, string classKey)
    {
        var bk = new IcdBackup
        {
            TakenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            MachineName = Environment.MachineName,
            AdapterInstanceId = plan.DisplayOwner?.InstanceId ?? "",
            AdapterName = plan.DisplayOwner?.Name ?? "",
            ClassKeyAtApply = classKey,
        };

        using RegistryKey? k = Registry.LocalMachine.OpenSubKey(ClassPath + "\\" + classKey);
        foreach (string name in ManagedValues)
        {
            object? v = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var snap = new RegValueSnapshot { Name = name };
            if (v is null)
            {
                snap.Kind = "None";
            }
            else
            {
                RegistryValueKind kind = k!.GetValueKind(name);
                snap.Kind = kind.ToString();
                switch (kind)
                {
                    case RegistryValueKind.MultiString:
                        snap.Strings = ((string[])v).ToList();
                        break;
                    case RegistryValueKind.DWord:
                        snap.Dword = Convert.ToInt32(v);
                        break;
                    default:
                        snap.Strings = new List<string> { v.ToString() ?? "" };
                        break;
                }
            }
            bk.Values.Add(snap);
        }
        return bk;
    }

    /// <summary>实例 ID → class 键（权威链路），失败回落到备份里记的旧编号。</summary>
    private static string? ResolveClassKey(string instanceId, string fallback)
    {
        if (!string.IsNullOrEmpty(instanceId))
        {
            try
            {
                using RegistryKey? k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instanceId);
                string driver = k?.GetValue("Driver") as string ?? "";
                int i = driver.LastIndexOf('\\');
                if (i > 0 && i < driver.Length - 1)
                {
                    string sub = driver[(i + 1)..];
                    if (sub.Length == 4 && sub.All(char.IsAsciiDigit)) return sub;
                }
            }
            catch { /* 回落 */ }
        }
        return string.IsNullOrEmpty(fallback) ? null : fallback;
    }

    private static string? ReadFirst(string name, string classKey)
    {
        using RegistryKey? k = Registry.LocalMachine.OpenSubKey(ClassPath + "\\" + classKey);
        object? v = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return v switch
        {
            string[] arr => arr.FirstOrDefault(),
            string s => s,
            _ => null,
        };
    }

    private static string ReadKind(string name, string classKey)
    {
        using RegistryKey? k = Registry.LocalMachine.OpenSubKey(ClassPath + "\\" + classKey);
        object? v = k?.GetValue(name);
        return v is null ? "None" : k!.GetValueKind(name).ToString();
    }

    private static string Describe(RegValueSnapshot v) => v.Kind switch
    {
        "MultiString" => string.Join(" | ", v.Strings.Select(Short)),
        "DWord" => v.Dword.ToString(),
        "None" => "（原本不存在）",
        _ => Short(v.Strings.FirstOrDefault() ?? ""),
    };

    private static string Short(string? p)
    {
        if (string.IsNullOrEmpty(p)) return "（空）";
        string[] parts = p.Split('\\');
        return parts.Length <= 2 ? p : "...\\" + string.Join("\\", parts[^2..]);
    }

    /// <summary>读 PE 头判断架构：x64 / x86 / null（不是有效 PE）。</summary>
    private static string? PeMachine(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40) return null;
            fs.Position = 0x3C;
            int peOff = br.ReadInt32();
            if (peOff <= 0 || peOff + 6 > fs.Length) return null;
            fs.Position = peOff;
            if (br.ReadUInt32() != 0x00004550) return null;   // "PE\0\0"
            ushort machine = br.ReadUInt16();
            return machine switch
            {
                0x8664 => "x64",
                0x014C => "x86",
                0xAA64 => "arm64",
                _ => "0x" + machine.ToString("X4"),
            };
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);
}

/// <summary>独立进程 GL 探测的结果。</summary>
public sealed class GlProbeResult
{
    public bool Ok { get; set; }
    public string Vendor { get; set; } = "";
    public string Renderer { get; set; } = "";
    public string Version { get; set; } = "";
    public string Raw { get; set; } = "";
    public int ExitCode { get; set; }
    public string Message { get; set; } = "";

    /// <summary>判据：Renderer 里必须出现目标卡的厂商关键词。</summary>
    public bool RendererIs(string keyword) =>
        !string.IsNullOrEmpty(Renderer) && Renderer.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    public string Report()
    {
        if (!Ok) return "❌ GL 探测失败：" + (string.IsNullOrEmpty(Message) ? $"exit={ExitCode}" : Message);
        return $"GL_VENDOR={Vendor}\nGL_RENDERER={Renderer}\nGL_VERSION={Version}";
    }
}
