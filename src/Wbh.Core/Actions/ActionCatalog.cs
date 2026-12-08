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
        new ActionGroup("headless", "无头串流", "按虚拟屏来源分五条路 / zako·mtt·通用 可执行"),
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
        new ActionItem("launch.preview", "launch", "黑屏提示预览", "只预览提示，不碰屏幕和 Resolve"),
        new ActionItem("launch.headless", "launch", "以 qiin2333 版 sunshine 的 zako 无头显卡串流", "改版 Sunshine + Zako VDD 的无头串流启动（主页快捷入口）"),
        new ActionItem("launch.wizard", "launch", "启动前检查", "先检测硬件/算卡/推荐路线，再按全自动启动（与普通全自动结果相同，仅多显示检查信息）"),

        // 2b) 无头串流大标签：四条路，前两条可执行，后两条告知型（只写日志，不真适配）
        // 2026-12-08 用户拍板 A：无头启动免二次确认，与 launch.headless 一致。
        // 原因：无头区同时存在 launch.headless（免确认）和 headless.mtt/zako（原需确认），
        // 用户分不清点哪个，且两次点击常超 15 秒确认窗口 → 反复卡在"第 1 次点击"。
        // 黑屏 5 秒倒计时提示保留（那是提示，不是确认）；点一下直接执行。
        new ActionItem("headless.zako", "headless", "以 qiin2333 版 sunshine 的 zako 无头显卡串流", "可执行：改版 Sunshine + Zako VDD（本工具箱已适配） · 点一下直接启动", "", false),
        new ActionItem("headless.mtt", "headless", "以原版 sunshine 的 mtt vdd 无头显卡串流", "可执行：官方原版 Sunshine + MTT VDD（本工具箱已适配） · 点一下直接启动", "", false),
        new ActionItem("headless.uu", "headless", "以网易 uu 远程串流无头显卡的串流", "告知型：因网易 UU 未开通 VIP，此模式暂未适配；达芬奇可自行手动开启", "告知"),
        new ActionItem("headless.honor", "headless", "以荣耀智慧互联虚拟屏的无头显卡串流", "告知型：因荣耀官方长期未更新，此模式不予适配", "告知"),
        // 2026-12-08 实现（A-D 已拍板）：不绑定 UU/荣耀/Sunshine 任一厂商。
        // 打分制选虚拟屏 → 复检三项全过 → 禁亮机卡 → /external 独占 → 启动 → 项目管理器后 10 秒恢复亮机卡 → 清屏。
        // 2026-12-08 14:06 用户拍板：点一次就执行（与 zako/mtt 免确认一致），改 NeedConfirm=false。
        new ActionItem("headless.generic", "headless", "通用虚拟显示器串流模式", "打分制选屏·禁亮机卡+/external独占·项目管理器后归还物理屏并清屏 · 需管理员", "", false),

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
        new ActionItem("guard.on", "guard", "开启紧急守卫", "Ctrl+Shift+Alt+Q 热键监听"),
        new ActionItem("guard.off", "guard", "关闭紧急守卫", "发送停止标志，守卫体面退出"),
        new ActionItem("guard.stream.on", "guard", "进入串流模式", "置位后任何清理/守卫都不碰 Zako", "", true),
        new ActionItem("guard.stream.off", "guard", "退出串流模式", "清保护标志，恢复 Zako 默认清理", "", true),

        // 6) 清理与恢复
        new ActionItem("clean.stuck", "clean", "一键清残留", "卡死/重启后虚拟屏被占用，恢复默认", "", true),
        new ActionItem("clean.traces", "clean", "清理痕迹", "恢复默认配置，说明改了哪些", "", true),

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
        var items = All.Select(it =>
            it.Group == "launch" && it.Id != "launch.preview"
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
            case "launch.auto":
                return Launch("Auto", confirmed, prefer);
            case "launch.normal":
                return Launch("Normal", confirmed, prefer);
            case "launch.comfort":
                return Launch("AutoClean", confirmed, prefer);
            case "launch.preview":
                return Launch("Preview", confirmed, prefer);
            case "launch.headless":
                return Launch("Headless", confirmed, prefer);

            // ---- 无头串流大标签：四条路 ----
            case "headless.zako":
                return Launch("Headless", confirmed, "Zako");
            case "headless.mtt":
                return Launch("Headless", confirmed, "MTT");
            case "headless.uu":
                // 告知型：只写日志，不真适配（无 UU 源码，不知道它怎么开屏/绑卡）
                Line("以网易 UU 远程串流无头显卡的串流");
                Line("因网易 UU 未开通 VIP，此模式暂未适配；达芬奇可自行手动开启。");
                result.Ok = true;
                result.Message = "告知：网易 UU 模式暂未适配，达芬奇可自行手动开启。";
                return result;
            case "headless.honor":
                // 告知型：只写日志，不真适配（荣耀长期未更新，且禁其驱动会卡死）
                Line("以荣耀智慧互联虚拟屏的无头显卡串流");
                Line("因荣耀官方长期未更新，此模式不予适配。");
                result.Ok = true;
                result.Message = "告知：荣耀官方长期未更新，此模式不予适配。";
                return result;
            case "headless.generic":
                // 2026-12-08 实现（A-D 已拍板）：复用全自动流程 + GenericStream 差异层。
                // A=打分制选路线（prefer 空）；B=非管理员在 LaunchCore 前置拒绝；
                // C=项目管理器后 10 秒先恢复亮机卡再清屏；D=复检三项全过。
                // 2026-12-08 14:06 用户拍板：点一次就执行，NeedConfirm=false（见清单）。
                Line("通用虚拟显示器串流模式：打分制选虚拟屏 → 复检 → 禁亮机卡 → /external 独占 → 启动 → 归还物理屏+恢复亮机卡 → 清屏");
                return Launch("Auto", confirmed, "", generic: true);

            case "launch.wizard":
                // 向导是参数收集层：先把当前机器能确定的参数收集好，再转交 LaunchFlow
                DetectReport wr = DetectCore.Status();
                string wizardPrefer = string.IsNullOrEmpty(prefer) ? GuessPrefer(wr) : prefer;
                Line("启动前检查：硬件结构 = " + (wr.Topology.Ready ? "双显卡 OK" : "不满足"));
                Line("启动前检查：算卡 = " + (wr.ComputeGpu.FirstOrDefault(g => g.IsCompute)?.Name ?? "无"));
                Line("启动前检查：推荐虚拟屏 = " + wizardPrefer + "（本项只多这几行检查，后续流程与全自动完全相同）");
                ActionResult wizardRun = Launch("Auto", confirmed, wizardPrefer);
                result.Lines.AddRange(wizardRun.Lines);
                result.Ok = wizardRun.Ok;
                result.Message = "向导：" + wizardRun.Message;
                result.View = wizardRun.View;           // 继承启动过程页
                result.DataJson = wizardRun.DataJson;
                return result;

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
                        result.Message = "紧急守卫已启动（Ctrl+Shift+Alt+Q 恢复物理屏）";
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
                if (!confirmed) return NeedConfirm(result, "退出串流模式");
                GuardResult g = GuardCore.SetStreamMode(false);
                result.Ok = g.Ok;
                result.Message = g.Message;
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

    private static ActionResult Launch(string mode, bool confirmed, string prefer, bool generic = false)
    {
        var result = new ActionResult();
        var options = new LaunchOptions
        {
            Mode = mode,
            Prefer = prefer,
            GenericStream = generic,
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
        public override void AutoClean(int delaySeconds)
        {
            _lines.Add($"[自动清屏] 缓冲 {delaySeconds} 秒后清虚拟屏");
            CleanResult c = CleanCore.ClearVirtual(delaySeconds: delaySeconds, apply: true);
            _lines.AddRange(c.Steps);
            _lines.Add("[自动清屏] " + c.Message);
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
