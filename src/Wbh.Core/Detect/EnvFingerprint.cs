using Microsoft.Win32;
using Wbh.Core.Hardware;
using Wbh.Core.State;

namespace Wbh.Core.Detect;

// =====================================================================================
// EnvFingerprint —— 环境指纹：把「身份」和「编号」彻底分开
//
// 为什么必须做（2026-12-10 两次实测踩出来的）：
//
//   ① 适配器 class 键会漂。同一天里 AMD 从 0002 漂到 0000（卸载重装 V100+RX580 驱动后）。
//      任何写死 \000N 的代码，第二天就指错卡。
//   ② nvoglv64.dll 的完整路径会漂。它在 DriverStore\FileRepository\<inf>_amd64_<hash>\ 里，
//      hash 段一升级驱动就变。今天备份下来的路径，明天就是死路径。
//   ③ \\.\DISPLAYn 的编号会漂且会复用。今天见过 DISPLAY1 / DISPLAY8 / DISPLAY19 / DISPLAY21 / DISPLAY22。
//   ④ LUID 每次开机都变，天生不能当身份。
//   ⑤ 虚拟适配器会「借用」真卡的名字。MTT 改 friendlyname=AMD 后，DXGI 里出现两张同名
//      "AMD Radeon RX 580 2048SP"，LUID 不同、output=0。按名字认卡会认成两张真卡。
//
// 所以本类的全部意义只有一句：
//   **身份（跨重装/升级/换编号不变）用于"还是不是同一台机器、同一批卡"；
//     编号（会变）只用于"这一次要去哪个注册表键、哪块屏"，且必须每次现场重取，绝不信缓存。**
//
// 判据边界（刻意保守）：
//   - 只有「物理卡集合」或「物理屏集合」变了才算 Structural（需要重新求解路线）；
//   - 编号漂移、驱动版本变化、分辨率/坐标/主屏变化一律算 Drifted（静默重算，不打扰用户）。
//     驱动升级不需要惊动用户，因为每次启动前都会真跑一次 GL 探测（见 IcdRouteCore 的复验规则），
//     探测本身就是最终判据，比任何指纹都可靠。
//   - 指纹只回答"变了没变、变了什么"，**不回答"该怎么修"**。修是 IcdRouteCore 的事。
//
// 全部只读：本文件不写注册表、不碰设备、不启停任何东西。
// =====================================================================================

/// <summary>指纹差异等级。顺序有意义：越往后越需要人介入。</summary>
public enum EnvDelta
{
    /// <summary>没有可比对的旧指纹（首次运行 / 换了机器 / 文件损坏）。</summary>
    Unknown = 0,
    /// <summary>身份与编号全一致。可以放心复用上次求出的路线。</summary>
    Same = 1,
    /// <summary>身份没变，只是编号/驱动/拓扑变了。静默重算即可，不要提示用户。</summary>
    Drifted = 2,
    /// <summary>物理卡集合或物理屏集合变了。必须重新求解路线，并告诉用户变了什么。</summary>
    Structural = 3,
}

/// <summary>
/// 一块适配器的**编号**（会变，绝不能当身份）。
/// 这些值只在"本次运行内"有效，落盘后下次必须重新取。
/// </summary>
public sealed class AdapterNumbering
{
    /// <summary>注册表 {4d36e968}\000N 的 N。**仅用于本次定位**，重装驱动就变。</summary>
    public string ClassKey { get; set; } = "";
    /// <summary>该适配器当前 OpenGL ICD（OpenGLVendorName 优先，回落到旧键）。可能是空。</summary>
    public string IcdPath { get; set; } = "";
    public string IcdPathWow { get; set; } = "";
    /// <summary>ICD 指向的文件此刻是否真在磁盘上。驱动升级后常见"路径在、文件没了"。</summary>
    public bool IcdExists { get; set; }
    /// <summary>这块适配器名下当前在线的屏（\\.\DISPLAYn）。空=没有输出。</summary>
    public List<string> DisplayNames { get; set; } = new();
}

/// <summary>
/// 一块适配器的**身份**（跨重装驱动 / 升级驱动 / 编号漂移都不变）。
/// </summary>
public sealed class CardIdentity
{
    /// <summary>VEN_xxxx&amp;DEV_xxxx[&amp;SUBSYS_xxxxxxxx]，由 HardwareScan.HardwareKey 归一化。</summary>
    public string PciKey { get; set; } = "";
    /// <summary>PCI 位置段（实例 ID 最后一段，形如 4&amp;2b8f9c0&amp;0&amp;0008）。换插槽才会变。</summary>
    public string PciLocation { get; set; } = "";
    /// <summary>完整设备实例 ID。用于去重（同型号两张卡靠它区分）。</summary>
    public string InstanceId { get; set; } = "";
    /// <summary>型号名（DriverDesc / DeviceDesc），只给人看，不参与判等。</summary>
    public string Name { get; set; } = "";
    /// <summary>是否物理卡（实例 ID 以 PCI\ 开头）。虚拟适配器一律 false。</summary>
    public bool IsPhysical { get; set; }
    /// <summary>驱动版本，仅用于发现"驱动变了"，不参与身份判等。</summary>
    public string DriverVersion { get; set; } = "";

    /// <summary>参与身份判等的键：物理卡用 PCI 键+位置；虚拟卡用实例 ID（虚拟卡会借用真卡名）。</summary>
    public string IdentityKey =>
        IsPhysical
            ? PciKey + "|" + PciLocation
            : "VIRTUAL|" + InstanceId.ToLowerInvariant();

    /// <summary>
    /// 第 1 层身份：**槽位 + 厂商**。最稳的一层。
    /// 刷 BIOS / 改 SUBSYS / 重装驱动 / 升级驱动都不变；只有把卡拔下来换个 PCIe 槽才变。
    /// </summary>
    public string SlotKey =>
        IsPhysical
            ? PciLocation + "|" + VendorOf(PciKey)
            : "VIRTUAL|" + InstanceId.ToLowerInvariant();

    /// <summary>
    /// 第 2 层身份：**芯片**（VEN+DEV）。同一槽位换了芯片 = 真换卡（V100→A100 就是这种）。
    /// </summary>
    public string ChipKey =>
        IsPhysical ? StripSubsys(PciKey) : "VIRTUAL|" + InstanceId.ToLowerInvariant();

    private static string VendorOf(string? pciKey)
    {
        if (string.IsNullOrEmpty(pciKey)) return "";
        int i = pciKey.IndexOf('&');
        return i > 0 ? pciKey[..i] : pciKey;
    }

    private static string StripSubsys(string? pciKey)
    {
        if (string.IsNullOrEmpty(pciKey)) return "";
        int i = pciKey.IndexOf("&SUBSYS_", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? pciKey[..i] : pciKey;
    }
}

/// <summary>一块在线屏的**身份**：显示器硬件 ID + 是否虚拟。换线换口才变。</summary>
public sealed class MonitorIdentity
{
    /// <summary>MONITOR\GSM5B08 这样的显示器硬件 ID（去掉尾部 \0001 序号段）。虚拟屏读不到时为空。</summary>
    public string MonitorKey { get; set; } = "";
    /// <summary>GDI DeviceString（如 "Generic PnP Monitor" / "Virtual Display Driver"）。</summary>
    public string Name { get; set; } = "";
    public bool IsVirtual { get; set; }

    /// <summary>参与身份判等的键。虚拟屏一律归为一个"虚拟"身份，数量另算。</summary>
    public string IdentityKey =>
        IsVirtual ? "VIRTUAL-MONITOR" : (string.IsNullOrEmpty(MonitorKey) ? "UNKNOWN|" + Name : MonitorKey);
}

/// <summary>一块在线屏的**编号**：DISPLAYn、坐标、分辨率、主屏标记。全是会变的值。</summary>
public sealed class ScreenNumbering
{
    public string DeviceName { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public uint Refresh { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public bool IsPrimary { get; set; }
}

/// <summary>一次环境快照。落盘为 env-fingerprint.json，下次启动时拿来比对。</summary>
public sealed class EnvSnapshot
{
    /// <summary>采集时间（本地时间，只给人看）。</summary>
    public string TakenAt { get; set; } = "";
    /// <summary>机器名。指纹来自另一台机器时直接判 Unknown，不硬比。</summary>
    public string MachineName { get; set; } = "";
    /// <summary>物理卡身份清单（判 Structural 只用这部分）。</summary>
    public List<CardIdentity> Cards { get; set; } = new();
    /// <summary>虚拟适配器身份清单（MTT/Zako 启用与否不该算换卡，所以单列）。</summary>
    public List<CardIdentity> VirtualAdapters { get; set; } = new();
    /// <summary>编号表，key = CardIdentity.IdentityKey。</summary>
    public Dictionary<string, AdapterNumbering> Numbers { get; set; } = new();
    /// <summary>物理屏身份清单。</summary>
    public List<MonitorIdentity> Monitors { get; set; } = new();
    /// <summary>屏编号清单。</summary>
    public List<ScreenNumbering> ScreenNumbers { get; set; } = new();
    /// <summary>采集过程中的异常（读不到某项时记这里，不吞掉）。</summary>
    public List<string> Warnings { get; set; } = new();
}

/// <summary>一次比对的结果。Human 是给人看的结论，Reasons 是给日志/界面列的依据。</summary>
public sealed class EnvDiff
{
    public EnvDelta Delta { get; set; } = EnvDelta.Unknown;
    /// <summary>是否必须重新求解（Drifted / Structural / Unknown 都要）。</summary>
    public bool NeedsReResolve => Delta != EnvDelta.Same;
    /// <summary>是否需要打扰用户（只有 Structural 才需要）。</summary>
    public bool NeedsUserAttention => Delta == EnvDelta.Structural;
    /// <summary>结构变化的依据（换卡、加卡、拔屏…）。</summary>
    public List<string> StructuralReasons { get; set; } = new();
    /// <summary>编号漂移的依据（000N 变了、DISPLAYn 变了、驱动升级…）。</summary>
    public List<string> DriftReasons { get; set; } = new();
    /// <summary>驱动版本是否变过（变了就必须重解析 ICD 路径，不能用缓存）。</summary>
    public bool DriverChanged { get; set; }
    /// <summary>一句话结论。</summary>
    public string Human { get; set; } = "";
}

/// <summary>
/// 环境指纹采集 / 比对 / 持久化。只读，不修改系统。
/// 用途：让"换卡、换驱动、重装设备、禁用卡、编号漂移"这些情况在**启动达芬奇之前**就被识别，
/// 从而决定"照旧走"还是"重新求解"，而不是靠人记上次配的是什么。
/// </summary>
public static class EnvFingerprint
{
    /// <summary>指纹文件名（落在 %APPDATA%\wbh\data\）。</summary>
    public const string FileName = "env-fingerprint.json";

    private const string DisplayClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>显示适配器类 GUID（不带花括号，便于和 Enum\...\Driver 里的值比较）。</summary>
    private const string DisplayClassGuid = "4d36e968-e325-11ce-bfc1-08002be10318";

    // ------------------------------------------------------------------ 采集

    /// <summary>
    /// 采集当前环境指纹。全部只读。
    /// 卡来源 = SetupAPI（能拿到无输出口的算卡）；屏来源 = GDI（能拿到坐标与主屏标记）。
    /// </summary>
    public static EnvSnapshot Capture()
    {
        var snap = new EnvSnapshot
        {
            TakenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            MachineName = Environment.MachineName,
        };

        // ---- 1. 适配器：身份 + 编号 ----
        ClassKeyMap classKeyByPci = ReadClassKeyMap(snap);

        foreach (SetupAdapter a in HardwareScan.EnumerateDisplayAdapters())
        {
            if (string.IsNullOrEmpty(a.InstanceId) && string.IsNullOrEmpty(a.Name)) continue;

            string pciKey = HardwareScan.HardwareKey(a.InstanceId ?? "");
            var card = new CardIdentity
            {
                PciKey = pciKey,
                PciLocation = PciLocationOf(a.InstanceId),
                InstanceId = a.InstanceId ?? "",
                Name = a.Name ?? "",
                IsPhysical = IsPhysicalInstance(a.InstanceId),
                DriverVersion = a.DriverVersion ?? "",
            };

            // 同型号两张卡：PciKey 相同，靠 PciLocation / InstanceId 区分。
            if (card.IsPhysical) snap.Cards.Add(card);
            else snap.VirtualAdapters.Add(card);

            // ---- 编号：class 键 + ICD 路径（不用 000N 当身份）----
            // 先走权威链路 Enum\<实例ID>\Driver → {class guid}\000N，对 PCI 卡和 ROOT\ 虚拟卡都成立；
            // 只有它失败（权限/异常）才回落到"PCI 键 → class 键"的启发式匹配。
            string classKey = ReadClassKeyByInstance(card.InstanceId);
            if (string.IsNullOrEmpty(classKey)) classKey = LookupClassKey(classKeyByPci, pciKey);

            var num = new AdapterNumbering { ClassKey = classKey };
            if (!string.IsNullOrEmpty(classKey))
            {
                ReadIcd(classKey, num);
            }
            snap.Numbers[card.IdentityKey] = num;
        }

        // ---- 2. 屏：身份 + 编号 ----
        List<ScreenInfo> screens = HardwareScan.EnumerateScreens();
        foreach (ScreenInfo s in screens)
        {
            MonitorInfoOf(s.DeviceName, snap, out string monKey, out string monName);
            // 虚拟判定两条来源都要看：适配器串（"Virtual Display Driver"）和显示器串。
            // 只看适配器串会漏掉"虚拟卡挂真显示器"这种奇怪组合。
            bool virt = HardwareScan.IsVirtualName(s.DeviceString ?? "") || HardwareScan.IsVirtualName(monName);
            snap.Monitors.Add(new MonitorIdentity
            {
                MonitorKey = monKey,
                Name = string.IsNullOrWhiteSpace(monName) ? (s.DeviceString ?? "") : monName,
                IsVirtual = virt,
            });
            snap.ScreenNumbers.Add(new ScreenNumbering
            {
                DeviceName = s.DeviceName,
                Width = s.Width,
                Height = s.Height,
                Refresh = s.Refresh,
                X = s.PositionX,
                Y = s.PositionY,
                IsPrimary = s.IsPrimary,
            });

            // 把屏编号挂到它所属适配器的 DisplayNames 上。
            // 用 VEN+DEV 粗匹配（GDI 的 DeviceID 与 SetupAPI 的实例 ID 在 SUBSYS 段上不一定一致），
            // 先匹配物理卡；物理卡没命中再看虚拟适配器。
            string ownerKey = CoarseKey(HardwareScan.HardwareKey(s.DeviceId ?? ""));
            if (!string.IsNullOrEmpty(ownerKey))
            {
                CardIdentity? owner =
                    snap.Cards.FirstOrDefault(c => CoarseKey(c.PciKey) == ownerKey)
                    ?? snap.VirtualAdapters.FirstOrDefault(c => CoarseKey(c.PciKey) == ownerKey);
                if (owner is not null && snap.Numbers.TryGetValue(owner.IdentityKey, out AdapterNumbering? num))
                    num.DisplayNames.Add(s.DeviceName);
            }
        }

        if (snap.Cards.Count == 0) snap.Warnings.Add("没枚举到任何物理显示适配器（SetupAPI 返回空）");
        if (snap.ScreenNumbers.Count == 0) snap.Warnings.Add("没枚举到任何在线屏（GDI 返回空）");

        return snap;
    }

    // ------------------------------------------------------------------ 比对

    /// <summary>
    /// 比对两次快照。规则见文件头：只有物理卡集合 / 物理屏集合变化才算 Structural。
    /// </summary>
    public static EnvDiff Compare(EnvSnapshot? prev, EnvSnapshot now)
    {
        var diff = new EnvDiff();

        static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        if (prev is null)
        {
            diff.Delta = EnvDelta.Unknown;
            diff.DriftReasons.Add("没有可比对的旧指纹（首次运行或指纹文件损坏）");
            diff.Human = "首次运行：没有历史指纹，按全新环境求解。";
            return diff;
        }

        if (!string.Equals(prev.MachineName, now.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            diff.Delta = EnvDelta.Unknown;
            diff.DriftReasons.Add($"指纹来自另一台机器（{prev.MachineName} → {now.MachineName}），不做比对");
            diff.Human = "换了机器：旧指纹不适用，按全新环境求解。";
            return diff;
        }

        // ---- A. 物理卡：三层身份配对 ----
        // 为什么必须分层：SUBSYS 存在 VBIOS 里，**刷魔改 BIOS 会改掉它**。
        // 只按 IdentityKey（含 SUBSYS）判等，刷个 BIOS 就会被当成"换卡"，属于误报。
        // 配对顺序：完整身份 → 同槽位+同芯片 → 同槽位（换卡）→ 同芯片（换插槽）→ 新增/移除。
        var prevLeft = prev.Cards.ToList();
        var nowLeft = now.Cards.ToList();
        var pairs = new List<(CardIdentity Old, CardIdentity Cur)>();
        var newKeyToOld = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Pair(CardIdentity o, CardIdentity c)
        {
            pairs.Add((o, c));
            newKeyToOld[c.IdentityKey] = o.IdentityKey;
            prevLeft.Remove(o);
            nowLeft.Remove(c);
        }

        // A1 完整身份一致：同一张卡，什么都没变
        foreach (CardIdentity c in nowLeft.ToList())
        {
            CardIdentity? m = prevLeft.FirstOrDefault(p => Eq(p.IdentityKey, c.IdentityKey));
            if (m is not null) Pair(m, c);
        }

        // A2 同槽位 + 同芯片：SUBSYS 变了（刷 BIOS / 改 ID）→ 漂移，不是换卡
        foreach (CardIdentity c in nowLeft.ToList())
        {
            CardIdentity? m = prevLeft.FirstOrDefault(p => Eq(p.SlotKey, c.SlotKey) && Eq(p.ChipKey, c.ChipKey));
            if (m is null) continue;
            diff.DriftReasons.Add($"卡 ID 变化（刷 BIOS / 改 ID）：{c.Name} {m.PciKey} → {c.PciKey}（同槽位同芯片，不算换卡）");
            Pair(m, c);
        }

        // A3 同槽位换芯片：真换卡（V100→A100 走这条）
        foreach (CardIdentity c in nowLeft.ToList())
        {
            CardIdentity? m = prevLeft.FirstOrDefault(p => Eq(p.SlotKey, c.SlotKey));
            if (m is null) continue;
            diff.StructuralReasons.Add($"同一插槽换了卡：{m.Name} → {c.Name}（{m.ChipKey} → {c.ChipKey}）");
            Pair(m, c);
        }

        // A4 同芯片换插槽：同一张卡挪了位置，对 GL 路由毫无影响
        foreach (CardIdentity c in nowLeft.ToList())
        {
            CardIdentity? m = prevLeft.FirstOrDefault(p => Eq(p.ChipKey, c.ChipKey));
            if (m is null) continue;
            diff.DriftReasons.Add($"换插槽：{c.Name} {m.PciLocation} → {c.PciLocation}（同一张卡）");
            Pair(m, c);
        }

        // A5 剩下的 = 新增 / 移除
        foreach (CardIdentity c in nowLeft)
            diff.StructuralReasons.Add($"新增物理卡：{c.Name}（{c.PciKey} @ {c.PciLocation}）");
        foreach (CardIdentity o in prevLeft)
            diff.StructuralReasons.Add($"物理卡不见了：{o.Name}（{o.PciKey} @ {o.PciLocation}）");

        // ---- B. 物理屏集合 ----
        var prevMon = prev.Monitors.Where(m => !m.IsVirtual)
            .Select(m => m.IdentityKey).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
        var nowMon = now.Monitors.Where(m => !m.IsVirtual)
            .Select(m => m.IdentityKey).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();

        foreach (string m in nowMon.Except(prevMon, StringComparer.OrdinalIgnoreCase))
            diff.StructuralReasons.Add($"新增物理屏：{m}");
        foreach (string m in prevMon.Except(nowMon, StringComparer.OrdinalIgnoreCase))
            diff.StructuralReasons.Add($"物理屏不见了：{m}");

        // ---- C. 驱动版本（漂移，不算结构变化；但必须重解析 ICD 路径）----
        // 用配对结果比，不能用 IdentityKey 查表：SUBSYS 一变键就对不上了。
        foreach ((CardIdentity o, CardIdentity c) in pairs)
        {
            if (!Eq(o.DriverVersion, c.DriverVersion))
            {
                diff.DriverChanged = true;
                diff.DriftReasons.Add(
                    $"驱动版本变化：{c.Name} {ShowVer(o.DriverVersion)} → {ShowVer(c.DriverVersion)}");
            }
        }

        // ---- D. 编号漂移：class 键 / ICD 路径 / DISPLAYn ----
        foreach (var kv in now.Numbers)
        {
            // 身份键可能因 SUBSYS 变化而改，先翻译回旧键再查
            string oldKey = newKeyToOld.TryGetValue(kv.Key, out string? mapped) ? mapped : kv.Key;
            if (!prev.Numbers.TryGetValue(oldKey, out AdapterNumbering? old)) continue;
            AdapterNumbering cur = kv.Value;
            string cardName = now.Cards.FirstOrDefault(c => Eq(c.IdentityKey, kv.Key))?.Name
                              ?? now.VirtualAdapters.FirstOrDefault(c => Eq(c.IdentityKey, kv.Key))?.Name
                              ?? kv.Key;

            if (!string.Equals(old.ClassKey, cur.ClassKey, StringComparison.OrdinalIgnoreCase))
                diff.DriftReasons.Add($"class 键漂移：{cardName} {Show(old.ClassKey)} → {Show(cur.ClassKey)}");

            if (!string.Equals(old.IcdPath, cur.IcdPath, StringComparison.OrdinalIgnoreCase))
                diff.DriftReasons.Add($"ICD 路径变化：{cardName} {Short(old.IcdPath)} → {Short(cur.IcdPath)}");

            if (!cur.IcdExists && !string.IsNullOrEmpty(cur.IcdPath))
                diff.DriftReasons.Add($"ICD 路径失效：{cardName} 指向的 DLL 不在磁盘上（{Short(cur.IcdPath)}）");

            var oldDisp = old.DisplayNames.OrderBy(x => x).ToList();
            var curDisp = cur.DisplayNames.OrderBy(x => x).ToList();
            if (!oldDisp.SequenceEqual(curDisp, StringComparer.OrdinalIgnoreCase))
                diff.DriftReasons.Add(
                    $"屏编号变化：{cardName} [{string.Join(",", oldDisp)}] → [{string.Join(",", curDisp)}]");
        }

        // ---- E. 拓扑漂移：坐标 / 分辨率 / 主屏 ----
        var prevScr = prev.ScreenNumbers.ToDictionary(s => s.DeviceName, s => s, StringComparer.OrdinalIgnoreCase);
        foreach (ScreenNumbering cur in now.ScreenNumbers)
        {
            if (!prevScr.TryGetValue(cur.DeviceName, out ScreenNumbering? old)) continue;
            if (old.Width != cur.Width || old.Height != cur.Height)
                diff.DriftReasons.Add($"分辨率变化：{cur.DeviceName} {old.Width}x{old.Height} → {cur.Width}x{cur.Height}");
            if (old.X != cur.X || old.Y != cur.Y)
                diff.DriftReasons.Add($"坐标变化：{cur.DeviceName} ({old.X},{old.Y}) → ({cur.X},{cur.Y})");
            if (old.IsPrimary != cur.IsPrimary)
                diff.DriftReasons.Add($"主屏变化：{cur.DeviceName} {(old.IsPrimary ? "是" : "否")} → {(cur.IsPrimary ? "是" : "否")}");
        }

        // ---- F. 虚拟适配器（只记录，绝不参与结构判定）----
        // 用户可能同时装好几个虚拟屏驱动（本机 VDD + Zako 就是两个），数量天天变，
        // 但它们是 ROOT\ 设备，跟"换了张显卡"完全不是一回事。
        var prevVirt = prev.VirtualAdapters.Select(v => v.IdentityKey).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var nowVirt = now.VirtualAdapters.Select(v => v.IdentityKey).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        if (prevVirt.Count != nowVirt.Count)
        {
            diff.DriftReasons.Add($"虚拟适配器数量变化：{prevVirt.Count} → {nowVirt.Count}（不算换卡）");
        }
        else if (!prevVirt.SequenceEqual(nowVirt, StringComparer.OrdinalIgnoreCase))
        {
            string names = string.Join("、", now.VirtualAdapters.Select(v => v.Name));
            diff.DriftReasons.Add($"虚拟适配器变了：现在是 {names}（不算换卡）");
        }

        // ---- 定级 ----
        if (diff.StructuralReasons.Count > 0)
        {
            diff.Delta = EnvDelta.Structural;
            diff.Human = $"硬件结构变了（{diff.StructuralReasons.Count} 处），必须重新求解路线：" +
                         string.Join("；", diff.StructuralReasons);
        }
        else if (diff.DriftReasons.Count > 0 || diff.DriverChanged)
        {
            diff.Delta = EnvDelta.Drifted;
            diff.Human = $"同一批硬件，但编号/驱动/拓扑变了（{diff.DriftReasons.Count} 处），静默重算即可：" +
                         string.Join("；", diff.DriftReasons);
        }
        else
        {
            diff.Delta = EnvDelta.Same;
            diff.Human = "环境与上次一致，可复用上次求出的路线。";
        }

        return diff;
    }

    // ------------------------------------------------------------------ 持久化

    /// <summary>读旧指纹。读不到 / 解析失败返回 null（调用方按 Unknown 处理）。</summary>
    public static EnvSnapshot? Load() => WbhState.ReadJson<EnvSnapshot>(FileName);

    public static void Save(EnvSnapshot snap) => WbhState.WriteJson(FileName, snap);

    /// <summary>删掉指纹，强制下次按全新环境求解。</summary>
    public static void Forget() => WbhState.Remove(FileName);

    /// <summary>
    /// 一步到位：采集 → 读旧 → 比对 → 存新。
    /// 注意顺序：**先比对再覆盖**，否则永远比出 Same。
    /// </summary>
    public static (EnvSnapshot Now, EnvDiff Diff) Check()
    {
        EnvSnapshot? prev = Load();
        EnvSnapshot now = Capture();
        EnvDiff diff = Compare(prev, now);
        try { Save(now); }
        catch (Exception ex) { now.Warnings.Add("指纹落盘失败：" + ex.Message); }
        return (now, diff);
    }

    // ------------------------------------------------------------------ 报告

    /// <summary>纯文本报告，供 CLI / 日志直接打印。身份与编号分区展示，避免看混。</summary>
    public static string Report(EnvSnapshot s)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"=== 环境指纹（{s.TakenAt}｜机器 {s.MachineName}）===");

        sb.AppendLine($"-- 身份：物理卡 {s.Cards.Count} 张 --");
        foreach (CardIdentity c in s.Cards)
        {
            sb.AppendLine($"   {c.Name}");
            sb.AppendLine($"     PCI   = {c.PciKey} @ {c.PciLocation}");
            sb.AppendLine($"     驱动  = {ShowVer(c.DriverVersion)}");
        }

        if (s.VirtualAdapters.Count > 0)
        {
            sb.AppendLine($"-- 身份：虚拟适配器 {s.VirtualAdapters.Count} 个（不参与换卡判定）--");
            foreach (CardIdentity c in s.VirtualAdapters)
                sb.AppendLine($"   {c.Name}｜{c.InstanceId}");
        }

        sb.AppendLine("-- 编号：本次有效，下次必须重取 --");
        // 物理卡排在前面，虚拟适配器垫后，避免读者把"借用真卡名"的虚拟适配器当成真卡。
        var ordered = s.Cards.Concat(s.VirtualAdapters).ToList();
        foreach (CardIdentity card in ordered)
        {
            if (!s.Numbers.TryGetValue(card.IdentityKey, out AdapterNumbering? n)) continue;
            sb.AppendLine($"   {card.Name}{(card.IsPhysical ? "" : "（虚拟）")}");
            sb.AppendLine($"     class = {Show(n.ClassKey)}｜屏 = {(n.DisplayNames.Count == 0 ? "（无输出）" : string.Join(",", n.DisplayNames))}");
            sb.AppendLine($"     ICD   = {Short(n.IcdPath)}（存在={n.IcdExists}）");
        }

        sb.AppendLine($"-- 屏：{s.ScreenNumbers.Count} 块 --");
        for (int i = 0; i < s.ScreenNumbers.Count; i++)
        {
            ScreenNumbering n = s.ScreenNumbers[i];
            string id = i < s.Monitors.Count ? s.Monitors[i].IdentityKey : "?";
            string nm = i < s.Monitors.Count && !string.IsNullOrWhiteSpace(s.Monitors[i].Name)
                ? s.Monitors[i].Name : "?";
            sb.AppendLine($"   {n.DeviceName}｜{id}（{nm}）｜{n.Width}x{n.Height}@{(int)n.Refresh}" +
                          $"｜({n.X},{n.Y}){(n.IsPrimary ? "｜★主屏" : "")}");
        }

        if (s.Warnings.Count > 0)
        {
            sb.AppendLine("-- 采集警告 --");
            foreach (string w in s.Warnings) sb.AppendLine("   ! " + w);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>差异的纯文本说明。</summary>
    public static string Report(EnvDiff d)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"环境比对：{DeltaName(d.Delta)}");
        sb.AppendLine("  " + d.Human);
        foreach (string r in d.StructuralReasons) sb.AppendLine("   [结构] " + r);
        foreach (string r in d.DriftReasons) sb.AppendLine("   [漂移] " + r);
        if (d.NeedsReResolve) sb.AppendLine("  → 需要重新求解（不要复用上次的编号）");
        if (d.NeedsUserAttention) sb.AppendLine("  → 需要告知用户：硬件变了，路线可能要换");
        return sb.ToString().TrimEnd();
    }

    public static string DeltaName(EnvDelta d) => d switch
    {
        EnvDelta.Same => "一致",
        EnvDelta.Drifted => "漂移（编号变了，卡没变）",
        EnvDelta.Structural => "结构变化（换卡/换屏）",
        _ => "未知（首次运行或换了机器）",
    };

    // ------------------------------------------------------------------ 内部工具

    /// <summary>
    /// 「PCI 键 → class 子键名」两级映射。**不把 000N 当身份**，只取当前这一瞬间的对应关系。
    ///
    /// 为什么需要两级（2026-12-10 真机踩到）：
    ///   适配器的 MatchingDeviceId 有时**不带 SUBSYS 段**（本机 AMD 是
    ///   `PCI\VEN_1002&amp;DEV_6FDF&amp;REV_EF`），而设备实例 ID 里**带**
    ///   （`...DEV_6FDF&amp;SUBSYS_0B311002&amp;REV_EF\...`）。只按精确键查，AMD 会查不到 → class 键空
    ///   → ICD 显示"无" → 上层以为这张卡没有 OpenGL 驱动。所以精确命中失败时必须回落到 VEN+DEV。
    /// </summary>
    private sealed class ClassKeyMap
    {
        public Dictionary<string, string> Exact { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Coarse { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static string LookupClassKey(ClassKeyMap map, string pciKey)
    {
        if (string.IsNullOrEmpty(pciKey)) return "";
        if (map.Exact.TryGetValue(pciKey, out string? exact) && !string.IsNullOrEmpty(exact)) return exact;
        if (map.Coarse.TryGetValue(CoarseKey(pciKey), out string? coarse) && !string.IsNullOrEmpty(coarse)) return coarse;
        return "";
    }

    /// <summary>去掉 SUBSYS 段，只留 VEN+DEV。用于"同一颗芯片"级别的回落匹配。</summary>
    private static string CoarseKey(string? pciKey)
    {
        if (string.IsNullOrEmpty(pciKey)) return "";
        int i = pciKey.IndexOf("&SUBSYS_", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? pciKey[..i] : pciKey;
    }

    /// <summary>
    /// 权威链路：设备实例 ID → class 子键名。
    ///
    /// 原理：PnP 在 `HKLM\SYSTEM\CurrentControlSet\Enum\&lt;实例ID&gt;` 下存了 `Driver` 值，
    /// 形如 `{4d36e968-e325-11ce-bfc1-08002be10318}\0003`，**这就是这台设备此刻真实挂着的
    /// class 子键**，由内核在安装/重装驱动时写入，不依赖任何猜测。
    ///
    /// 为什么必须用它（2026-12-10 真机踩到两次）：
    ///   ① AMD 的 MatchingDeviceId 不带 SUBSYS 段，按 PCI 键精确查会落空；
    ///   ② ROOT\DISPLAY\0001 这种虚拟适配器**根本没有 PCI 键**，按 PCI 匹配必然查不到，
    ///      于是 VDD / Zako 的 class 键显示"（无）"——它们其实有 0004 / 0005。
    /// 实例 ID 是身份的一部分，所以这条链路对物理卡和虚拟卡一视同仁。
    /// </summary>
    private static string ReadClassKeyByInstance(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return "";
        try
        {
            using RegistryKey? k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + instanceId);
            string driver = k?.GetValue("Driver") as string ?? "";
            if (string.IsNullOrEmpty(driver)) return "";

            int i = driver.LastIndexOf('\\');
            if (i <= 0 || i >= driver.Length - 1) return "";

            string guid = driver[..i].Trim().TrimStart('{').TrimEnd('}');
            string sub = driver[(i + 1)..];
            // 只认显示类；若设备被归到别的类（极罕见），宁可留空也不乱填
            if (!string.Equals(guid, DisplayClassGuid, StringComparison.OrdinalIgnoreCase)) return "";
            if (sub.Length != 4 || !sub.All(char.IsAsciiDigit)) return "";
            return sub;
        }
        catch
        {
            return "";
        }
    }

    private static ClassKeyMap ReadClassKeyMap(EnvSnapshot snap)
    {
        var map = new ClassKeyMap();
        try
        {
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(DisplayClassPath);
            if (root is null)
            {
                snap.Warnings.Add("打不开显示类注册表键（权限不足？）");
                return map;
            }

            foreach (string sub in root.GetSubKeyNames())
            {
                if (!sub.All(char.IsAsciiDigit)) continue;
                using RegistryKey? k = root.OpenSubKey(sub);
                if (k is null) continue;

                string desc = k.GetValue("DriverDesc") as string ?? "";
                if (string.IsNullOrEmpty(desc)) continue;

                // 用 MatchingDeviceId（PCI\VEN_x&DEV_y[&SUBSYS_z]）归一化成和 HardwareKey 同格式
                string mid = k.GetValue("MatchingDeviceId") as string ?? "";
                string key = HardwareScan.HardwareKey(mid);
                if (string.IsNullOrEmpty(key)) continue;

                if (!map.Exact.ContainsKey(key)) map.Exact[key] = sub;
                string coarse = CoarseKey(key);
                if (!map.Coarse.ContainsKey(coarse)) map.Coarse[coarse] = sub;
            }
        }
        catch (Exception ex)
        {
            snap.Warnings.Add("读显示类注册表失败：" + ex.Message);
        }
        return map;
    }

    /// <summary>
    /// 读一块适配器的 ICD。优先级与 opengl32 一致：OpenGLVendorName &gt; OpenGLDriverName &gt; _OpenGLDriverName。
    /// OpenGLVendorName 是 REG_MULTI_SZ（两条重复路径），必须按数组取**第一条存在的**，不能拼字符串。
    /// </summary>
    private static void ReadIcd(string classKey, AdapterNumbering num)
    {
        try
        {
            using RegistryKey? k = Registry.LocalMachine.OpenSubKey(DisplayClassPath + "\\" + classKey);
            if (k is null) return;

            num.IcdPath = FirstExisting(k, "OpenGLVendorName", "OpenGLDriverName", "_OpenGLDriverName");
            num.IcdPathWow = FirstExisting(k, "OpenGLVendorNameWoW", "OpenGLDriverNameWow", "_OpenGLDriverNameWow");
            num.IcdExists = !string.IsNullOrEmpty(num.IcdPath) && File.Exists(num.IcdPath);
        }
        catch (Exception ex)
        {
            num.IcdPath = "";
            num.IcdExists = false;
            _ = ex;   // 单块卡读失败不影响整体；Report 里 IcdPath 为空即可看出
        }
    }

    private static string FirstExisting(RegistryKey k, params string[] names)
    {
        foreach (string n in names)
        {
            object? v = k.GetValue(n);
            if (v is null) continue;

            if (v is string[] arr)
            {
                foreach (string s in arr)
                    if (!string.IsNullOrWhiteSpace(s) && File.Exists(s)) return s;
                // 都不存在也把第一条带回去，让上层能显示"路径失效"而不是"没有 ICD"
                if (arr.Length > 0 && !string.IsNullOrWhiteSpace(arr[0])) return arr[0];
                continue;
            }

            string one = v as string ?? "";
            if (!string.IsNullOrWhiteSpace(one)) return one;
        }
        return "";
    }

    /// <summary>
    /// 只读查询某适配器实例的 OpenGL ICD（2026-12-11 主页环境检测用）。
    /// 完全复用本类已有的槽位映射（ReadClassKeyByInstance）与 ICD 读取（ReadIcd），
    /// 不另造注册表读取逻辑——保证主页、检测中心、启动流程看到的 ICD 是同一份真相。
    /// 返回 (class槽位, ICD路径, 文件是否存在)；读不到时返回空串/false，不抛异常。
    /// </summary>
    public static (string ClassKey, string IcdPath, bool IcdExists) ReadIcdForInstance(string instanceId)
    {
        string classKey = ReadClassKeyByInstance(instanceId);
        if (string.IsNullOrEmpty(classKey)) return ("", "", false);
        var num = new AdapterNumbering { ClassKey = classKey };
        ReadIcd(classKey, num);
        return (classKey, num.IcdPath, num.IcdExists);
    }

    /// <summary>实例 ID 最后一段 = PCI 位置（4&amp;2b8f9c0&amp;0&amp;0008）。换插槽才变，重装驱动不变。</summary>
    private static string PciLocationOf(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return "";
        int i = instanceId.LastIndexOf('\\');
        return i >= 0 && i < instanceId.Length - 1 ? instanceId[(i + 1)..] : "";
    }

    /// <summary>物理卡 = 实例 ID 以 PCI\ 开头。ROOT\ / SWD\ / INDIRECTDSP\ 都是虚拟或间接设备。</summary>
    private static bool IsPhysicalInstance(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return false;
        return instanceId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 显示器身份 + 显示器名。
    ///   身份 = EnumDisplayDevices(屏, 0).DeviceID 去掉尾部序号段：MONITOR\GSM5B08\{guid}\0001 → MONITOR\GSM5B08
    ///   名字 = 同一结构的 DeviceString（"Generic PnP Monitor" / 显示器型号）。
    /// 注意：**不能**拿 ScreenInfo.DeviceString 当显示器名，那是**适配器**的串（会得到
    /// "AMD Radeon RX 580 2048SP"），2026-12-10 真机报告里就是这样显示错的。
    /// </summary>
    private static void MonitorInfoOf(string deviceName, EnvSnapshot snap, out string key, out string name)
    {
        key = "";
        name = "";
        try
        {
            var dd = new NativeHardware.DISPLAY_DEVICEW
            {
                cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeHardware.DISPLAY_DEVICEW>(),
            };
            if (!NativeHardware.EnumDisplayDevices(deviceName, 0, ref dd, 0)) return;

            name = dd.DeviceString ?? "";
            string id = dd.DeviceID ?? "";
            if (string.IsNullOrEmpty(id)) return;

            string[] parts = id.Split('\\');
            key = parts.Length >= 2 ? parts[0] + "\\" + parts[1] : id;
        }
        catch (Exception ex)
        {
            snap.Warnings.Add($"读显示器 ID 失败（{deviceName}）：{ex.Message}");
        }
    }

    private static string Show(string? s) => string.IsNullOrEmpty(s) ? "（无）" : s;
    private static string ShowVer(string? s) => string.IsNullOrEmpty(s) ? "（未知）" : s;

    /// <summary>路径只留最后两段，避免报告被长路径撑爆。</summary>
    private static string Short(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "（无）";
        string[] p = path.Split('\\');
        return p.Length <= 2 ? path : "...\\" + string.Join("\\", p[^2..]);
    }
}
