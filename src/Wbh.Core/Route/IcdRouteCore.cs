using Wbh.Core.Detect;

namespace Wbh.Core.Route;

// =====================================================================================
// IcdRouteCore —— 把"环境指纹"翻译成"这一次该怎么改 OpenGL 路由"
//
// 本文件当前只实现 Plan()：**纯计算，不读注册表、不写注册表、不碰设备、不启停任何东西。**
// 之所以先只做 Plan：改注册表是有代价的（写错 ValueKind 会让整机 OpenGL 报 error 126），
// 而决策逻辑可以在任何环境下离线穷举。决策全对了，再去实现 Apply。
//
// ---------------------------------------------------------------------------
// 核心思想：**绝不硬编码任何 dll 名、任何厂商名、任何 DriverStore hash。**
//
// 我们做的事只有一件：
//   把「计算卡（达芬奇要用的那块 GPU）」自己注册表里现成的 OpenGLVendorName 值，
//   原样搬到「亮机卡（当前挂着桌面的那块）」的同名槽位里。
//
// 为什么这样就通用（用户 2026-12-10 提的问题："每个人 dll 都不一样怎么办"）：
//   - 值来自驱动自己安装时写的注册表，天然带对当前驱动版本的 DriverStore hash；
//   - 天然对应当前架构（64 位进程读 OpenGLVendorName，32 位读 OpenGLVendorNameWoW）；
//   - 我们不需要认识 nvoglv64.dll / atio6axx.dll / Intel 的 ig*.dll，也不需要知道是谁家的卡。
//   → 换厂商、魔改卡、刷 BIOS 卡、Intel 核显 + NVIDIA 计算卡，全部走同一套逻辑。
//
// 反过来，一旦代码里出现 "nvoglv64" 这种字面量，就意味着只支持 NVIDIA，且升级驱动后
// hash 段一变就失效。这是本文件最需要守住的底线。
// ---------------------------------------------------------------------------
//
// 为什么 GL 落在哪块卡由"亮机卡槽位"决定（2026-12-10 实测根因）：
//   达芬奇要求 OpenGL 上下文与 CUDA 上下文在同一块 GPU 上。它把计算卡标成
//   "Main Display GPU"，于是要求 GL 必须落在那块卡上。而 opengl32 读的是**适配器级**
//   OpenGLVendorName——也就是"这块卡用哪个 ICD"。默认亮机卡指向自己的 ICD（AMD 的），
//   GL 就落在亮机卡上 → 不同卡 → interop 失败 → FULL。
//   把亮机卡槽位指向计算卡的 ICD，GL 就落到计算卡上，与窗口 DC 属于谁无关。
// =====================================================================================

/// <summary>这一次该走哪条路。</summary>
public enum RouteKind
{
    /// <summary>信息不足，无法判断（缺卡、缺屏、多块候选卡分不清）。</summary>
    Unknown = 0,
    /// <summary>不需要改：GL 与计算卡天生同卡（屏就在计算卡上，或只有一块卡）。</summary>
    NoChange = 1,
    /// <summary>改亮机卡的 ICD 指向计算卡（A+ 主路线，2026-12-10 18:08 端到端实测通过）。</summary>
    IcdSwap = 2,
    /// <summary>需要虚拟屏路线（Zako / MTT）。本类不自动执行，只给出"需要它"的结论。</summary>
    ManualVirtual = 3,
    /// <summary>这条路走不通（目标卡没有 OpenGL ICD / 目标槽位找不到 / 屏数为 0）。</summary>
    Blocked = 4,
}

/// <summary>一次路线求解的结果。**只描述"该怎么改"，不含任何执行动作。**</summary>
public sealed class RoutePlan
{
    public RouteKind Kind { get; set; } = RouteKind.Unknown;

    /// <summary>一句话结论，可直接显示给用户。</summary>
    public string Headline { get; set; } = "";

    /// <summary>提供 GL 的卡 = 达芬奇要用的那块（CUDA 卡 / 计算卡）。</summary>
    public CardIdentity? GlHost { get; set; }

    /// <summary>当前挂着桌面的卡 = 被改槽位的那块（亮机卡）。</summary>
    public CardIdentity? DisplayOwner { get; set; }

    /// <summary>要写进目标槽位的 ICD 完整路径。来源见 <see cref="IcdFrom"/>。</summary>
    public string IcdPath { get; set; } = "";

    /// <summary>对应的 32 位 ICD（WoW 槽位）。可能为空——空了就不写，免得打坏 32 位应用。</summary>
    public string IcdPathWow { get; set; } = "";

    /// <summary>ICD 值从哪来：adapter=计算卡自己注册的 / same-vendor=同厂商另一块卡 / none=没有。</summary>
    public string IcdFrom { get; set; } = "none";

    /// <summary>要改的 class 子键（000N）。**只在本次运行内有效，绝不落盘当身份。**</summary>
    public string TargetClassKey { get; set; } = "";

    /// <summary>目标槽位当前的 OpenGLVendorName 值（备份用；可能是 MultiString 的第一条）。</summary>
    public string CurrentValue { get; set; } = "";

    /// <summary>目标槽位当前值的注册表类型（MultiString / String / 空）。备份必须记它。</summary>
    public string CurrentValueKind { get; set; } = "";

    /// <summary>目标槽位是否已经指向目标值（指向了就不用再写，但仍要复验）。</summary>
    public bool AlreadyApplied { get; set; }

    public int PhysicalScreenCount { get; set; }

    /// <summary>人类可读的执行步骤（Plan 阶段只是"打算这么做"）。</summary>
    public List<string> Steps { get; set; } = new();

    /// <summary>走不通的原因。非空即不可行。</summary>
    public List<string> Blockers { get; set; } = new();

    /// <summary>值得注意但不致命的事（例如：有虚拟屏驱动、屏在虚拟卡上）。</summary>
    public List<string> Notes { get; set; } = new();

    /// <summary>可行 = 不需要改 或 可以安全地改。</summary>
    public bool Feasible => Kind is RouteKind.NoChange or RouteKind.IcdSwap;

    /// <summary>
    /// 方案指纹：身份 + 目标 ICD 路径 + 屏数。
    /// 驱动升级会改 ICD 路径 → 指纹变 → 上次的"已验证通过"不能复用，必须重跑 Gate。
    /// </summary>
    public string PlanKey =>
        (GlHost?.IdentityKey ?? "-") + "||" +
        (DisplayOwner?.IdentityKey ?? "-") + "||" +
        IcdPath + "||" + PhysicalScreenCount;

    public string Report()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"路线：{KindName(Kind)}｜{(Feasible ? "可行" : "不可行")}");
        sb.AppendLine($"  {Headline}");

        if (GlHost is not null)
            sb.AppendLine($"  GL 提供方（计算卡）= {GlHost.Name}｜{GlHost.PciKey} @ {GlHost.PciLocation}");
        if (DisplayOwner is not null)
            sb.AppendLine($"  被改槽位（亮机卡）= {DisplayOwner.Name}｜class {Show(TargetClassKey)}");
        if (!string.IsNullOrEmpty(IcdPath))
            sb.AppendLine($"  目标 ICD = {Short(IcdPath)}（来源：{IcdFromName(IcdFrom)}）");
        if (AlreadyApplied)
            sb.AppendLine($"  当前已指向目标值（无需再写，但仍需新进程复验）");

        if (Steps.Count > 0)
        {
            sb.AppendLine("  步骤：");
            for (int i = 0; i < Steps.Count; i++) sb.AppendLine($"   {i + 1}. {Steps[i]}");
        }
        foreach (string b in Blockers) sb.AppendLine("  ⛔ " + b);
        foreach (string n in Notes) sb.AppendLine("  · " + n);
        return sb.ToString().TrimEnd();
    }

    public static string KindName(RouteKind k) => k switch
    {
        RouteKind.NoChange => "无需改 ICD",
        RouteKind.IcdSwap => "改亮机卡 ICD → 计算卡",
        RouteKind.ManualVirtual => "需要虚拟屏路线",
        RouteKind.Blocked => "不可行",
        _ => "信息不足",
    };

    private static string IcdFromName(string s) => s switch
    {
        "adapter" => "计算卡自己注册的值",
        "same-vendor" => "同厂商另一块卡的值",
        _ => "无",
    };

    private static string Show(string? s) => string.IsNullOrEmpty(s) ? "（无）" : s;

    private static string Short(string? p)
    {
        if (string.IsNullOrEmpty(p)) return "（无）";
        string[] parts = p.Split('\\');
        return parts.Length <= 2 ? p : "...\\" + string.Join("\\", parts[^2..]);
    }
}

/// <summary>路线求解。全部是纯函数：输入一份指纹快照，输出一份方案。</summary>
public static class IcdRouteCore
{
    /// <summary>
    /// 求解路线。**只读入参，不碰系统。**
    /// 调用方先用 EnvFingerprint.Check() 拿到快照，再交给这里。
    /// </summary>
    public static RoutePlan Plan(EnvSnapshot snap)
    {
        var plan = new RoutePlan { PhysicalScreenCount = snap.ScreenNumbers.Count };

        // ---------------- 0. 前置：有没有卡、有没有屏 ----------------
        if (snap.Cards.Count == 0)
        {
            plan.Kind = RouteKind.Blocked;
            plan.Headline = "没有枚举到任何物理显示适配器，无法求解。";
            plan.Blockers.Add("物理卡列表为空（SetupAPI 返回空）");
            return plan;
        }

        if (snap.ScreenNumbers.Count == 0)
        {
            // 没有在线屏时改 ICD 毫无意义，而且用户看不见任何东西，出问题只能重启。
            plan.Kind = RouteKind.Blocked;
            plan.Headline = "当前没有任何在线屏。此时改 ICD 无法验证，出问题也看不见，必须重启。";
            plan.Blockers.Add("在线屏数量 = 0（GDI 返回空）");
            return plan;
        }

        // ---------------- 1. 按"名下有没有屏"把物理卡分成两类 ----------------
        var withScreens = new List<CardIdentity>();
        var withoutScreens = new List<CardIdentity>();
        foreach (CardIdentity c in snap.Cards)
        {
            int n = ScreenCountOf(snap, c);
            if (n > 0) withScreens.Add(c); else withoutScreens.Add(c);
        }

        // 屏全挂在虚拟适配器上（VDD / Zako 独占桌面）→ 物理卡一块都没接屏
        // 注意区分两种"没屏"：
        //   ① 屏确实被虚拟适配器占着 → 这是 Zako/MTT 场景，结论是"需要虚拟屏路线"；
        //   ② 屏存在但归属识别失败（Numbers 里谁都不认领）→ 只能说"信息不足"，
        //     绝不能断言需要虚拟屏，否则会把用户推去走一条根本不需要的重路线。
        if (withScreens.Count == 0)
        {
            bool ownedByVirtual = snap.VirtualAdapters.Any(v => ScreenCountOf(snap, v) > 0);
            if (ownedByVirtual)
            {
                plan.Kind = RouteKind.ManualVirtual;
                plan.Headline = "在线屏没有挂在任何物理卡上（被虚拟屏驱动独占），需要虚拟屏路线。";
                plan.Notes.Add("这是 Zako / MTT 路线的场景，本类不自动执行。");
                foreach (CardIdentity c in snap.Cards)
                    plan.Notes.Add($"物理卡：{c.Name}（名下屏数 0）");
                return plan;
            }

            // 2026-12-10 20:44 实测：串流占住虚拟屏时，屏存在但没有任何适配器认领，
            // 上面的"屏归属"判据必然失效，而且是稳态——重试 3 次也一样（20:44:17 日志）。
            // 但 ICD 前置根本不需要"屏归属"：它只要知道 计算卡(NVIDIA) 和 亮机卡(非NVIDIA)。
            // 卡的厂商是 PCI 配置空间的硬件属性(VEN_10DE)，串流改不了它 —— 这是实时检测，
            // 不依赖任何历史指纹。仅当【恰好一块 NVIDIA + 一块非 NVIDIA】这种无歧义形状才敢判；
            // 多块 NVIDIA 或同厂商都仍拒绝（猜错卡 = FULL）。
            CardIdentity? nvidiaCard = null, otherCard = null;
            bool ambiguous = false;
            foreach (CardIdentity c in snap.Cards)
            {
                if (VendorOf(c.PciKey) == "VEN_10DE")
                {
                    if (nvidiaCard is not null) { ambiguous = true; break; }
                    nvidiaCard = c;
                }
                else
                {
                    if (otherCard is not null) { ambiguous = true; break; }
                    otherCard = c;
                }
            }
            if (!ambiguous && nvidiaCard is not null && otherCard is not null)
            {
                plan.Notes.Add("屏归属不明，但卡的厂商身份明确（实时检测 PCI VEN，不依赖历史指纹）：");
                plan.Notes.Add($"  GL 提供方（计算卡）= {nvidiaCard.Name}（VEN_10DE）");
                plan.Notes.Add($"  被改槽位（亮机卡）= {otherCard.Name}（非 NVIDIA）");
                plan.Notes.Add("串流独占虚拟屏时屏归属读不到，故按硬件身份判定（卡身份不随串流改变）。");
                // 落到公用的"步骤4之后"逻辑（找 ICD + 找 class 键 + 组装结论）。
                return FinishPlan(snap, plan, nvidiaCard, otherCard);
            }

            plan.Kind = RouteKind.Unknown;
            plan.Headline = $"有 {snap.ScreenNumbers.Count} 块在线屏，但没有一块能归到物理卡名下（归属识别失败）。";
            plan.Blockers.Add("屏归属不明：不能确定哪块卡挂着桌面，此时改 ICD 可能改错槽位");
            if (ambiguous)
                plan.Blockers.Add("且卡厂商不唯一（多块 NVIDIA 或同厂商），无法从硬件身份可靠推断角色");
            foreach (CardIdentity c in snap.Cards)
                plan.Notes.Add($"物理卡：{c.Name}｜名下屏数 {ScreenCountOf(snap, c)}");
            return plan;
        }

        // ---------------- 2. 选 GL 提供方（计算卡） ----------------
        CardIdentity glHost;
        if (withoutScreens.Count == 1)
        {
            glHost = withoutScreens[0];
        }
        else if (withoutScreens.Count == 0)
        {
            // 所有物理卡都接了屏。单卡 = GL 与 CUDA 天生同卡，不用改。
            if (snap.Cards.Count == 1)
            {
                plan.Kind = RouteKind.NoChange;
                plan.GlHost = snap.Cards[0];
                plan.DisplayOwner = snap.Cards[0];
                plan.Headline = "只有一块物理卡，GL 与计算任务天生在同一块卡上，不需要改 ICD。";
                plan.Steps.Add("直接启动达芬奇；仍建议跑一次 GL 探测确认落点。");
                return plan;
            }

            // 多块卡都接屏：谁跑 CUDA 无法从硬件推断，硬猜会挑错卡 → 挑错就等于 FULL。
            plan.Kind = RouteKind.Unknown;
            plan.Headline = $"有 {snap.Cards.Count} 块物理卡都接着屏，无法判断哪块是达芬奇要用的计算卡。";
            plan.Blockers.Add("需要用户指定计算卡（否则可能把 GL 引到错误的卡上）");
            foreach (CardIdentity c in snap.Cards)
                plan.Notes.Add($"候选：{c.Name}｜{c.PciKey}｜名下屏 {ScreenCountOf(snap, c)} 块");
            return plan;
        }
        else
        {
            // 多块不带屏的卡：同样不能猜。
            plan.Kind = RouteKind.Unknown;
            plan.Headline = $"有 {withoutScreens.Count} 块物理卡都不接屏，无法判断哪块跑达芬奇。";
            plan.Blockers.Add("需要用户指定计算卡");
            foreach (CardIdentity c in withoutScreens)
                plan.Notes.Add($"候选：{c.Name}｜{c.PciKey} @ {c.PciLocation}");
            return plan;
        }

        plan.GlHost = glHost;

        // ---------------- 3. 选被改的槽位（亮机卡 = 挂着主屏的那块） ----------------
        CardIdentity owner = PickDisplayOwner(snap, withScreens);
        plan.DisplayOwner = owner;

        // 计算卡自己就在挂屏（屏接在计算卡上）→ GL 天然同卡，不用改
        if (string.Equals(owner.IdentityKey, glHost.IdentityKey, StringComparison.OrdinalIgnoreCase))
        {
            plan.Kind = RouteKind.NoChange;
            plan.Headline = "屏就接在计算卡上，GL 天然落在同一块卡，不需要改 ICD。";
            plan.Steps.Add("直接启动达芬奇；仍建议跑一次 GL 探测确认落点。");
            return plan;
        }

        return FinishPlan(snap, plan, glHost, owner);
    }

    /// <summary>
    /// Plan 的公共后半段：已知 glHost（计算卡）与 owner（亮机卡）后，
    /// 找 ICD 值 → 找 class 键 → 组装结论。正常路径与"串流兜底"路径共用这一份实现。
    /// </summary>
    private static RoutePlan FinishPlan(EnvSnapshot snap, RoutePlan plan,
                                        CardIdentity glHost, CardIdentity owner)
    {
        plan.GlHost = glHost;
        plan.DisplayOwner = owner;

        // ---------------- 4. 找目标 ICD 值（绝不猜文件名） ----------------
        AdapterNumbering? hostNum = Lookup(snap, glHost);
        string icd = hostNum?.IcdPath ?? "";
        string from = "adapter";

        if (string.IsNullOrEmpty(icd))
        {
            // 兜底 1：同厂商另一块卡已经注册过 ICD（同一套驱动包，ICD 同族）
            CardIdentity? sibling = snap.Cards.FirstOrDefault(c =>
                !string.Equals(c.IdentityKey, glHost.IdentityKey, StringComparison.OrdinalIgnoreCase) &&
                VendorOf(c.PciKey) == VendorOf(glHost.PciKey) &&
                !string.IsNullOrEmpty(Lookup(snap, c)?.IcdPath));

            if (sibling is not null)
            {
                icd = Lookup(snap, sibling)!.IcdPath;
                from = "same-vendor";
                plan.Notes.Add($"计算卡自己没注册 OpenGL ICD，借用同厂商 {sibling.Name} 的值。");
            }
            else
            {
                from = "none";
            }
        }

        plan.IcdPath = icd;
        plan.IcdFrom = from;
        plan.IcdPathWow = hostNum?.IcdPathWow ?? "";

        if (string.IsNullOrEmpty(icd))
        {
            plan.Kind = RouteKind.Blocked;
            plan.Headline = $"{glHost.Name} 没有可用的 OpenGL ICD（可能是 TCC / 无头驱动）。";
            plan.Blockers.Add("目标卡注册表里没有 OpenGLVendorName，同厂商其他卡也没有");
            plan.Notes.Add("后续兜底：从该卡 InfPath 反查 DriverStore 目录，扫 *ogl*.dll / *icd*.dll 并逐个 LoadLibrary 验证。");
            return plan;
        }

        if (!(hostNum?.IcdExists ?? true))
        {
            plan.Kind = RouteKind.Blocked;
            plan.Headline = "目标 ICD 路径在磁盘上不存在（驱动升级后 hash 段变了）。";
            plan.Blockers.Add($"ICD 文件不存在：{icd}");
            return plan;
        }

        // ---------------- 5. 找被改的槽位编号 ----------------
        AdapterNumbering? ownerNum = Lookup(snap, owner);
        if (ownerNum is null || string.IsNullOrEmpty(ownerNum.ClassKey))
        {
            plan.Kind = RouteKind.Blocked;
            plan.Headline = $"找不到 {owner.Name} 的 class 子键，无法定位要写的注册表位置。";
            plan.Blockers.Add("目标适配器 class 键为空（Enum\\<实例ID>\\Driver 链路失败）");
            return plan;
        }

        plan.TargetClassKey = ownerNum.ClassKey;
        plan.CurrentValue = ownerNum.IcdPath;
        plan.CurrentValueKind = "";   // 由 Apply 阶段现场读，Plan 阶段不碰注册表
        plan.AlreadyApplied = string.Equals(ownerNum.IcdPath, icd, StringComparison.OrdinalIgnoreCase);

        // ---------------- 6. 组装结论 ----------------
        plan.Kind = RouteKind.IcdSwap;
        plan.Headline = $"把 {owner.Name}（class {ownerNum.ClassKey}）的 OpenGL ICD 指向 {glHost.Name}。";
        plan.Steps.Add($"备份 {owner.Name} 的 OpenGLVendorName（**必须记 ValueKind**）");
        plan.Steps.Add($"写前校验：目标 dll 存在 + LoadLibrary 能过 + 目标适配器 Flags/Ver 就位");
        plan.Steps.Add($"写 {owner.Name}（class {ownerNum.ClassKey}）的 OpenGLVendorName = 计算卡的值（REG_MULTI_SZ）");
        plan.Steps.Add("起独立进程 GlProbe.exe 复验 GL_RENDERER（同进程测等于没测）");
        plan.Steps.Add("GL 落点正确才允许启动达芬奇；退出达芬奇后还原 ICD");

        if (plan.AlreadyApplied)
            plan.Notes.Add("目标槽位当前已指向该 ICD：可能是上次没还原，或本来就配置过。");

        // 虚拟屏驱动存在不影响路线，但要让用户知道
        if (snap.VirtualAdapters.Count > 0)
            plan.Notes.Add($"环境里有 {snap.VirtualAdapters.Count} 个虚拟适配器（{string.Join("、", snap.VirtualAdapters.Select(v => v.Name))}），本路线不使用它们。");

        return plan;
    }

    /// <summary>
    /// 带重试的求解：串流会话建立 / 虚拟屏切换的**过渡态**里，屏归属会短暂读不到
    /// （GDI 枚举得到屏，但没有任何适配器认领），此时 Plan 判 Unknown。
    /// 20:08 与 20:09 前两次点击正是这种状态，20:09:39 第三次同样环境下就成功了。
    ///
    /// 只对 Unknown 重试——这是唯一"信息暂时不足、等一下可能有解"的状态：
    ///   · Blocked（真没卡 / 真没屏 / ICD 文件没了）→ 重试只会浪费时间；
    ///   · ManualVirtual（屏确实挂在虚拟卡上）→ 是明确结论，重试不会变；
    ///   · IcdSwap / NoChange（已有解）→ 立即返回。
    /// 每次重试都**重新 Capture**，因为要等的是外部世界变化，不是重算同一份快照。
    /// </summary>
    public static RoutePlan PlanWithRetry(Func<EnvSnapshot> capture, int attempts = 3,
                                           int delayMs = 800, Action<string>? log = null)
    {
        if (attempts < 1) attempts = 1;
        RoutePlan? last = null;
        for (int i = 1; i <= attempts; i++)
        {
            EnvSnapshot snap = capture();
            RoutePlan plan = Plan(snap);
            last = plan;
            log?.Invoke($"求解第 {i}/{attempts} 次：{RoutePlan.KindName(plan.Kind)}｜{plan.Headline}");
            if (plan.Kind != RouteKind.Unknown) return plan;
            if (i < attempts) System.Threading.Thread.Sleep(delayMs);
        }
        return last!;
    }

    /// <summary>主屏所在的那块卡优先；没有主屏标记就取屏数最多的。</summary>
    private static CardIdentity PickDisplayOwner(EnvSnapshot snap, List<CardIdentity> withScreens)
    {
        string? primary = snap.ScreenNumbers.FirstOrDefault(s => s.IsPrimary)?.DeviceName;
        if (primary is not null)
        {
            foreach (CardIdentity c in withScreens)
            {
                AdapterNumbering? n = Lookup(snap, c);
                if (n is not null && n.DisplayNames.Any(d => string.Equals(d, primary, StringComparison.OrdinalIgnoreCase)))
                    return c;
            }
        }
        return withScreens.OrderByDescending(c => ScreenCountOf(snap, c)).First();
    }

    private static int ScreenCountOf(EnvSnapshot snap, CardIdentity c) => Lookup(snap, c)?.DisplayNames.Count ?? 0;

    private static AdapterNumbering? Lookup(EnvSnapshot snap, CardIdentity c) =>
        snap.Numbers.TryGetValue(c.IdentityKey, out AdapterNumbering? n) ? n : null;

    private static string VendorOf(string? pciKey)
    {
        if (string.IsNullOrEmpty(pciKey)) return "";
        int i = pciKey.IndexOf('&');
        return i > 0 ? pciKey[..i] : pciKey;
    }
}
