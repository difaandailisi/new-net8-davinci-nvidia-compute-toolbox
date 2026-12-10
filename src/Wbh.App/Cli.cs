using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wbh.Core.Actions;
using Wbh.Core.Clean;
using Wbh.Core.Detect;
using Wbh.Core.Guard;
using Wbh.Core.Launch;
using Wbh.Core.State;
using Wbh.Core.Vdd;

namespace Wbh.App;

/// <summary>
/// 命令行入口。只做"把 Core 的结果打印出来"，不含任何判据计算 ——
/// 判据一律在 Wbh.Core，CLI 与 GUI 共用同一份，不许各自实现。
/// </summary>
internal static class Cli
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        // 与旧 wbh-detect.exe --json / detect.ps1 的字段名保持一致（snake_case），
        // 这样 tools/dev/compare-detect-csharp.ps1 可以直接复用同一套字段路径。
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // 中文直接输出，不要转成 \uXXXX，便于人工核对
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static int Run(string[] args)
    {
        // --save <file>：把本次命令的全部输出同时写入文件。
        // 提权场景下父进程没有控制台，Console 输出会丢，必须靠这个落盘取证。
        string? savePath = TakeOptionValue(ref args, "--save");
        StreamWriter? fileWriter = null;
        TextWriter? originalOut = null;

        if (!string.IsNullOrWhiteSpace(savePath))
        {
            try
            {
                string full = Path.GetFullPath(savePath);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // 先用局部非空变量接住，再赋给字段：避免可空流分析把 StreamWriter? 当实参
                StreamWriter created = new StreamWriter(full, append: false, new UTF8Encoding(false)) { AutoFlush = true };
                fileWriter = created;
                originalOut = Console.Out;
                Console.SetOut(created);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"无法写入 --save 文件：{ex.Message}");
                fileWriter?.Dispose();
                fileWriter = null;
            }
        }

        try
        {
            // 写操作默认 DryRun：必须显式 --apply 才真正改系统状态
            bool apply = args.Contains("--apply");
            args = args.Where(a => a != "--apply").ToArray();
            // 2026-12-08：--allow-zako 打开"没串流+Sunshine未运行时 Zako 加权"实验判据，默认关。
            bool allowZakoIdle = args.Contains("--allow-zako");
            args = args.Where(a => a != "--allow-zako").ToArray();
            // 2026-12-10：--icd 打开启动前 ICD 路由（修 FULL 的决定因素）。
            // 默认关——CLI 显式加才生效，与 --allow-zako 同样的"实验开关"策略。
            bool icdRouting = args.Contains("--icd");
            args = args.Where(a => a != "--icd").ToArray();
            string? kind = TakeOptionValue(ref args, "--kind");
            string? role = TakeOptionValue(ref args, "--role");
            string? prefer = TakeOptionValue(ref args, "--prefer");
            string? mode = TakeOptionValue(ref args, "--mode");
            int waitSeconds = TakeIntOption(ref args, "--wait", 0);
            int cleanDelay = TakeIntOption(ref args, "--clean-delay", 20);
            // 守卫参数必须在下面 positional 过滤掉 "--" 开头项之前提取，
            // 否则 --session / --host-pid 永远读不到（实测 BUG：守卫不盯宿主成孤儿）。
            bool sessionGuard = args.Contains("--session");
            args = args.Where(a => a != "--session").ToArray();
            int guardHostPid = TakeIntOption(ref args, "--host-pid", 0);

            bool json = args.Any(a => a is "--json" or "-j");
            string[] positional = args.Where(a => !a.StartsWith('-')).ToArray();
            string cmd = positional.Length > 0 ? positional[0].ToLowerInvariant() : "help";

            return cmd switch
            {
                "status" => CmdStatus(json),
                "selftest" => CmdSelfTest(json),
                "ping" => CmdPing(json),
                "caps" => CmdCaps(json),
                "probe" => CmdProbe(json),
                "whoami" => CmdWhoAmI(json),
                "log" => CmdLog(),
                "display" => CmdDisplay(positional, json, apply, kind, prefer, allowZakoIdle),
                "physical" => CmdPhysical(positional, json, apply, role),
                "launch" => CmdLaunch(json, mode ?? "Normal", waitSeconds, cleanDelay, prefer ?? "", apply, allowZakoIdle, icdRouting),
                "guard" => CmdGuard(positional, json, apply, sessionGuard, guardHostPid),
                "clean" => CmdClean(positional, json, apply),
                // 2026-12-11 新主页三个动作：复用 ActionCatalog.Execute，与 GUI 同一份逻辑
                "icd" => CmdAction("icd.recover", json, apply),
                "lcd" => CmdAction("lcd.launch", json, apply),
                "quick" => CmdAction("launch.quick", json, apply),
                "help" or "-h" or "--help" => Usage(),
                _ => UnknownCommand(cmd),
            };
        }
        finally
        {
            if (fileWriter is { } fw)
            {
                Console.SetOut(originalOut ?? TextWriter.Null);
                fw.Dispose();
            }
        }
    }

    /// <summary>取出形如 "--name value" 的选项，并从 args 中移除，避免 value 被当成子命令。</summary>
    private static string? TakeOptionValue(ref string[] args, string name)
    {
        var list = args.ToList();
        int index = list.IndexOf(name);
        if (index < 0 || index + 1 >= list.Count) return null;

        string value = list[index + 1];
        list.RemoveRange(index, 2);
        args = list.ToArray();
        return value;
    }

    private static int TakeIntOption(ref string[] args, string name, int fallback)
    {
        string? raw = TakeOptionValue(ref args, name);
        return int.TryParse(raw, out int value) ? value : fallback;
    }

    /// <summary>
    /// 执行 ActionCatalog 里的单个动作（CLI 与 GUI 共用同一份 Core 逻辑）。
    /// 写动作必须 --apply（等价 GUI 二次确认）；只读动作直接跑。
    /// </summary>
    private static int CmdAction(string id, bool json, bool apply)
    {
        var item = ActionCatalog.All.FirstOrDefault(a => a.Id == id);
        bool needConfirm = item?.NeedConfirm ?? false;
        var r = ActionCatalog.Execute(id, confirmed: !needConfirm || apply);
        if (json)
        {
            EmitJson(new
            {
                id = id,
                ok = r.Ok,
                message = r.Message,
                view = r.View,
                lines = r.Lines,
            });
        }
        else
        {
            Console.WriteLine($"== {id} ==");
            Console.WriteLine($"ok      = {r.Ok}");
            Console.WriteLine($"message = {r.Message}");
            foreach (string line in r.Lines) Console.WriteLine("   " + line);
            if (needConfirm && !apply)
                Console.WriteLine("（写操作默认未执行；确认后加 --apply）");
        }
        return r.Ok ? 0 : 1;
    }

    private static int Usage()
    {
        Console.WriteLine("wbh.exe —— 达芬奇计算卡工具箱");
        Console.WriteLine();
        Console.WriteLine("用法：");
        Console.WriteLine("  wbh.exe                       打开界面");
        Console.WriteLine("  wbh.exe status   [--json]     完整只读检测（与 detect.ps1 四项对齐）");
        Console.WriteLine("  wbh.exe selftest [--json]     IOCTL 契约静态自检（不需要驱动在场）");
        Console.WriteLine("  wbh.exe ping     [--json]     只读存活探针（无 payload）");
        Console.WriteLine("  wbh.exe caps     [--json]     查询帧通道能力（返回 32 字节结构，强判据）");
        Console.WriteLine("  wbh.exe probe    [--json]     ping + caps 组合，输出四条判据");
        Console.WriteLine("  wbh.exe whoami   [--json]     查看当前是否管理员 + Zako 接口实例数");
        Console.WriteLine("  wbh.exe log                   查看 GUI 执行日志（路径 + 最近 40 行）");
        Console.WriteLine("  wbh.exe guard    status|recover-now|stream-on|stream-off [--apply]");
        Console.WriteLine("  wbh.exe clean    virtual|reset-stuck|history [--apply]");
        Console.WriteLine("  wbh.exe icd      [--apply]     恢复 ICD（回滚备份 / 还原原厂）");
        Console.WriteLine("  wbh.exe lcd      [--apply]     启动 LCD 工具 BAT（弹 UAC）");
        Console.WriteLine("  wbh.exe quick    [--json]      路线A一键启动：只改ICD+启动，不碰屏（一点即走，无需 --apply）");
        Console.WriteLine("  wbh.exe launch   [--mode Normal|Auto|AutoClean|Preview|Headless]");
        Console.WriteLine("                   [--wait 秒] [--clean-delay 秒] [--prefer MTT|Zako]");
        Console.WriteLine("  wbh.exe display  plan|safety|bind|unbind|setres");
        Console.WriteLine("                   [--apply] [--kind MTT|Zako] [--prefer MTT|Zako]");
        Console.WriteLine("  wbh.exe physical status|enable|disable [--role display|compute] [--apply]");
        Console.WriteLine("                   实体显卡只读检测/启停；达芬奇运行中拒绝禁用");
        Console.WriteLine("  --allow-zako              没串流+Sunshine未运行时给 Zako 加权（实验，默认关）");
        Console.WriteLine("                   注意：写操作默认 DryRun，必须显式 --apply 才执行");
        Console.WriteLine();
        Console.WriteLine("通用选项：");
        Console.WriteLine("  --json                        以 JSON 输出，便于脚本比对");
        Console.WriteLine("  --save <文件路径>             同时把输出写入文件（提权/无控制台时取证用）");
        Console.WriteLine();
        Console.WriteLine("退出码：0=成功 1=设备不可用/判据不通过 2=用法错误");
        return 0;
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"未知命令：{cmd}");
        Usage();
        return 2;
    }

    // ---------- status：完整只读检测 ----------

    private static int CmdStatus(bool json)
    {
        DetectReport report = DetectCore.Status();

        if (json)
        {
            EmitJson(report);
            return 0;
        }

        string missing = report.Missing.Count == 0 ? "NONE" : string.Join(",", report.Missing);
        string target = report.ComputeGpu.FirstOrDefault(g => g.IsCompute)?.Name ?? "";
        string mttFn = report.MttConfig?.FriendlyName ?? "";
        string zakoFn = report.ZakoConfig?.FriendlyName ?? "";

        // PowerShell 的 -match [regex]::Escape(target) 即字面包含
        bool mttBound = !string.IsNullOrEmpty(mttFn) && !string.IsNullOrEmpty(target) && mttFn.Contains(target);
        bool zakoBound = !string.IsNullOrEmpty(zakoFn) && !string.IsNullOrEmpty(target) && zakoFn.Contains(target);

        Console.WriteLine("== 达芬奇计算卡检测（只读）==");
        Console.WriteLine("---- 四项结论 ----");
        Console.WriteLine($"能不能用 : {report.Verdict}");
        Console.WriteLine($"缺什么   : {missing}");
        Console.WriteLine($"count    : mtt={report.MttConfig?.Count ?? "-"};zako={report.ZakoConfig?.Count ?? "-"}");
        Console.WriteLine($"绑卡     : target=[{target}];mtt=[{mttFn}]({(mttBound ? "BOUND" : "NO")});" +
                          $"zako=[{zakoFn}]({(zakoBound ? "BOUND" : "NO")})");
        Console.WriteLine($"判定说明 : {report.VerdictText}");
        Console.WriteLine();
        Console.WriteLine("---- 硬件 ----");
        Console.WriteLine($"拓扑     : ready={report.Topology.Ready}; " +
                          $"compute=[{string.Join(", ", report.Topology.ComputeGpus)}]; " +
                          $"display=[{string.Join(", ", report.Topology.DisplayGpus)}]");
        foreach (GpuInfo g in report.ComputeGpu)
        {
            Console.WriteLine($"  GPU     : {g.Name} | isCompute={g.IsCompute} | driver={g.DriverVersion} | source={g.NameSource}");
        }
        foreach (DisplayGpuInfo d in report.DisplayGpus)
        {
            Console.WriteLine($"  物理卡  : {d.Name} | driver={d.DriverVersion} | source={d.NameSource}");
        }
        if (report.PhysRes is { } res)
            Console.WriteLine($"物理屏   : {res.Width}x{res.Height} @ {res.Refresh}Hz ({res.Adapter})");
        Console.WriteLine($"安装组合 : {report.InstallCombo}");
        foreach (VirtualDeviceInfo v in report.VirtualDevs)
            Console.WriteLine($"  VDD     : {v.Kind} | {v.Name} | enabled={v.Enabled} | status={v.Status}");
        Console.WriteLine($"达芬奇   : {(report.Resolve.Count == 0 ? "未找到" : string.Join("; ", report.Resolve))}");
        Console.WriteLine($"Python   : {report.Python ?? "未找到"}");
        Console.WriteLine($"管理员   : {report.IsAdmin}");
        return 0;
    }

    // ---------- selftest ----------

    private static int CmdSelfTest(bool json)
    {
        IReadOnlyList<CheckItem> items = VddSelfTest.Run();
        int passed = items.Count(i => i.Passed);

        if (json)
        {
            EmitJson(new
            {
                command = "selftest",
                total = items.Count,
                passed,
                allPassed = passed == items.Count,
                items = items.Select(i => new { name = i.Name, passed = i.Passed, expected = i.Expected, actual = i.Actual }),
            });
        }
        else
        {
            Console.WriteLine("== IOCTL 契约静态自检（无需驱动）==");
            foreach (CheckItem item in items)
            {
                string mark = item.Passed ? "PASS" : "FAIL";
                Console.WriteLine($"[{mark}] {item.Name}  expected={item.Expected} actual={item.Actual}");
            }
            Console.WriteLine();
            Console.WriteLine($"结果: {passed}/{items.Count} PASS");
        }

        return passed == items.Count ? 0 : 1;
    }

    // ---------- ping ----------

    private static int CmdPing(bool json)
    {
        VddProbeResult r = ZakoVddControl.Ping();
        PrintSingle("ping", r, json);
        return r.IsOk ? 0 : 1;
    }

    // ---------- caps ----------

    private static int CmdCaps(bool json)
    {
        VddProbeResult r = ZakoVddControl.QueryFrameChannelCaps();
        PrintSingle("caps", r, json);
        return r.IsOk ? 0 : 1;
    }

    // ---------- probe：四条判据 ----------

    private static int CmdProbe(bool json)
    {
        VddProbeResult ping = ZakoVddControl.Ping();
        VddProbeResult caps = ZakoVddControl.QueryFrameChannelCaps();

        // 判据 ①：DeviceIoControl 返回 true
        bool c1 = ping.IsOk || caps.IsOk;
        // 判据 ②：返回内容长度符合契约（PING 要求 0；CAPS 要求 32）
        bool c2 = ping.IsOk && ping.BytesReturned == 0
                  || caps.IsOk && caps.BytesReturned == VddContract.VddFrameChannelCapsSize;
        // 判据 ③：返回结构里已知固定字段对得上（Size=32 且 Version=1）
        bool c3 = caps.IsOk
                  && caps.CapsSize == VddContract.VddFrameChannelCapsSize
                  && caps.CapsVersion == VddContract.FrameChannelCapsVersion;

        bool allPassed = c1 && c2 && c3;

        if (json)
        {
            EmitJson(new
            {
                command = "probe",
                allPassed,
                criteria = new
                {
                    ioctlReturnedTrue = c1,
                    byteCountMatchesContract = c2,
                    knownFieldMatches = c3,
                },
                ping = Project(ping),
                caps = Project(caps),
            });
        }
        else
        {
            Console.WriteLine("== ZakoVDD 控制接口探活 ==");
            Console.WriteLine($"[{(c1 ? "PASS" : "FAIL")}] 判据① DeviceIoControl 返回 true");
            Console.WriteLine($"[{(c2 ? "PASS" : "FAIL")}] 判据② 返回长度符合契约（PING=0 / CAPS=32）");
            Console.WriteLine($"[{(c3 ? "PASS" : "FAIL")}] 判据③ 已知固定字段对得上（Size=32 且 Version=1）");
            Console.WriteLine();
            Console.WriteLine($"-- ping: status={ping.Status} bytes={ping.BytesReturned} err={ping.Win32Error}");
            Console.WriteLine($"   {ping.Message}");
            Console.WriteLine($"-- caps: status={caps.Status} bytes={caps.BytesReturned} err={caps.Win32Error}");
            if (caps.IsOk)
            {
                Console.WriteLine($"   size={caps.CapsSize} version={caps.CapsVersion} flags=0x{caps.CapsFlags:X} " +
                                  $"maxSlots={caps.CapsMaxSharedSlots} metadataSize={caps.CapsMetadataSize}");
            }
            Console.WriteLine($"   {caps.Message}");
            Console.WriteLine();
            Console.WriteLine($"结果: {(allPassed ? "ALL PASS" : "NOT PASSED")}");
        }

        return allPassed ? 0 : 1;
    }

    // ---------- clean：清虚拟屏 / 清残留 / 启动历史 ----------

    private static int CmdClean(string[] positional, bool json, bool apply)
    {
        string verb = positional.Length > 1 ? positional[1].ToLowerInvariant() : "status";

        if (verb == "history")
        {
            IReadOnlyList<string> rows = CleanCore.History();
            if (json)
            {
                EmitJson(new { command = "history", count = rows.Count, rows });
            }
            else
            {
                Console.WriteLine("== 启动历史 ==");
                if (rows.Count == 0) Console.WriteLine("（暂无记录）");
                foreach (string row in rows) Console.WriteLine(row);
            }
            return 0;
        }

        CleanResult result = verb switch
        {
            "virtual" or "clear-virtual" => CleanCore.ClearVirtual(delaySeconds: 0, apply: apply),
            "reset-stuck" => CleanCore.ResetStuck(apply),
            "status" => new CleanResult
            {
                Ok = true,
                Message = $"historyCount={CleanCore.History().Count}",
            },
            _ => new CleanResult { Ok = false, Message = $"未知 clean 子命令：{verb}" },
        };

        if (json)
        {
            EmitJson(result);
        }
        else
        {
            Console.WriteLine("== 清理 ==");
            Console.WriteLine($"ok      = {result.Ok}");
            Console.WriteLine($"message = {result.Message}");
            foreach (string step in result.Steps) Console.WriteLine("  - " + step);
        }
        return result.Ok ? 0 : 1;
    }

    // ---------- guard：紧急守卫 / 串流模式 ----------

    /// <summary>guard watchdog &lt;hostPid&gt;：解析宿主 PID 后调用 GuardCore.RunWatchdog。</summary>
    private static GuardResult RunWatchdogCli(string[] positional)
    {
        int hostPid = positional.Length > 2 && int.TryParse(positional[2], out int p) ? p : 0;
        if (hostPid <= 0)
            return new GuardResult { Ok = false, Message = "watchdog 需要宿主 PID：wbh.exe guard watchdog <pid>" };
        return GuardCore.RunWatchdog(hostPid);
    }

    private static int CmdGuard(string[] positional, bool json, bool apply, bool sessionGuard = false, int guardHostPid = 0)
    {
        string verb = positional.Length > 1 ? positional[1].ToLowerInvariant() : "status";

        GuardResult result = verb switch
        {
            // recover-now 会杀达芬奇并恢复物理屏，属于高副作用：必须 --apply
            "recover" or "recover-now" => apply
                ? GuardCore.RecoverNow()
                : new GuardResult
                {
                    Ok = true,
                    Message = "[DryRun] 将执行：杀 Resolve + DisplaySwitch /extend + 按串流保护清理 Zako/MTT。加 --apply 才执行。",
                },
            // watch：热键守卫，长期阻塞。Ctrl+Shift+Alt+X 恢复物理屏。
            // --session：启动流程拉起的会话守卫，达芬奇退出且无任务 30 秒后自退（避免孤儿常驻）。
            // --host-pid <pid>：启动流程传入宿主 PID，宿主一消失守卫立刻自退（强关窗口兜底）。
            // 两者都不带：菜单手动开启的常驻守卫，只能靠热键/guard.off 退出。
            "watch" => GuardCore.RunHotkeyGuard(
                persist: !sessionGuard,
                idleExitSeconds: 30,
                hostPid: guardHostPid),
            // watchdog：看门狗，长期阻塞。宿主进程消失就清掉守卫标志后退出，杜绝孤儿守卫。
            // 参数：wbh.exe guard watchdog <hostPid>
            "watchdog" => RunWatchdogCli(positional),
            "stream-on" => apply
                ? GuardCore.SetStreamMode(true)
                : new GuardResult { Ok = true, Message = "[DryRun] 将开启串流模式。加 --apply 才执行。" },
            "stream-off" => apply
                ? GuardCore.SetStreamMode(false)
                : new GuardResult { Ok = true, Message = "[DryRun] 将关闭串流模式。加 --apply 才执行。" },
            "status" => new GuardResult
            {
                Ok = true,
                Message = $"streamMode={Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.StreamMode)}; " +
                          $"launchActive={Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.LaunchActive)}; " +
                          $"zakoFlag={Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.ZakoActive)}; " +
                          $"mttFlag={Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.MttActive)}",
            },
            _ => new GuardResult { Ok = false, Message = $"未知 guard 子命令：{verb}" },
        };

        if (json)
        {
            EmitJson(result);
        }
        else
        {
            Console.WriteLine("== 守卫 ==");
            Console.WriteLine($"ok      = {result.Ok}");
            Console.WriteLine($"message = {result.Message}");
            foreach (string step in result.Steps) Console.WriteLine("  - " + step);
        }
        return result.Ok ? 0 : 1;
    }

    // ---------- launch：参数化启动 ----------

    private static int CmdLaunch(bool json, string mode, int waitSeconds, int cleanDelay, string prefer,
                                 bool apply, bool allowZakoIdle = false, bool icdRouting = false)
    {
        var options = new LaunchOptions
        {
            Mode = mode,
            WaitSeconds = waitSeconds,
            CleanDelaySeconds = cleanDelay,
            Prefer = prefer,
            AllowZakoIdle = allowZakoIdle,
            IcdRouting = icdRouting,
        };

        // 真实启动会切屏、启动达芬奇，属于高副作用动作：
        // CLI 必须显式 --apply 才执行，否则只预览参数与模式解析。
        LaunchResult result;
        if (apply)
        {
            result = LaunchCore.Run(options, new CliLaunchHooks());
        }
        else
        {
            result = new LaunchResult
            {
                Verdict = "DRY-RUN",
                WaitLimit = LaunchTiming.Resolve(waitSeconds).Seconds,
                WaitSource = LaunchTiming.Resolve(waitSeconds).Source,
                Message = $"模式={mode}、Auto={options.Auto}、NoAutoClean={options.NoAutoClean}、Preview={options.Preview}、" +
                          $"IcdRouting={options.IcdRouting}；未改动系统。确认后加 --apply 才会真正启动。",
            };
        }

        if (json)
        {
            EmitJson(result);
        }
        else
        {
            Console.WriteLine("== 启动 ==");
            Console.WriteLine($"mode         = {mode}");
            Console.WriteLine($"verdict      = {result.Verdict}");
            Console.WriteLine($"waitLimit    = {result.WaitLimit}（{result.WaitSource}）");
            Console.WriteLine($"message      = {result.Message}");
            foreach (string line in result.Log) Console.WriteLine("  " + line);
        }
        return 0;
    }

    // ---------- display：一键配屏 / 解绑 / 分辨率 ----------

    private static int CmdDisplay(string[] positional, bool json, bool apply, string? kind, string? prefer, bool allowZakoIdle = false)
    {
        string verb = positional.Length > 1 ? positional[1].ToLowerInvariant() : "plan";

        if (verb == "plan")
        {
            DisplayPlan plan = DisplayCore.Plan(prefer ?? "", allowZakoIdle);
            if (json)
            {
                EmitJson(plan);
            }
            else
            {
                Console.WriteLine("== 一键配屏决策（DryRun，不改系统）==");
                Console.WriteLine($"ok       = {plan.Ok}");
                Console.WriteLine($"target   = {plan.Target}");
                Console.WriteLine($"compute  = {plan.Compute}");
                Console.WriteLine($"needRestart = {plan.NeedRestart}");
                foreach (string action in plan.Actions) Console.WriteLine("  - " + action);
            }
            return plan.Ok ? 0 : 1;
        }

        if (verb == "safety")
        {
            StreamSafety safety = DisplaySafety.Check();
            if (json)
            {
                EmitJson(safety);
            }
            else
            {
                Console.WriteLine("== 串流安全门 ==");
                Console.WriteLine($"streaming     = {safety.Streaming}");
                Console.WriteLine($"canTouchZako  = {safety.CanTouchZako}");
                Console.WriteLine($"client        = {safety.Client}");
                Console.WriteLine($"logPath       = {safety.LogPath}");
                Console.WriteLine($"reason        = {safety.Reason}");
            }
            return 0;
        }

        if (verb == "setres")
        {
            if (positional.Length < 4 || !int.TryParse(positional[2], out int w) || !int.TryParse(positional[3], out int h))
            {
                Console.Error.WriteLine("用法：wbh.exe display setres <宽> <高> [--apply]");
                return 2;
            }
            PrintDisplayResult(DisplayCore.SetRes(w, h, apply), json, apply);
            return 0;
        }

        if (verb == "unbind")
        {
            PrintDisplayResult(DisplayCore.Unbind(kind ?? "Zako", apply), json, apply);
            return 0;
        }

        if (verb is "bind" or "apply")
        {
            PrintDisplayResult(DisplayCore.ApplyPlan(prefer ?? "", apply, allowZakoIdle), json, apply);
            return 0;
        }

        Console.Error.WriteLine($"未知 display 子命令：{verb}");
        return 2;
    }

    /// <summary>
    /// 实体显卡（亮机卡/算卡）启停与只读检测。判据全在 PhysicalGpuCore，CLI 只打印。
    /// 2026-12-08 新增：GUI 的「实体显卡精细操作」6 动作对应的 CLI 入口。
    /// 写操作（enable/disable）必须显式 --apply，与 GUI 二次确认等价。
    /// </summary>
    private static int CmdPhysical(string[] positional, bool json, bool apply, string? role)
    {
        string verb = positional.Length > 1 ? positional[1].ToLowerInvariant() : "status";
        string targetRole = string.IsNullOrEmpty(role) ? "display" : role;

        if (!targetRole.Equals("display", StringComparison.OrdinalIgnoreCase)
            && !targetRole.Equals("compute", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"未知角色：{targetRole}（应为 display 或 compute）");
            return 2;
        }

        PhysicalGpuCore.GpuOpResult result = verb switch
        {
            "status" => PhysicalGpuCore.Status(targetRole),
            "enable" => apply ? PhysicalGpuCore.Enable(targetRole) : DryRunPhysical("启用", targetRole),
            "disable" => apply ? PhysicalGpuCore.Disable(targetRole) : DryRunPhysical("禁用", targetRole),
            _ => new PhysicalGpuCore.GpuOpResult { Ok = false, Message = $"未知 physical 子命令：{verb}" },
        };

        if (verb is not ("status" or "enable" or "disable")) return 2;

        if (json)
        {
            EmitJson(result);
        }
        else
        {
            Console.WriteLine("== 实体显卡操作 ==");
            Console.WriteLine($"role          = {targetRole}");
            Console.WriteLine($"ok            = {result.Ok}");
            Console.WriteLine($"blockedByResolve = {result.BlockedByResolve}");
            Console.WriteLine($"message       = {result.Message}");
            foreach (string step in result.Steps) Console.WriteLine("  - " + step);
            if (!apply && verb is "enable" or "disable")
                Console.WriteLine("（DryRun，未改动系统；确认无误后加 --apply 才会真正执行）");
        }
        return result.Ok ? 0 : 1;
    }

    private static PhysicalGpuCore.GpuOpResult DryRunPhysical(string verb, string role) => new()
    {
        Ok = true,
        Message = $"[DryRun] 将{verb}物理显卡（role={role}）；加 --apply 才会真正执行",
    };

    private static void PrintDisplayResult(DisplayResult result, bool json, bool apply)
    {
        if (json)
        {
            EmitJson(result);
            return;
        }

        Console.WriteLine($"ok            = {result.Ok}");
        Console.WriteLine($"dryRun        = {result.DryRun}");
        Console.WriteLine($"blockedByStream = {result.BlockedByStream}");
        Console.WriteLine($"message       = {result.Message}");
        foreach (string step in result.Steps) Console.WriteLine("  - " + step);
        if (!string.IsNullOrEmpty(result.SafetyReason))
            Console.WriteLine($"安全门        = {result.SafetyReason}");

        if (!apply)
            Console.WriteLine("（未改动系统；确认无误后加 --apply 才会真正执行）");
    }

    // ---------- whoami：提权状态自查 ----------

    /// <summary>查看 GUI 执行日志：路径 + 最近 40 行。诊断"卡死/没反应"用。</summary>
    private static int CmdLog()
    {
        string appdata = Environment.GetEnvironmentVariable("APPDATA") ?? Path.GetTempPath();
        string logFile = Path.Combine(appdata, "wbh", "logs", "wbh_gui_current.log");
        Console.WriteLine("== GUI 执行日志 ==");
        Console.WriteLine($"path = {logFile}");
        if (!File.Exists(logFile))
        {
            Console.WriteLine("（尚无日志文件：启动一次 GUI 后生成）");
            return 0;
        }
        Console.WriteLine($"size = {new FileInfo(logFile).Length} bytes");
        Console.WriteLine("---- 最近 40 行 ----");
        try
        {
            string[] lines = File.ReadAllLines(logFile, Encoding.UTF8);
            foreach (string line in lines.Skip(Math.Max(0, lines.Length - 40)))
                Console.WriteLine(line);
        }
        catch (Exception ex)
        {
            Console.WriteLine("读取失败：" + ex.Message);
            return 1;
        }
        return 0;
    }

    private static int CmdWhoAmI(bool json)
    {
        WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        bool isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);

        (List<string> paths, VddProbeStatus status, int win32Error) = ZakoVddControl.FindInterfacePaths();

        if (json)
        {
            EmitJson(new
            {
                command = "whoami",
                user = identity.Name,
                isAdmin,
                zakoInterfaceStatus = status.ToString(),
                zakoInstanceCount = paths.Count,
                zakoWin32Error = win32Error,
                hint = isAdmin
                    ? "管理员权限就绪，可运行 probe。"
                    : "当前不是管理员：CreateFile 会因 DACL 返回 err=5，请从“以管理员身份运行”的终端重试。",
            });
        }
        else
        {
            Console.WriteLine("== 运行身份自查 ==");
            Console.WriteLine($"user              = {identity.Name}");
            Console.WriteLine($"isAdmin           = {isAdmin}");
            Console.WriteLine($"zakoInterface     = {status}");
            Console.WriteLine($"zakoInstanceCount = {paths.Count}");
            Console.WriteLine($"zakoWin32Error    = {win32Error}");
            Console.WriteLine();
            Console.WriteLine(isAdmin
                ? "管理员权限就绪，可运行 probe。"
                : "当前不是管理员：CreateFile 会因 DACL 返回 err=5，请从“以管理员身份运行”的终端重试。");
        }

        return 0;
    }

    // ---------- 输出辅助 ----------

    private static void PrintSingle(string command, VddProbeResult r, bool json)
    {
        if (json)
        {
            EmitJson(new { command, result = Project(r) });
            return;
        }

        Console.WriteLine($"== {command} ==");
        Console.WriteLine($"status        = {r.Status}");
        Console.WriteLine($"isOk          = {r.IsOk}");
        Console.WriteLine($"devicePath    = {(string.IsNullOrEmpty(r.DevicePath) ? "(none)" : r.DevicePath)}");
        Console.WriteLine($"ioctlCode     = 0x{r.IoctlCode:X8}");
        Console.WriteLine($"bytesReturned = {r.BytesReturned}");
        Console.WriteLine($"win32Error    = {r.Win32Error}");
        if (command == "caps" && r.IsOk)
        {
            Console.WriteLine($"caps.size          = {r.CapsSize}");
            Console.WriteLine($"caps.version       = {r.CapsVersion}");
            Console.WriteLine($"caps.flags         = 0x{r.CapsFlags:X8}");
            Console.WriteLine($"caps.maxSharedSlots= {r.CapsMaxSharedSlots}");
            Console.WriteLine($"caps.metadataSize  = {r.CapsMetadataSize}");
        }
        Console.WriteLine($"message       = {r.Message}");
    }

    private static object Project(VddProbeResult r) => new
    {
        status = r.Status.ToString(),
        statusCode = (int)r.Status,
        isOk = r.IsOk,
        devicePath = r.DevicePath,
        ioctlCode = $"0x{r.IoctlCode:X8}",
        bytesReturned = r.BytesReturned,
        win32Error = r.Win32Error,
        caps = r.IsOk && r.IoctlCode == VddContract.IoctlVddQueryFrameChannelCaps
            ? new
            {
                size = r.CapsSize,
                version = r.CapsVersion,
                flags = r.CapsFlags,
                maxSharedSlots = r.CapsMaxSharedSlots,
                metadataSize = r.CapsMetadataSize,
            }
            : null,
        message = r.Message,
    };

    private static void EmitJson(object payload)
        => Console.WriteLine(JsonSerializer.Serialize(payload, JsonOpts));
}
