using System.Text.Json;
using Wbh.Core.Clean;
using Wbh.Core.Detect;
using Wbh.Core.Guard;
using Wbh.Core.Launch;
using Wbh.Core.State;

namespace Wbh.Core.Actions;

/// <summary>
/// 动作分组。用户的 7 项（0 是退出），GUI 和 CLI 都从这一份清单渲染，
/// 不是两份功能表。菜单项数量 ≠ Core 数量（底层仍只有 5 个 Core）。
/// </summary>
public sealed record ActionGroup(string Id, string Label, string SubLabel);

/// <summary>
/// 一个可执行动作。按钮/菜单项只携带 Id，执行逻辑全在 ActionCatalog.Execute，
/// 不许 GUI 或 CLI 各自实现。
/// </summary>
public sealed record ActionItem(
    string Id,
    string Group,
    string Label,
    string Desc,
    string Badge = "",
    bool NeedConfirm = false,
    bool Primary = false);

public sealed class ActionResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
    public string Detail { get; set; } = "";
    public bool ExitRequested { get; set; }
    public List<string> Lines { get; set; } = new();

    /// <summary>
    /// 结构化视图标识。非空时 GUI 切到专用二级页（如 "detect"），不再把结果堆进日志。
    /// CLI 忽略此字段——同一份 Core，两个界面各自选择呈现方式。
    /// </summary>
    public string View { get; set; } = "";
    /// <summary>结构化视图的数据（JSON 字符串），仅 View 非空时有效。</summary>
    public string DataJson { get; set; } = "";
}

/// <summary>
/// 全工程唯一的动作清单与分发入口。
///
/// 硬要求：
///   · GUI 按钮和 CLI 菜单都从 All / Groups 取，不各自硬编码
///   · 所有按钮只传 Id + 参数，调 Execute 交给对应 Core，不各自实现
///   · GUI 独有的"诊断报告/启动历史/清理痕迹"已并入已有 Core，不新增 Core
///   · "传统菜单"（GUI 调回 CMD 的套娃）不列入清单——那正是 exe 依赖脚本的死结
/// </summary>
public static class ActionCatalog
{
    /// <summary>
    /// 启动钩子的宿主工厂。Core 不依赖任何 UI/App 层：宿主启动时注册自己的实现
    /// （真实拉起守卫进程），未注册时用 ActionLaunchHooks 兜底（守卫为空操作，可独立测试）。
    /// 签名：(日志回调) => ILaunchHooks。
    /// </summary>
    public static Func<Action<string>, Wbh.Core.Launch.ILaunchHooks>? LaunchHooksFactory { get; set; }

    public static IReadOnlyList<ActionGroup> Groups { get; } = new[]
    {
        new ActionGroup("launch", "启动达芬奇", "一键直达 / 其他模式"),
        new ActionGroup("headless", "无头串流", "按虚拟屏来源分两条路 / zako·mtt 可执行"),
        new ActionGroup("detect", "检测与诊断", "状态 / 诊断 / 更新 / 历史"),
        new ActionGroup("display", "虚拟屏与 Zako 控制", "开关 / 绑卡 / 安装驱动"),
        new ActionGroup("fine", "虚拟屏 · 精细控制", "VDD / Zako 分开操作，不自动选目标"),
        new ActionGroup("physical", "实体显卡精细操作", "亮机卡 / 算卡 显式启停 · 只认 PCI 物理卡"),
        new ActionGroup("guard", "紧急守卫", "开 / 关"),
        new ActionGroup("clean", "清理与恢复", "清残留 / 清痕迹"),
        new ActionGroup("system", "软件", "关于 / 退出"),
    };

    public static IReadOnlyList<ActionItem> All { get; } = new[]
    {
        // 1) 全自动启动（一键直达）
        new ActionItem("launch.auto", "launch", "全自动启动", "串流中也能启动；无论成败都自动清虚拟屏。零输入一键直达", "推荐", false, true),

        // 2) 启动达芬奇 · 其他模式（同一个 LaunchFlow，参数区分）
        // 文案按真实差异写：① 串流中是否取消 ② 成功后是否清虚拟屏。
        // 「等主界面就绪才恢复物理屏」是所有模式共有的，不能写成某一项独有。
        new ActionItem("launch.normal", "launch", "普通启动", "检测到串流就自动取消，不打断串流；无论成败都自动清虚拟屏"),
        new ActionItem("launch.comfort", "launch", "省心启动", "串流中也能启动；无论成败都保留虚拟屏不清，适合多轮/串流"),
        new ActionItem("launch.headless", "launch", "以 qiin2333 版 sunshine 的 zako 无头显卡串流", "改版 Sunshine + Zako VDD 的无头串流启动（主页快捷入口）"),

        // 2b) 无头串流大标签：两条路（2026-12-11 用户拍板删 UU/荣耀/通用串流三个入口）
        // 2026-12-08 用户拍板 A：无头启动免二次确认，与 launch.headless 一致。
        // 原因：无头区同时存在 launch.headless（免确认）和 headless.mtt/zako（原需确认），
        // 用户分不清点哪个，且两次点击常超 15 秒确认窗口 → 反复卡在"第 1 次点击"。
        // 黑屏 5 秒倒计时提示保留（那是提示，不是确认）；点一下直接执行。
        new ActionItem("headless.zako", "headless", "以 qiin2333 版 sunshine 的 zako 无头显卡串流", "可执行：改版 Sunshine + Zako VDD · <b>启动后不清屏</b>，虚拟屏留给串流 · <b style=\"color:var(--warn)\">串流中会被安全门拦下，不主动断流</b>，需先手动停流 · 点一下直接启动", "", false),
        new ActionItem("headless.mtt", "headless", "以原版 sunshine 的 mtt vdd 无头显卡串流", "可执行：原版 Sunshine + MTT VDD · <b>启动后不清屏</b>，虚拟屏留给串流 · <b style=\"color:var(--warn)\">串流中会被安全门拦下，不主动断流</b>，需先手动停流 · 点一下直接启动", "", false),

        // 3) 检测与诊断
        new ActionItem("detect.status", "detect", "环境检测", "四项结论：能不能用 / 缺什么 / count / 绑卡", "只读"),
        new ActionItem("detect.zako", "detect", "Sunshine Zako 诊断", "查设备节点 / 配置 / 串流会话事件", "只读"),
        new ActionItem("detect.diagnose", "detect", "诊断报告", "硬件 + 驱动 + 虚拟屏逐条打包", "只读"),
        new ActionItem("detect.update", "detect", "检查更新", "对比 GitHub 仓库最新版本", "只读"),
        new ActionItem("detect.history", "detect", "启动历史", "最近 N 次结果 / 耗时 / 日期"),
        new ActionItem("detect.sunshine", "detect", "Sunshine 串流状态", "运行 / 串流中 / 已配对设备 / 实测黑屏耗时", "只读"),

        // 4) 虚拟屏与 Zako 控制
        new ActionItem("display.enable", "display", "启用虚拟屏", "启用 MTT VDD / Zako 设备实例（切勿去设备管理器禁用驱动，会卡死）", "", true),
        new ActionItem("display.disable", "display", "禁用虚拟屏", "只禁设备实例、不动驱动本身（设备管理器禁用驱动会卡死）", "", true),
        new ActionItem("display.bind", "display", "绑卡出屏", "绑算卡 + 重建虚拟屏（MTT / Zako 按当前目标，三步齐全）", "", true),
        new ActionItem("display.unbind", "display", "解绑交还", "MTT / Zako 恢复默认不出屏，Zako 交还 Sunshine", "", true),
        new ActionItem("display.install", "display", "安装 Zako 驱动", "工具箱自带 vdd\\zako 本地包 + nefconw · 不依赖 Sunshine · 装完默认不出屏", "", true),
        // 老板方案：用工具箱自带 nefconw + 本地 INF 装我们自己的 MTT VDD（纯 exe，不依赖任何 BAT/PS1）
        new ActionItem("display.install.mtt", "display", "安装 MTT VDD", "工具箱自带驱动 + nefconw（Sunshine 同款工具）· 不依赖 Sunshine · 装完默认不出屏", "", true),

        // 4b) 虚拟屏精细控制：VDD/Zako 分开，显式指定目标（不自动选）。
        // 只读检测
        new ActionItem("fine.status.zako", "fine", "检测 Zako 绑卡", "只读：当前绑了谁 / 是不是算卡 / 设备状态 / 配置路径", "只读"),
        new ActionItem("fine.status.mtt", "fine", "检测 MTT 绑卡", "只读：当前绑了谁 / 是不是算卡 / 设备状态 / 配置路径", "只读"),
        // 启用/禁用（显式目标，不自动选）——2026-12-08 用户拍板：补齐解耦缺口。
        // Zako 两项串流中一律拒绝（碰 Zako 断 Sunshine 独占）；MTT 是我们自己的，可碰。
        new ActionItem("fine.enable.mtt", "fine", "启用 MTT 虚拟屏", "启用 MTT 设备实例，带已写好的绑定出屏（串流中可用）", "", true),
        new ActionItem("fine.enable.zako", "fine", "启用 Zako 虚拟屏", "启用 Zako 设备实例 · 串流中拒绝（Zako 归 Sunshine）", "", true),
        // 绑卡（不动屏/待命）
        new ActionItem("fine.bind.zako", "fine", "Zako 绑算卡", "仅写入 GPU 绑定，需下次重建虚拟屏后生效 · 串流中拒绝", "", true),
        new ActionItem("fine.bind.mtt", "fine", "MTT 绑算卡", "写算卡绑定 + 保持设备禁用待命，点「启用 MTT 虚拟屏」才带绑定出屏", "", true),
        // 解绑（显式目标）
        new ActionItem("fine.unbind.zako", "fine", "Zako 解绑", "恢复默认不出屏，交还 Sunshine · 串流中拒绝", "", true),
        new ActionItem("fine.unbind.mtt", "fine", "MTT 解绑", "恢复默认不出屏，设备禁用待命", "", true),
        // 禁用（显式目标）
        new ActionItem("fine.disable.mtt", "fine", "禁用 MTT 虚拟屏", "只禁 MTT 设备实例，不动驱动本身（串流中可用）", "", true),
        new ActionItem("fine.disable.zako", "fine", "禁用 Zako 虚拟屏", "只禁 Zako 设备实例 · 串流中拒绝（会断 Sunshine 串流）", "", true),
        // 窗口归位
        new ActionItem("fine.relocate", "fine", "窗口归位到物理屏", "把达芬奇窗口搬回物理屏 · 串流中拒绝（会把画面从平板抢走）", "", true),

        // 4c) 实体显卡精细操作：亮机卡 / 算卡 显式启停（2026-12-08 用户拍板 B）。
        // 只认 PCI\VEN_ 物理卡，绝不碰虚拟屏；禁用带达芬奇运行门 + 失败回滚。
        // 串流中允许操作（用户明确要求），断不断流留给用户实测。
        new ActionItem("physical.status.display", "physical", "检测亮机卡", "只读：型号 / 状态 / 驱动 / 是否带物理屏", "只读"),
        new ActionItem("physical.status.compute", "physical", "检测算卡", "只读：型号 / 状态 / 驱动模式 / 是否在干活", "只读"),
        new ActionItem("physical.enable.display", "physical", "启用亮机卡", "打开 RX580 等显示卡（物理屏会亮）· 需管理员", "", true),
        new ActionItem("physical.enable.compute", "physical", "启用算卡", "打开 V100 等算力卡 · 需管理员", "", true),
        new ActionItem("physical.disable.display", "physical", "禁用亮机卡", "关闭显示卡（物理屏会黑）· 达芬奇运行中拒绝 · 失败自动回滚", "", true),
        new ActionItem("physical.disable.compute", "physical", "禁用算卡", "关闭算力卡 · 达芬奇运行中拒绝 · 失败自动回滚", "", true),

        // 5) 紧急守卫（开/关）
        new ActionItem("guard.on", "guard", "开启紧急守卫", "Ctrl+Shift+Alt+X 热键监听"),
        new ActionItem("guard.off", "guard", "关闭紧急守卫", "发送停止标志，守卫体面退出"),
        new ActionItem("guard.stream.on", "guard", "进入串流模式", "置位后任何清理/守卫都不碰 Zako", "", true),
        new ActionItem("guard.stream.off", "guard", "退出所有串流", "停 Sunshine 会话（本机 token）· UU/荣耀无接口仅提示手动断 · 无条件全禁四类虚拟屏 · 清本工具串流标签", "", true),

        // 6) 清理与恢复
        new ActionItem("clean.stuck", "clean", "一键清残留", "卡死/重启后虚拟屏被占用，恢复默认", "", true),
        new ActionItem("clean.traces", "clean", "清理痕迹", "恢复默认配置，说明改了哪些", "", true),
        // 2026-12-09 用户拍板：一键全禁/恢复所有虚拟屏（含 UU/Honor），不杀达芬奇、不动驱动包、可逆。
        new ActionItem("clean.disable.all", "clean", "全禁虚拟屏", "禁用所有虚拟屏设备实例（Zako/MTT/UU/Honor），不杀达芬奇、不动驱动包；再按一次或点恢复还原", "", true),
        new ActionItem("clean.restore.all", "clean", "恢复虚拟屏", "按全禁时的记录还原虚拟屏设备实例；没禁过则无需恢复", "", true),

        // 2026-12-11 新主页三个项目（一键启动 / 恢复 ICD / 启动 LCD 工具）。
        // group=home 是专用隐藏组：Groups 列表里没有它 → 旧主页主按钮区和「更多工具」都不会渲染，
        // 只由新主页的硬编码按钮（data-act=xxx）触发。Execute / CLI 按 id 调用，不受分组影响。
        // 2026-12-11 02:33 用户指出这三个在新旧主页重复出现 → 从 clean/launch 组移入 home。
        // 2026-12-11 03:15 用户明确：一键启动就该一点即走，不要二次确认（用户不会点第二次）。
        // NeedConfirm=false → C# confirmed=true 直接执行。ICD 注册后保持，不自动还原。
        new ActionItem("launch.quick", "home", "一键启动", "路线 A：只注册 ICD + 启动达芬奇；一点即走，零虚拟屏/黑屏/切屏；ICD 注册后保持，恢复用「恢复 ICD」", "推荐", false),
        new ActionItem("icd.recover", "home", "恢复 ICD", "回滚到最近备份 / 恢复原厂显示卡 ICD（含死路径体检）", "", true),
        new ActionItem("lcd.launch", "home", "启动 LCD 工具", "打开独立的「达芬奇计算卡 ICD 选择显卡版」BAT（会弹 UAC）", "", true),

        // 0) 软件 / 退出
        new ActionItem("system.exit", "system", "退出", "关闭工具箱"),
    };

    /// <summary>供 JS 注入的清单 JSON（按钮从它生成，HTML 不硬编码按钮）。</summary>
    public static string ToJson()
    {
        // 黑屏时长提示同步到每个启动项：实测值优先，首次无实测给保守区间。
        // 动态改写描述（record with），不复制第二份清单——GUI/CLI 仍共用同一份 Core。
        LaunchTimingRecord? timing = LaunchTiming.Get();
        string notice = timing is not null && timing.MeasuredSeconds > 0
            ? $"⚠ 物理屏会黑屏约 {Math.Max(10, (int)Math.Round(timing.MeasuredSeconds) - 10)}~{(int)Math.Round(timing.MeasuredSeconds) + 20} 秒（本机实测 {(int)Math.Round(timing.MeasuredSeconds)} 秒），请勿关机"
            : "⚠ 物理屏会短暂黑屏（首次约 1~2 分钟，脚本会实测记住），请勿关机";
        // 2026-12-09：通用串流模式按成功路线不切屏（禁卡+绑卡后直接启动），
        // 不该显示"物理屏会黑屏约 N 秒"的警告——它已经在 Desc 里说明"会关闭物理亮机卡"。
        // 其余启动模式照旧追加黑屏提示。
        var items = All.Select(it =>
            it.Group == "launch"
                ? it with { Desc = it.Desc + " · " + notice }
                : it).ToList();

        return JsonSerializer.Serialize(new
        {
            groups = Groups,
            items = items,
        }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    /// <summary>
    /// 唯一分发入口。GUI 按钮和 CLI 都调这里，行为完全一致。
    /// 写操作需要 confirmed=true（GUI 的确认框 / CLI 的 --apply）。
    /// </summary>
    public static ActionResult Execute(string id, bool confirmed = false, string prefer = "")
    {
        var result = new ActionResult { Ok = true };
        void Line(string s) { result.Lines.Add(s); }

        switch (id)
        {
            // ---- 启动（全部走同一个 LaunchFlow，参数区分）----
            // 2026-12-11 新主页「一键启动」：路线 A，只改 ICD + 启动，绝不碰屏。
            case "launch.quick":
                return LaunchQuick(confirmed, result);

            case "launch.auto":
                // 2026-12-09 B 方案加固：只给「全自动」这一个入口打开，其余入口一律不传（默认 false）。
                // 2026-12-10 同样策略加 ICD 路由：先只给全自动开，CLI 实测通过再推广到其余三项。
                return Launch("Auto", confirmed, prefer, autoHardening: true, icdRouting: true);
            // 2026-12-10 19:39：ICD 新核心推广到所有"真会启动达芬奇"的入口。
            // 全部只加前置门禁，流程一个字不改（用户要求原汁原味：黑屏/虚拟屏/切屏全保留）。
            case "launch.normal":
                return Launch("Normal", confirmed, prefer, icdRouting: true);
            case "launch.comfort":
                return Launch("AutoClean", confirmed, prefer, icdRouting: true);
            case "launch.headless":
                return Launch("Headless", confirmed, prefer, icdRouting: true);

            // ---- 无头串流大标签：两条路（2026-12-11 删 UU/荣耀/通用串流三个入口）----
            case "headless.zako":
                return Launch("Headless", confirmed, "Zako", icdRouting: true);
            case "headless.mtt":
                return Launch("Headless", confirmed, "MTT", icdRouting: true);


            // ---- 检测与诊断（DetectCore / CleanCore.History）----
            // 检测中心页：四个入口共用一次取数，只是默认标签不同。
            // 判据全在 DetectCore，这里只做一次装配 + 传给 GUI 渲染。
            case "detect.status":
                return DetectCenter(result, "overview");
            case "detect.zako":
                return DetectCenter(result, "zako");
            case "detect.diagnose":
                return DetectCenter(result, "diagnose");
            case "detect.history":
                return DetectCenter(result, "history");
            case "detect.sunshine":
            {
                SunshineSnapshot snap = DetectCore.SunshineSnapshot();
                result.Message = snap.Streaming
                    ? $"Sunshine 正在串流（{snap.StreamingClient}）"
                    : (snap.Running ? "Sunshine 运行中，未串流" : "Sunshine 未运行");
                result.Detail =
                    $"已配对设备：{(snap.PairedClients.Count == 0 ? "无" : string.Join("、", snap.PairedClients))}\n" +
                    $"串流会话：{(snap.Streaming ? "使用中" : "未串流")}（{snap.StreamingReason}）\n" +
                    $"实测黑屏耗时：{(snap.BlackSeconds is { } b ? b + " 秒" : "尚无实测")}";
                Line(result.Message);
                return result;
            }
            case "detect.update":
            {
                // UpdateCheck：只读。无网络时明确降级，不假装成功。
                try
                {
                    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("wbh-toolbox/1.0");
                    string json = client.GetStringAsync(
                        "https://api.github.com/repos/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases/latest").GetAwaiter().GetResult();
                    using var doc = JsonDocument.Parse(json);
                    string tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
                    result.Message = string.IsNullOrEmpty(tag) ? "仓库可访问，但未读到版本标签" : "最新版本：" + tag;
                    // 硬编码 URL，不取网络返回内容——避免把 API 响应当链接打开。
                    const string releasesUrl = "https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox/releases";
                    result.Detail = "仓库：" + releasesUrl + "\n已打开浏览器显示 releases 页面。";
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(releasesUrl)
                        {
                            UseShellExecute = true,
                        });
                    }
                    catch (Exception openEx)
                    {
                        result.Detail = "仓库：" + releasesUrl + "\n（自动打开浏览器失败：" + openEx.Message + "，请手动复制上面的地址）";
                    }
                }
                catch (Exception ex)
                {
                    result.Ok = false;
                    result.Message = "检查更新失败（网络不可达）：" + ex.Message;
                }
                Line(result.Message);
                return result;
            }

            // ---- 虚拟屏与 Zako（DisplayCore）----
            case "display.enable":
            case "display.disable":
            case "display.bind":
            case "display.unbind":
            case "display.install":
            case "display.install.mtt":
                return DisplayAction(id, confirmed);

            // ---- 虚拟屏精细控制：VDD/Zako 显式分开，不自动选目标 ----
            case "fine.status.zako":
                return FineStatus("Zako", result);
            case "fine.status.mtt":
                return FineStatus("MTT", result);
            case "fine.enable.mtt":
            case "fine.enable.zako":
            case "fine.bind.zako":
            case "fine.bind.mtt":
            case "fine.unbind.zako":
            case "fine.unbind.mtt":
            case "fine.disable.mtt":
            case "fine.disable.zako":
            case "fine.relocate":
                return FineAction(id, confirmed, result);

            // ---- 实体显卡精细操作：亮机卡 / 算卡 显式启停（只认 PCI 物理卡）----
            case "physical.status.display":
            case "physical.status.compute":
            case "physical.enable.display":
            case "physical.enable.compute":
            case "physical.disable.display":
            case "physical.disable.compute":
                return PhysicalAction(id, confirmed, result);

            // ---- 守卫（GuardCore）----
            case "guard.on":
            {
                if (!confirmed) return NeedConfirm(result, "开启热键守卫");
                WbhState.Write(WbhState.SessionGuards, "on " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                try
                {
                    // 独立进程跑热键守卫（长期阻塞，不能在主线程/GUI 线程池里跑）
                    string exe = Environment.ProcessPath ?? "";
                    if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "guard watch")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                        });
                        result.Message = "紧急守卫已启动（Ctrl+Shift+Alt+X 恢复物理屏）";
                        result.Lines.Add(result.Message);
                    }
                    else
                    {
                    result.Ok = false;
                    result.Message = "守卫启动失败：找不到可执行文件";
                    result.Lines.Add(result.Message);
                    }
                }
                catch (Exception ex)
                {
                    result.Ok = false;
                    result.Message = "守卫启动失败：" + ex.Message;
                    result.Lines.Add(result.Message);
                }
                return result;
            }
            case "guard.off":
            {
                WbhState.Write(WbhState.EmergencyStop, "1");
                WbhState.Remove(WbhState.SessionGuards);
                result.Ok = true;
                result.Message = "已发送停止指令，守卫将体面退出";
                Line(result.Message);
                return result;
            }
            case "guard.stream.on":
            {
                if (!confirmed) return NeedConfirm(result, "进入串流模式");
                GuardResult g = GuardCore.SetStreamMode(true);
                result.Ok = g.Ok;
                result.Message = g.Message;
                Line(result.Message);
                return result;
            }
            case "guard.stream.off":
            {
                if (!confirmed) return NeedConfirm(result, "退出所有串流 + 全禁虚拟屏（高副作用）");
                // 2026-12-09 用户拍板：不再是只清我们自己的标签，而是真退出所有可控串流。
                // Sunshine token 停会话；UU/荣耀无接口只提示手动；无条件全禁四类虚拟屏；最后清标签。
                GuardResult g = GuardCore.ExitAllStreaming();
                result.Ok = g.Ok;
                result.Message = g.Message;
                result.Lines.AddRange(g.Steps);
                Line(result.Message);
                return result;
            }

            // ---- 清理（CleanCore）----
            case "clean.stuck":
            {
                if (!confirmed) return NeedConfirm(result, "一键清残留");
                CleanResult c = CleanCore.ResetStuck(apply: true);
                result.Ok = c.Ok;
                result.Message = c.Message;
                result.Lines.AddRange(c.Steps);
                return result;
            }
            case "clean.traces":
            {
                if (!confirmed) return NeedConfirm(result, "清理痕迹");
                CleanResult c = CleanCore.ClearVirtual(delaySeconds: 0, apply: true);
                result.Ok = c.Ok;
                result.Message = c.Message;
                result.Lines.AddRange(c.Steps);
                return result;
            }
            case "clean.disable.all":
            {
                if (!confirmed) return NeedConfirm(result, "全禁虚拟屏（不杀达芬奇）");
                CleanResult c = VirtualDisplaySwitch.DisableAll();
                result.Ok = c.Ok;
                result.Message = c.Message;
                result.Lines.AddRange(c.Steps);
                return result;
            }
            case "clean.restore.all":
            {
                if (!confirmed) return NeedConfirm(result, "恢复虚拟屏");
                CleanResult c = VirtualDisplaySwitch.RestoreAll();
                result.Ok = c.Ok;
                result.Message = c.Message;
                result.Lines.AddRange(c.Steps);
                return result;
            }

            // ---- 新主页项目：恢复 ICD / 启动 LCD 工具（2026-12-11）----
            case "icd.recover":
                if (!confirmed) return NeedConfirm(result, "恢复 ICD（回滚备份 / 还原原厂）");
                return RecoverIcd(result);

            case "lcd.launch":
                // 启动外部 BAT 自带 UAC 自提权，不额外要二次确认（确认框由 BAT 自己负责）
                return LaunchLcdBat(result);

            // ---- 退出 ----
            case "system.exit":
                result.ExitRequested = true;
                result.Message = "退出工具箱";
                return result;

            default:
                result.Ok = false;
                result.Message = "未知动作：" + id;
                return result;
        }
    }

    /// <summary>
    /// 检测中心页装配：Status() 只跑一次，四个标签共用这一份报告。
    ///   overview  = 结构化 DetectReport（概览卡片）
    ///   zako      = InspectZako(report) 纯渲染
    ///   diagnose  = Diagnose(report) 纯渲染
    ///   history   = CleanCore.History()
    /// 切标签时 GUI 只是在已注入的数据间切换，不回调 Core、不重跑检测。
    /// </summary>
    private static ActionResult DetectCenter(ActionResult result, string activeTab)
    {
        DetectReport r = DetectCore.Status();
        var payload = new
        {
            active_tab = activeTab,
            overview = r,
            zako = DetectCore.InspectZako(r),
            diagnose = DetectCore.Diagnose(r),
            history = CleanCore.History(),
            generated_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        result.View = "detect";
        result.DataJson = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        result.Message = $"能不能用：{r.Verdict}；缺什么：{(r.Missing.Count == 0 ? "NONE" : string.Join(",", r.Missing))}";
        result.Ok = true;
        return result;
    }

    private static ActionResult NeedConfirm(ActionResult result, string what)
    {
        result.Ok = false;
        result.View = "need-confirm";
        result.Message = $"【第 1 次点击 · 未执行】{what} —— 请再点一次确认执行（CLI 加 --apply 可直接执行）";
        result.Lines.Add(result.Message);
        return result;
    }

    /// <summary>
    /// 新主页「一点即走」= 路线 A：IcdSession.Begin 改 ICD + 门禁 + 保持，有 Resolve 就直接启动。
    /// 2026-12-11 03:15 按用户明确要求修正两点（之前是我自作主张加的）：
    ///   ① 不要二次确认——用户不会点第二次，NeedConfirm 已改 false；
    ///   ② ICD 注册后保持，不盯 PID 退出还原——用户要的是"帮他注册好，以后直接开达芬奇就能用"。
    ///      还原只能由用户手动点「恢复 ICD」，不自动做。
    /// 全程不碰 DisplayCore / 虚拟屏，这是与 launch.auto 的本质区别。
    /// </summary>
    private static ActionResult LaunchQuick(bool confirmed, ActionResult result)
    {
        var begin = Wbh.Core.Route.IcdSession.Begin(go: true, dryRun: false);
        result.Lines.Add(begin.Report());
        if (!begin.Ok)
        {
            result.Ok = false;
            result.Message = "ICD 注册失败：" + begin.Message;
            return result;
        }

        var resolves = Wbh.Core.Detect.ConfigFinder.FindResolveExe();
        if (resolves.Count == 0)
        {
            // 用户明确要求：没达芬奇也算完成——ICD 已经注册并保持，装好后直接能启动。
            result.Ok = true;
            result.Message = "ICD 已注册并指向计算卡；未检测到达芬奇，跳过启动。"
                             + "装好达芬奇后直接启动即可；如需还原请用「恢复 ICD」。";
            return result;
        }

        string exe = resolves[0];
        try
        {
            using var proc = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
            int pid = proc?.Id ?? 0;
            result.Lines.Add($"已启动达芬奇：{exe}（PID={pid}，未切屏、未建虚拟屏）");

            // 2026-12-11 03:15：不再起后台守望还原 ICD。用户要的是注册后保持，
            // 以后直接开达芬奇就能用；要还原得用户自己点「恢复 ICD」。
            result.Ok = true;
            result.Message = "ICD 已注册指向计算卡并保持，达芬奇已启动（零虚拟屏 / 零黑屏 / 零切屏）；"
                             + "以后直接开达芬奇即可，恢复原厂请点「恢复 ICD」。";
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Message = "启动达芬奇失败：" + ex.Message + "（ICD 已注册，可用「恢复 ICD」还原）";
        }
        return result;
    }

    /// <summary>
    /// 恢复 ICD：直接调 IcdApplier.Recover()（唯一实现，含回滚备份 / 还原原厂 / 死路径体检）。
    /// 这里只做结果装配，不复制任何注册表判据。State 是稳定标识，不用 Message 判断。
    /// </summary>
    private static ActionResult RecoverIcd(ActionResult result)
    {
        var rec = Wbh.Core.Route.IcdApplier.Recover(dryRun: false);
        result.Ok = rec.Ok;
        result.Message = rec.Message;
        result.Lines.Add("状态：" + rec.State);
        result.Lines.AddRange(rec.Log);
        return result;
    }

    /// <summary>
    /// 启动独立的 LCD BAT。路径解析与“文件是否存在”都收进 ResolveLcdBat（可离线正反验证），
    /// 这里只负责启动与结果装配。BAT 自带 UAC 自提权，用 ShellExecute 交给系统。
    /// </summary>
    private static ActionResult LaunchLcdBat(ActionResult result)
    {
        string? bat = ResolveLcdBat();
        if (bat is null || !File.Exists(bat))
        {
            result.Ok = false;
            result.Message = "找不到 LCD 工具 BAT：" + (bat ?? "（路径未解析）")
                             + "，请把 lcd-all.bat 放到 tools\\dev\\lcd-bat\\ 下。";
            result.Lines.Add(result.Message);
            return result;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(bat)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(bat) ?? AppContext.BaseDirectory,
                Verb = "runas", // BAT 自带 fltmc 提权；这里也显式 runas，双保险弹一次 UAC
            };
            System.Diagnostics.Process.Start(psi);
            result.Ok = true;
            result.Message = "已启动 LCD 工具：" + bat + "（请在弹出的窗口里选择计算卡与显示卡）";
            result.Lines.Add(result.Message);
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Message = "启动 LCD 工具失败：" + ex.Message;
            result.Lines.Add(result.Message);
        }
        return result;
    }

    /// <summary>
    /// 解析 LCD BAT 的绝对路径。依次找：
    ///   AppContext.BaseDirectory\\tools\\dev\\lcd-bat\\lcd-all.bat（交付布局）
    ///   源码目录 tools\\dev\\lcd-bat\\lcd-all.bat（开发态，从 exe 向上最多 6 级找项目根）
    /// 返回第一个存在的；都不存在返回 null（不写死盘符）。
    /// </summary>
    public static string? ResolveLcdBat()
    {
        const string rel = "lcd-all.bat";
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "tools", "dev", "lcd-bat", rel),
            Path.Combine(baseDir, "lcd-all.bat"),
        };
        foreach (string c in candidates) if (File.Exists(c)) return c;

        // 从 exe 目录向上找含 tools\dev\lcd-bat\lcd-all.bat 的项目根（最多 6 级）
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            string c = Path.Combine(dir.FullName, "tools", "dev", "lcd-bat", rel);
            if (File.Exists(c)) return c;
        }
        return null;
    }

    private static ActionResult Launch(string mode, bool confirmed, string prefer, bool generic = false,
                                       bool autoHardening = false, bool icdRouting = false)
    {
        var result = new ActionResult();
        var options = new LaunchOptions
        {
            Mode = mode,
            Prefer = prefer,
            GenericStream = generic,
            AutoHardening = autoHardening,
            IcdRouting = icdRouting,
        };

        // 预览模式无副作用，直接跑；其余必须确认
        if (!confirmed && mode != "Preview")
        {
            LaunchTimingRecord? timing = LaunchTiming.Get();
            string secs = timing is not null && timing.MeasuredSeconds > 0
                ? $"约 {(int)Math.Round(timing.MeasuredSeconds)} 秒（最长 {timing.WaitSeconds} 秒）"
                : "首次约 1~2 分钟";
            result.Ok = false;
            result.View = "need-confirm";
            result.Message = $"【第 1 次点击 · 未执行】{mode} 启动：物理屏会黑屏 {secs}（请勿关机）—— 请再点一次确认执行（CLI 加 --apply 可直接执行）";
            result.Lines.Add(result.Message);
            return result;
        }

        // 四态拦截已下沉到 LaunchCore.Run 入口（GUI/CLI 共用一份判据），这里不重复。

        // 宿主若注册了真实钩子（App 层拉起守卫进程）就用它；否则用只记日志的兜底钩子。
        Wbh.Core.Launch.ILaunchHooks hooks = LaunchHooksFactory is { } factory
            ? factory(line => result.Lines.Add(line))
            : new ActionLaunchHooks(result.Lines);
        LaunchResult r = LaunchCore.Run(options, hooks);
        result.Ok = r.Success || mode == "Preview";
        result.Message = r.Message;
        result.Lines.AddRange(r.Log);

        // 授权强判时机：Resolve 启动成功后立即复检一次。
        // LicenseCore 的强判靠 127.0.0.1:1144 脚本 API，只有 Resolve 真正起来并开了脚本才准；
        // 启动时快照拿不到是合理的，但若启动成功后不复检，用户永远只看到 Unknown。
        // 复用 DetectCore.Status() 同一份 Core 判据，不在这里另写 license 逻辑。
        if (r.Success || mode == "Preview")
        {
            try
            {
                LicenseInfo lic = DetectCore.Status().License;
                string licText = lic.StudioConfirmed
                    ? "Studio 授权已实锤（脚本 API 端口可连）"
                    : lic.Edition == "Studio"
                        ? "Studio 授权弱判（未实锤，多显卡可能白黑屏）"
                        : "未确认 Studio 授权（免费版/多显卡有风险）";
                result.Lines.Add("达芬奇授权复检：" + licText);
                result.Lines.Add("授权依据：" + (string.IsNullOrEmpty(lic.Note) ? lic.Evidence : lic.Note));
            }
            catch (Exception licEx)
            {
                result.Lines.Add("授权复检跳过（不影响启动）：" + licEx.Message);
            }
        }

        // 启动过程页：6 个模式共用同一条时间线，只是参数不同。
        result.View = "launch";
        result.DataJson = JsonSerializer.Serialize(new
        {
            mode = mode,
            verdict = r.Verdict,
            success = r.Success,
            message = r.Message,
            steps = result.Lines,
            black_seconds = r.BlackSeconds,
            manager_seconds = r.ManagerSeconds,
            wait_limit = r.WaitLimit,
            wait_source = r.WaitSource,
            gl_device = r.GlDevice,
            vdd_target = r.VddTarget,
        }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        return result;
    }

    /// <summary>把 LaunchCore 的动作钩子接到日志行，GUI 与 CLI 都能看到同一份进度。</summary>
    private sealed class ActionLaunchHooks : ConsoleLaunchHooks
    {
        private readonly List<string> _lines;
        public ActionLaunchHooks(List<string> lines) => _lines = lines;
        public override void Log(string message) => _lines.Add(message);
        public override CleanResult AutoClean(int delaySeconds)
        {
            _lines.Add($"[自动清屏] 缓冲 {delaySeconds} 秒后清虚拟屏");
            CleanResult c = CleanCore.ClearVirtual(delaySeconds: delaySeconds, apply: true);
            _lines.AddRange(c.Steps);
            _lines.Add("[自动清屏] " + c.Message);
            return c;
        }
    }

    private static ActionResult DisplayAction(string id, bool confirmed)
    {
        var result = new ActionResult();
        if (!confirmed) return NeedConfirm(result, id);

        DetectReport r = DetectCore.Status();
        string kind = r.VirtualDevs.Any(v => v.Kind == "MTT") ? "MTT" : "Zako";

        switch (id)
        {
            case "display.enable":
            {
                DisplayResult d = DisplayCore.ApplyPlan("", apply: true);
                result.Ok = d.Ok;
                result.Message = d.Message;
                result.Lines.AddRange(d.Steps);
                return result;
            }
            case "display.disable":
            {
                // 2026-12-08 堵后门：老逻辑"没 MTT 就选 Zako"，串流中会误禁 Zako 直接断流。
                // 这里若兜底落到 Zako 且正在串流，拒绝；显式场景请用 fine.disable.mtt/zako。
                if (kind == "Zako" && DisplaySafety.Check().Streaming)
                {
                    result.Ok = false;
                    result.Message = "串流中拒绝禁用 Zako（老按钮兜底选到了 Zako，会断 Sunshine 串流）。请显式点「禁用 MTT 虚拟屏」，或停流后再操作。";
                    result.Lines.Add(result.Message);
                    return result;
                }
                string dev = r.VirtualDevs.FirstOrDefault(v => v.Kind == kind)?.InstanceId ?? "";
                result.Message = DisplayCore.RestartDisableOnly(dev);
                result.Ok = result.Message.StartsWith("已禁用", StringComparison.Ordinal);
                result.Lines.Add(result.Message);
                return result;
            }
            case "display.bind":
            {
                DisplayResult d = DisplayCore.ApplyPlan("", apply: true);
                result.Ok = d.Ok;
                result.Message = d.Message;
                result.Lines.AddRange(d.Steps);
                return result;
            }
            case "display.unbind":
            {
                DisplayResult d = DisplayCore.Unbind(kind, apply: true);
                result.Ok = d.Ok;
                result.Message = d.Message;
                result.Lines.AddRange(d.Steps);
                return result;
            }
            case "display.install":
                return InstallDriver(result);
            case "display.install.mtt":
                return InstallMttDriver(result);
            default:
                result.Ok = false;
                result.Message = "未知显示动作：" + id;
                return result;
        }
    }

    /// <summary>精细控制只读检测：绑了谁 / 是不是算卡 / 设备状态 / 配置路径。</summary>
    private static ActionResult FineStatus(string kind, ActionResult result)
    {
        DisplayResult d = DisplayCore.BindStatus(kind);
        result.Ok = d.Ok;
        result.Message = d.Message;
        result.Lines.AddRange(d.Steps);
        return result;
    }

    /// <summary>
    /// 精细控制写动作：显式指定 Zako/MTT，不走 DisplayAction 那套自动选目标。
    /// 二次确认统一在这里做（清单 NeedConfirm 只对 GUI 前端有意义，Core 必须自己拦）。
    /// </summary>
    /// <summary>精细控制的串流拦截结果：统一格式，避免每处重复拼 DisplayResult。</summary>
    private static DisplayResult StreamBlocked(string verb, string why)
    {
        StreamSafety safety = DisplaySafety.Check();
        return new DisplayResult
        {
            Ok = false,
            BlockedByStream = true,
            SafetyReason = safety.Reason,
            Message = $"串流中拦截{verb}：{why}（{safety.Reason}）",
        };
    }

    private static ActionResult FineAction(string id, bool confirmed, ActionResult result)
    {
        if (!confirmed) return NeedConfirm(result, id);

        DisplayResult d;
        switch (id)
        {
            // ---- 显式启用：MTT 可碰；Zako 串流中一律拒绝（碰 Zako 断 Sunshine 独占）----
            case "fine.enable.mtt":
            case "fine.enable.zako":
            {
                bool zako = id == "fine.enable.zako";
                if (zako && DisplaySafety.Check().Streaming)
                {
                    d = StreamBlocked("启用 Zako", "Zako 归 Sunshine，串流中启用会断流/毁独占");
                    break;
                }
                string dev = DetectCore.Status().VirtualDevs
                    .FirstOrDefault(v => v.Kind == (zako ? "Zako" : "MTT"))?.InstanceId ?? "";
                string msg = DisplayCore.EnableDevice(dev);
                d = new DisplayResult { Ok = msg.StartsWith("已启用", StringComparison.Ordinal), Message = msg };
                d.Steps.Add(msg);
                break;
            }
            // ---- 显式禁用：MTT 可碰；Zako 串流中一律拒绝（堵老 display.disable 的误禁后门）----
            case "fine.disable.mtt":
            case "fine.disable.zako":
            {
                bool zako = id == "fine.disable.zako";
                if (zako && DisplaySafety.Check().Streaming)
                {
                    d = StreamBlocked("禁用 Zako", "Zako 归 Sunshine，串流中禁用会直接断流");
                    break;
                }
                string dev = DetectCore.Status().VirtualDevs
                    .FirstOrDefault(v => v.Kind == (zako ? "Zako" : "MTT"))?.InstanceId ?? "";
                string msg = DisplayCore.RestartDisableOnly(dev);
                d = new DisplayResult { Ok = msg.StartsWith("已禁用", StringComparison.Ordinal), Message = msg };
                d.Steps.Add(msg);
                break;
            }
            case "fine.bind.zako":
                d = DisplayCore.BindZakoOnly(apply: true);
                break;
            case "fine.bind.mtt":
                d = DisplayCore.BindMttOnly(apply: true);
                break;
            case "fine.unbind.zako":
                d = DisplayCore.Unbind("Zako", apply: true);
                break;
            case "fine.unbind.mtt":
                d = DisplayCore.Unbind("MTT", apply: true);
                break;
            case "fine.relocate":
            {
                // 串流中拦截：把达芬奇搬回物理屏会把画面从平板抢走（前几轮无头 BUG 的教训）。
                StreamSafety safety = DisplaySafety.Check();
                if (safety.Streaming)
                {
                    d = new DisplayResult
                    {
                        Ok = false,
                        BlockedByStream = true,
                        SafetyReason = safety.Reason,
                        Message = "串流中拦截窗口归位：检测到活动串流会话。达芬奇窗口保持在虚拟屏，平板画面不受影响。",
                    };
                    break;
                }
                WindowRelocator.Result reloc = WindowRelocator.MoveToPhysical("Resolve");
                d = new DisplayResult
                {
                    Ok = reloc.Ok,
                    Message = reloc.Ok
                        ? $"窗口归位完成：目标 {reloc.Monitor}（{reloc.Adapter}），搬动 {reloc.Moved} 个，本就在物理屏 {reloc.Already} 个"
                        : "窗口归位失败：" + (string.IsNullOrEmpty(reloc.Reason) ? "未找到达芬奇窗口或识别物理屏失败" : reloc.Reason),
                };
                d.Steps.Add(d.Message);
                break;
            }
            default:
                result.Ok = false;
                result.Message = "未知精细控制动作：" + id;
                return result;
        }
        result.Ok = d.Ok;
        result.Message = d.Message;
        result.Lines.AddRange(d.Steps);
        return result;
    }

    /// <summary>
    /// 实体显卡动作：显式亮机卡 / 算卡，全部转给 PhysicalGpuCore（它自己带 PCI\VEN_ 门、
    /// 达芬奇运行门、失败回滚）。只读检测不需要二次确认；启停需要。
    /// </summary>
    private static ActionResult PhysicalAction(string id, bool confirmed, ActionResult result)
    {
        bool readOnly = id.StartsWith("physical.status.", StringComparison.Ordinal);
        if (!readOnly && !confirmed) return NeedConfirm(result, id);

        bool display = id.EndsWith(".display", StringComparison.Ordinal);
        string role = display ? "display" : "compute";

        PhysicalGpuCore.GpuOpResult op;
        if (id.StartsWith("physical.status.", StringComparison.Ordinal))
            op = PhysicalGpuCore.Status(role);
        else if (id.StartsWith("physical.enable.", StringComparison.Ordinal))
            op = PhysicalGpuCore.Enable(role);
        else
            op = PhysicalGpuCore.Disable(role);

        result.Ok = op.Ok;
        result.Message = op.Message;
        result.Lines.AddRange(op.Steps);
        if (!string.IsNullOrEmpty(op.Message)) result.Lines.Add(op.Message);
        return result;
    }

    /// <summary>
    /// 安装 Zako VDD —— 2026-12-08 改为读交付目录 vdd\zako\ 本地包，彻底脱离对外部 Sunshine 安装的依赖。
    /// 安装步骤照 Sunshine 官方 vdd-device-helper.ps1 的顺序（certutil 导证书 → pnputil 注册 INF
    /// → nefconw 建 Root\ZakoVDD 节点 → nefconw 绑 INF），与已实测的 InstallMttDriver 同一套路，
    /// 只是硬件 ID / service 名不同。不重写那 1098 行 helper，只复刻安装必需的四步。
    /// 参数来源：helper 第 18-21 行（hardwareId=Root\ZakoVDD, serviceName=ZAKO_HDR_FOR_SUNSHINE,
    /// classGuid=4d36e968-...）+ ZakoVDD.inf 的 Class=Display。
    /// 保留两条既有语义：①退出码 0/3010 都算成功（3010=需重启）；②装完默认不出屏（count=0 归零）。
    /// </summary>
    private static ActionResult InstallDriver(ActionResult result)
    {
        string baseDir = AppContext.BaseDirectory;
        string vddDir = System.IO.Path.Combine(baseDir, "vdd");
        string zakoDir = System.IO.Path.Combine(vddDir, "zako");
        string nef = System.IO.Path.Combine(vddDir, "nefconw.exe");
        string inf = System.IO.Path.Combine(zakoDir, "ZakoVDD.inf");
        string cer = System.IO.Path.Combine(zakoDir, "ZakoVDD.cer");

        foreach (string f in new[] { nef, inf, cer })
        {
            if (!File.Exists(f))
            {
                result.Ok = false;
                result.Message = "Zako 安装素材缺失：" + f + "（请确认 vdd\\zako 目录随 exe 一起部署）";
                result.Lines.Add(result.Message);
                return result;
            }
        }

        bool admin;
        try
        {
            admin = new System.Security.Principal.WindowsPrincipal(
                System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { admin = false; }
        if (!admin)
        {
            result.Ok = false;
            result.Message = "安装 Zako VDD 需要管理员权限：请用管理员身份重新打开工具箱后再点一次。";
            result.Lines.Add(result.Message);
            return result;
        }

        const string classGuid = "{4D36E968-E325-11CE-BFC1-08002BE10318}";
        const string hardwareId = "Root\\ZakoVDD";
        const string serviceName = "ZAKO_HDR_FOR_SUNSHINE";

        (int code, string output) Run(string path, string args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo(path, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi)
                          ?? throw new InvalidOperationException("无法启动 " + path);
            string outText = p.StandardOutput.ReadToEnd();
            string errText = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } return (-1, outText + errText); }
            return (p.ExitCode, string.IsNullOrWhiteSpace(outText) ? errText : outText);
        }
        bool OkCode(int c) => c == 0 || c == 3010;
        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

        try
        {
            result.Lines.Add("第 1/4 步：导入 ZakoVDD.cer 证书到受信任根…");
            var r0 = Run(System.IO.Path.Combine(sys32, "certutil.exe"), "-addstore -f root \"" + cer + "\"");
            if (!string.IsNullOrWhiteSpace(r0.output)) result.Lines.Add(r0.output.Trim());
            if (!OkCode(r0.code))
            {
                result.Ok = false;
                result.Message = "证书导入失败（退出码 " + r0.code + "），见步骤明细。";
                result.Lines.Add(result.Message);
                return result;
            }

            result.Lines.Add("第 2/4 步：注册 ZakoVDD.inf 驱动包（pnputil /add-driver）…");
            var r1 = Run(System.IO.Path.Combine(sys32, "pnputil.exe"), "/add-driver \"" + inf + "\"");
            if (!string.IsNullOrWhiteSpace(r1.output)) result.Lines.Add(r1.output.Trim());
            if (!OkCode(r1.code))
            {
                result.Ok = false;
                result.Message = "驱动包注册失败（退出码 " + r1.code + "），见步骤明细。";
                result.Lines.Add(result.Message);
                return result;
            }

            result.Lines.Add("第 3/4 步：创建 Root\\ZakoVDD 设备节点（nefconw）…");
            var r2 = Run(nef, "--create-device-node --hardware-id " + hardwareId
                              + " --service-name " + serviceName
                              + " --class-name Display --class-guid " + classGuid + " --no-duplicates");
            if (!string.IsNullOrWhiteSpace(r2.output)) result.Lines.Add(r2.output.Trim());
            if (!OkCode(r2.code))
            {
                result.Ok = false;
                result.Message = "创建设备节点失败（退出码 " + r2.code + "），见步骤明细。";
                result.Lines.Add(result.Message);
                return result;
            }

            // 绑定前先放好 count=0 配置（沿用 MTT 经验：绑定瞬间驱动读配置决定出几块屏）
            string? appdata = Environment.GetEnvironmentVariable("ProgramData");
            string cfg = appdata is null ? "" : System.IO.Path.Combine(appdata, "Sunshine", "config", "vdd_settings.xml");
            if (File.Exists(cfg))
            {
                foreach (XmlConfig.WriteResult w in XmlConfig.ResetNoMonitor(cfg, dryRun: false))
                    result.Lines.Add("绑前默认不出屏：" + w.Message);
            }

            result.Lines.Add("第 4/4 步：把 ZakoVDD.inf 绑定到该节点（nefconw）…");
            var r3 = Run(nef, "--install-driver --inf-path \"" + inf + "\"");
            if (!string.IsNullOrWhiteSpace(r3.output)) result.Lines.Add(r3.output.Trim());
            if (!OkCode(r3.code))
            {
                result.Ok = false;
                result.Message = "驱动绑定失败（退出码 " + r3.code + "），见步骤明细。";
                result.Lines.Add(result.Message);
                return result;
            }

            // 再归零一次：绑定可能重写了 config，确保最终默认不出屏
            if (File.Exists(cfg))
            {
                foreach (XmlConfig.WriteResult w in XmlConfig.ResetNoMonitor(cfg, dryRun: false))
                    result.Lines.Add("装后默认不出屏：" + w.Message);
            }
            else
            {
                result.Lines.Add("注意：找不到 Zako 配置文件（%ProgramData%\\Sunshine\\config），无法自动归零；如装完自动出屏请手动确认 count=0。");
            }

            result.Ok = true;
            result.Message = "Zako 虚拟驱动安装完成（读工具箱 vdd\\zako 本地包，已恢复默认不出屏）";
            result.Lines.Add("说明：本安装不依赖外部 Sunshine；MTT 与 Zako 仍是独立驱动，互不替代。");
            return result;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Message = "Zako 安装未完成：" + ex.Message;
            result.Lines.Add(result.Message);
            return result;
        }
    }

    /// <summary>
    /// 安装我们自己的 MTT VDD（老板方案：旧工具箱 lib/mtt-install.ps1 的 C# 原生版）。
    /// 关键事实：pnputil 只注册驱动包不建设备节点；自写 SetupAPI 建节点在本机报 0xE0000215；
    /// 而 Sunshine 用 nefconw.exe 建 Root\ZakoVDD 稳定成功，MTT 硬件 ID 同构，照搬即可。
    /// 全程只调用工具箱自带的 nefconw.exe 与系统 pnputil.exe —— 不依赖任何 BAT / PS1 / Sunshine。
    /// </summary>
    private static ActionResult InstallMttDriver(ActionResult result)
    {
        string baseDir = AppContext.BaseDirectory;
        string vddDir = System.IO.Path.Combine(baseDir, "vdd");
        string nef = System.IO.Path.Combine(vddDir, "nefconw.exe");
        string inf = System.IO.Path.Combine(vddDir, "MttVDD.inf");
        string tpl = System.IO.Path.Combine(vddDir, "vdd_settings.xml");

        foreach (string f in new[] { nef, inf, tpl })
        {
            if (!File.Exists(f))
            {
                result.Ok = false;
                result.Message = "MTT 安装素材缺失：" + f + "（请确认 vdd 目录随 exe 一起部署）";
                result.Lines.Add(result.Message);
                return result;
            }
        }

        // 安装设备节点必须管理员；如实提示，不假装成功
        bool admin;
        try
        {
            admin = new System.Security.Principal.WindowsPrincipal(
                System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { admin = false; }
        if (!admin)
        {
            result.Ok = false;
            result.Message = "安装 MTT VDD 需要管理员权限：请用管理员身份重新打开工具箱后再点一次。";
            result.Lines.Add(result.Message);
            result.Lines.Add("（安装设备节点会写系统驱动仓库，普通权限无法完成。）");
            return result;
        }

        const string classGuid = "{4D36E968-E325-11CE-BFC1-08002BE10318}";

        // 本地函数：调 exe 并等退出码（0 / 3010 都算成功；3010=需重启生效）
        (int code, string output) Run(string path, string args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo(path, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi)
                          ?? throw new InvalidOperationException("无法启动 " + path);
            string outText = p.StandardOutput.ReadToEnd();
            string errText = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } return (-1, outText + errText); }
            return (p.ExitCode, string.IsNullOrWhiteSpace(outText) ? errText : outText);
        }

        bool OkCode(int c) => c == 0 || c == 3010;

        // ★ 关键：必须在驱动绑定之前就把 count=0 配置放好。
        // Virtual Display Driver 在绑定瞬间读 vdd_settings.xml 决定创建几块 monitor；
        // 装完才写 count=0 只是改了文件，驱动不会重读 → 虚拟屏赖着不走（用户实测 BUG）。
        string cfgDir = "C:\\VirtualDisplayDriver";
        string cfg = System.IO.Path.Combine(cfgDir, "vdd_settings.xml");
        try
        {
            if (!Directory.Exists(cfgDir)) Directory.CreateDirectory(cfgDir);
            if (!File.Exists(cfg))
            {
                File.Copy(tpl, cfg, overwrite: false);
                result.Lines.Add("已放置默认配置（工具箱模板，默认不出屏）。");
            }
            foreach (XmlConfig.WriteResult w in XmlConfig.ResetNoMonitor(cfg, dryRun: false))
                result.Lines.Add("装前默认不出屏：" + w.Message);
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Message = "无法准备默认配置（不出屏前提不成立，中止安装）：" + ex.Message;
            result.Lines.Add(result.Message);
            return result;
        }

        try
        {
            result.Lines.Add("第 1/3 步：注册 MttVDD.inf 驱动包（pnputil /add-driver）…");
            string pnputil = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
            var r1 = Run(pnputil, "/add-driver \"" + inf + "\"");
            if (!string.IsNullOrWhiteSpace(r1.output)) result.Lines.Add(r1.output.Trim());
            if (!OkCode(r1.code))
            {
                result.Ok = false;
                result.Message = "驱动包注册失败（退出码 " + r1.code + "），见步骤明细。";
                result.Lines.Add(result.Message);
                return result;
            }
            result.Lines.Add("驱动包已注册到系统仓库。");

            result.Lines.Add("第 2/3 步：创建 Root\\MttVDD 设备节点（nefconw，Sunshine 装 Zako 同款工具）…");
            var r2 = Run(nef, "--create-device-node --hardware-id Root\\MttVDD "
                              + "--class-name Display --class-guid " + classGuid + " --no-duplicates");
            if (!string.IsNullOrWhiteSpace(r2.output)) result.Lines.Add(r2.output.Trim());
            if (!OkCode(r2.code))
            {
                result.Ok = false;
                result.Message = "创建设备节点失败（退出码 " + r2.code + "），见步骤明细。";
                result.Lines.Add(result.Message);
                return result;
            }
            result.Lines.Add("设备节点已就绪。");

            result.Lines.Add("第 3/3 步：把 MttVDD.inf 绑定到该节点…");
            var r3 = Run(nef, "--install-driver --inf-path \"" + inf + "\"");
            if (!string.IsNullOrWhiteSpace(r3.output)) result.Lines.Add(r3.output.Trim());
            if (!OkCode(r3.code))
            {
                result.Ok = false;
                result.Message = "驱动绑定失败（退出码 " + r3.code + "），见步骤明细。";
                result.Lines.Add(result.Message);
                return result;
            }
            result.Lines.Add("驱动绑定完成。");

            // ★ 兜底：驱动绑定成功后，MTT 会立刻按 count 建屏。装完必须把设备节点禁用，
            // 桌面才不会多出屏幕。关键教训（2026-12-08 实测）：
            //   MTT 是传统虚拟屏驱动（不是 Zako 那种命令型 IDD）——只要设备启用就出屏，
            //   与 count 值无关。之前这里画蛇添足做了"禁用→再启用"（以为是重读配置），
            //   结果设备恢复 Err=0 + 1920x1080，虚拟屏又被打开，用户反复报告"装完还有屏"。
            //   正确做法与 ClearVirtual 一致：只禁用、绝不启用。启动达芬奇时 ApplyPlan
            //   会按需重新启用出屏，用完再禁用，形成闭环。
            System.Threading.Thread.Sleep(1500); // 等设备节点在 WMI 里稳定出现
            string mttInstance = DetectCore.Status().VirtualDevs
                .FirstOrDefault(v => v.Kind == "MTT")?.InstanceId ?? "";
            if (!string.IsNullOrEmpty(mttInstance))
            {
                result.Lines.Add("禁用 MTT 设备节点（收回虚拟屏，保持设备在线但不启用）…");
                string disableMsg = DisplayCore.RestartDisableOnly(mttInstance);
                result.Lines.Add(disableMsg);
                // 禁用是异步的：给 Windows 时间把设备从显示拓扑里摘掉，再复核。
                System.Threading.Thread.Sleep(2500);
                bool stillOn = DetectCore.Status().VirtualDevs
                    .Any(v => v.Kind == "MTT" && v.Enabled);
                if (stillOn)
                {
                    result.Lines.Add("警告：设备仍显示启用，禁用可能未生效；请几秒后用「检测」复核，或用「禁用虚拟屏」按钮再禁一次。");
                }
                else
                {
                    result.Lines.Add("MTT 设备已禁用，虚拟屏已收回（桌面不会多出屏幕）。");
                }
            }
            else
            {
                result.Lines.Add("注意：暂未找到 MTT 设备节点；配置已就位，请几秒后用「检测」复核设备状态。");
            }

            result.Ok = true;
            result.Message = "MTT VDD 安装完成（装前已设 count=0，装后已禁用设备，不出屏）";
            result.Lines.Add("说明：虚拟屏只会在启动达芬奇时临时启用；平时设备保持禁用，桌面不会多出屏幕。");
            result.Lines.Add("这是我们自己方案装的 MTT VDD，与 Sunshine 的 Zako 是两块独立驱动，互不覆盖。");
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Message = "MTT 安装异常：" + ex.Message;
            result.Lines.Add(result.Message);
        }
        return result;
    }

    private static string GuessPrefer(DetectReport r)
    {
        // 已绑算卡的优先；否则看谁的 count=1（已出屏）
        if (r.MttConfig is { } m && !string.IsNullOrEmpty(m.FriendlyName)
            && r.ComputeGpu.Any(g => g.IsCompute && m.FriendlyName.Contains(g.Name)))
            return "MTT";
        if (r.ZakoConfig is { } z && !string.IsNullOrEmpty(z.FriendlyName)
            && r.ComputeGpu.Any(g => g.IsCompute && z.FriendlyName.Contains(g.Name)))
            return "Zako";
        return r.MttConfig?.Count == "1" ? "MTT" : "Zako";
    }
}
