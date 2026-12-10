using Wbh.Core.Hardware;

namespace Wbh.Core.Detect;

/// <summary>
/// 检测总入口。六条判据、型号优先级、绑卡验证全部在这一个流水线里完成，
/// CLI 与 GUI 都只消费 DetectReport，不许各自拼判据。
///
/// 判据逐条等价 common.ps1 / detect.ps1 第 6 步；
/// 取数分工：SetupAPI 认卡、GDI 判出屏、WMI 只补状态与问题码。
/// </summary>
public static class DetectCore
{
    public static DetectReport Status()
    {
        var report = new DetectReport();

        List<SetupAdapter> adapters = HardwareScan.EnumerateDisplayAdapters();
        List<ActiveOutput> outputs = HardwareScan.EnumerateActiveOutputs();

        // WMI 只作辅助补问题码；失败返回空表，不阻断主判据
        var wmiById = new Dictionary<string, WmiDeviceInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (WmiDeviceInfo w in HardwareScan.QueryWmiStatus())
        {
            if (!string.IsNullOrEmpty(w.PnpDeviceId)) wmiById.TryAdd(w.PnpDeviceId, w);
        }

        report.Topology = BuildTopology(adapters, outputs);
        report.Resolve = ConfigFinder.FindResolveExe();
        report.MttConfig = ConfigFinder.FindMttConfig();
        report.ZakoConfig = ConfigFinder.FindZakoConfig();
        report.Python = ConfigFinder.FindPython();
        report.IsAdmin = ConfigFinder.IsAdmin();

        ScanAdapters(report, adapters, outputs, wmiById);
        report.PhysRes = FirstPhysicalResolution(outputs);

        // 2026-12-08 用户要求：检测网易 UU 远程串流栈（安装 / 进程 / 驱动启用）。
        // 荣耀按用户 13:25 拍板不做（属屏幕共享/多屏协同，与本工具箱无关）。
        // 只读，复用上面已取的 adapters / wmiById / report.VirtualDevs，不重复扫描硬件。
        ScanRemoteStacks(report, adapters, wmiById);

        // 驱动模式 WDDM/TCC：nvidia-smi 实测 + 注册表辅助（不靠 GDI 反推）
        DriverModeCore.Fill(report.ComputeGpu);

        // 虚拟设备角色标注：微软基础显示适配器不是本方案的 VDD，必须明确标出。
        // 注意：Honor 虚拟显示设备是 INDIRECTDSP 类（荣耀自己的 IddCx），不在 ROOT\DISPLAY
        // 显示适配器里，本就不进 VirtualDevs（进去会污染 MTT/Zako 判据）。对它的安全警告
        // 放在 GUI 主界面提示条，不在这里硬塞进虚拟驱动列表。
        foreach (VirtualDeviceInfo v in report.VirtualDevs)
        {
            bool msBasic = v.Name.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase)
                           || v.Name.Contains("Microsoft 基本显示", StringComparison.Ordinal);
            v.IsMicrosoftBasic = msBasic;
            v.Role = msBasic ? "MicrosoftBasic"
                   : v.Kind == "MTT" ? "MTT"
                   : v.Kind == "Zako" ? "Zako"
                   : "ThirdParty";
        }

        // 达芬奇订阅激活（两级判据）+ 多显卡门禁
        bool multiGpu = report.Topology.DisplayGpus.Count > 0 && report.ComputeGpu.Any(g => g.IsCompute);
        report.License = LicenseCore.Detect(report.Resolve, multiGpu);

        // OpenGL 落点（2026-12-09）：用唯一判据 JudgeGl + 实测固化值，
        // 主页状态与检测中心概览共用这一份，不各自读日志。
        report.GlContext = GlContextSnapshot(report.Topology.ComputeGpus);
        // 当前会话实时快照（2026-12-09）：与历史落点分开呈现，手动启动标注 observe-only。
        report.Health = ResolveHealthCore.Snapshot(report.Topology.ComputeGpus);

        ApplyVerdict(report);
        BuildMissing(report);
        return report;
    }

    /// <summary>
    /// GL 落点唯一判据：达芬奇日志解析出的设备名 + 本机算卡列表 → 是否落算卡 + 人话文案。
    /// 2026-12-09 从 LaunchCore 私有方法提取到此处（判据进核心，GUI/CLI/启动流程共用一份）。
    /// 判据沿用实测：算卡短名匹配；NVIDIA 且非 AMD/Intel 兜底。
    /// </summary>
    public static (bool OnCompute, string Human) JudgeGl(string glDevice, List<string> computeGpus)
    {
        if (string.IsNullOrEmpty(glDevice))
            return (false, "还没读到 OpenGL 落点");

        // 2026-12-10 20:58 事故后新增（总纲附录 I）：先排除软件/映射层假 GL。
        // 假 GL 名字形如 "Microsoft Corporation D3D12 (NVIDIA Tesla V100-SXM2-16GB)"——
        // 里面含算卡型号，旧判据只看 Contains → 误判 onCompute=true → 假 SUCCESS + 真 FULL。
        // 实验脚本 zako-repro.ps1:173 / mtt-repro.ps1:297 早有此判据（Microsoft/D3D12→false），
        // 产品代码漏搬，此处补齐。顺序铁律：本排除必须在下面的算卡名匹配【之前】，否则失效。
        string[] fakeLayerMarkers =
        {
            "Microsoft Corporation",       // D3D12 映射层 / WARP 的 GL_VENDOR
            "D3D12",                       // Mesa GLon12 / D3D12 映射层 renderer
            "Microsoft Basic Render Driver",
            "WARP",
            "llvmpipe",
            "SwiftShader",
            "Mesa Offscreen",
            "Software Rasterizer",
        };
        foreach (string marker in fakeLayerMarkers)
        {
            if (glDevice.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"⚠ 目前 OpenGL 落在软件/映射层（假 GL）：{glDevice}（不是算卡驱动，CUDA interop 必失败）");
            }
        }

        bool onCompute = false;
        string landedName = glDevice;
        foreach (string g in computeGpus)
        {
            string shortName = System.Text.RegularExpressions.Regex.Replace(g, @"^NVIDIA\s+", "");
            if (!string.IsNullOrEmpty(shortName) && glDevice.Contains(shortName, StringComparison.OrdinalIgnoreCase))
            {
                onCompute = true;
                landedName = g;
                break;
            }
        }
        if (!onCompute && glDevice.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            && !glDevice.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            && !glDevice.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            onCompute = true;
        }

        string human = onCompute
            ? $"✓ OpenGL 回落到计算卡（{landedName}）"
            : $"⚠ 目前 OpenGL 没有回落到计算卡，回落错误（回落到亮机卡：{glDevice}）";
        return (onCompute, human);
    }

    /// <summary>
    /// GL 落点快照：读 LaunchTiming 实测固化值（每次启动都记，成功/失败都记），
    /// 用 JudgeGl 判据生成人话。没记录时 HasRecord=false，前端显示"达芬奇未运行 / 无记录"。
    /// </summary>
    public static GlContextInfo GlContextSnapshot(List<string> computeGpus)
    {
        var info = new GlContextInfo();
        Launch.LaunchTimingRecord? timing = Launch.LaunchTiming.Get();
        if (timing is null || string.IsNullOrEmpty(timing.GlDevice))
        {
            info.Human = "达芬奇未运行 / 无记录";
            return info;
        }
        info.HasRecord = true;
        info.Device = timing.GlDevice;
        info.MeasuredAt = timing.MeasuredAt;
        (info.OnCompute, info.Human) = JudgeGl(timing.GlDevice, computeGpus);
        return info;
    }

    /// <summary>
    /// Test-TargetTopology：双显卡结构 = 带接口显示卡 + 无接口 NVIDIA 算卡。
    /// 注意"仅虚拟屏模式"下物理显示器可能离线，此时按非 NVIDIA 适配器推断显示卡。
    /// </summary>
    private static TopologyInfo BuildTopology(
        List<SetupAdapter> adapters, List<ActiveOutput> outputs)
    {
        var result = new TopologyInfo();
        var nonNvidiaNames = new List<string>();

        foreach (SetupAdapter adapter in adapters)
        {
            ActiveOutput? gdi = outputs.FirstOrDefault(
                o => HardwareScan.DeviceIdsMatch(adapter.InstanceId, o.DeviceId));

            bool active = gdi is not null && !HardwareScan.IsVirtualName(gdi.DeviceString);
            string name = gdi is not null ? gdi.DeviceString : adapter.Name;

            if (HardwareScan.IsVirtualName(name) || HardwareScan.IsVirtualName(adapter.Name))
                continue;

            bool isNvidia = name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            if (isNvidia && !active)
                result.ComputeGpus.Add(name);
            else if (active)
                result.DisplayGpus.Add(name);

            if (!isNvidia) nonNvidiaNames.Add(adapter.Name);
        }

        if (result.DisplayGpus.Count == 0 && nonNvidiaNames.Count > 0)
        {
            result.DisplayGpus.AddRange(nonNvidiaNames);
            result.Reasons.Add("物理显示器当前可能离线（仅虚拟屏模式），显示卡按适配器型号推断");
        }
        if (result.ComputeGpus.Count == 0)
            result.Reasons.Add("没找到「无物理显示接口的 NVIDIA 算力卡」（Tesla / 无接口 Quadro 这类）");
        if (result.DisplayGpus.Count == 0)
            result.Reasons.Add("没找到挂着物理显示器的显卡（AMD / Intel / NVIDIA 任意一种）");

        result.Ready = result.ComputeGpus.Count > 0 && result.DisplayGpus.Count > 0;
        if (result.Ready)
            result.Reasons.Add("满足双显卡结构：显示卡负责物理屏，算力卡负责 CUDA + OpenGL");

        return result;
    }

    /// <summary>
    /// Get-ComputeGpu + Get-VirtualDevices + 物理显示卡采集。
    /// 型号优先级：GDI DeviceString > SetupAPI DeviceDesc > 注册表 DriverDesc > 泛化 NVIDIA。
    /// SXM2 在 GDI 读不到名，必须走 SetupAPI/注册表补准确型号，绝不退回泛化名。
    /// </summary>
    private static void ScanAdapters(
        DetectReport report,
        List<SetupAdapter> adapters,
        List<ActiveOutput> outputs,
        Dictionary<string, WmiDeviceInfo> wmiById)
    {
        foreach (SetupAdapter adapter in adapters)
        {
            wmiById.TryGetValue(adapter.InstanceId, out WmiDeviceInfo? wmi);
            uint problem = wmi?.Problem ?? 0;
            string status = wmi?.Status ?? "Unknown";
            string driverDate = "";

            ActiveOutput? gdi = outputs.FirstOrDefault(
                o => HardwareScan.DeviceIdsMatch(adapter.InstanceId, o.DeviceId)
                     && !HardwareScan.IsVirtualName(o.DeviceString));

            bool active = gdi is not null;
            string gdiName = gdi?.DeviceString ?? "";
            string name;
            string nameSource;

            if (!string.IsNullOrEmpty(gdiName))
            {
                name = gdiName;
                nameSource = "gdi";
            }
            else if (!string.IsNullOrEmpty(adapter.Name)
                     && !adapter.Name.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                name = adapter.Name;
                nameSource = "setupapi_devicedesc_or_registry";
            }
            else
            {
                name = "NVIDIA";
                nameSource = "generic";
            }

            // 虚拟设备（MTT / Zako）：PNPDeviceID 含 ROOT\DISPLAY
            if (adapter.InstanceId.Contains(@"ROOT\DISPLAY", StringComparison.OrdinalIgnoreCase))
            {
                string lower = name.ToLowerInvariant();
                string kind;
                if (lower.Contains("zako")) kind = "Zako";
                else if (lower.Contains("virtual display driver") || lower.Contains("mtt")
                         || lower.Contains("mikethetech") || lower.Contains("iddcx sample")) kind = "MTT";
                else kind = "其他";

                report.VirtualDevs.Add(new VirtualDeviceInfo
                {
                    Kind = kind,
                    Name = name,
                    DriverVersion = adapter.DriverVersion,
                    InstanceId = adapter.InstanceId,
                    Status = status,
                    Problem = problem,
                });
                continue;
            }

            // 物理显示卡（任意厂商，只认 PCI\VEN_）。
            // 2026-12-08 修正1：原先只在 active（GDI 有输出）时入列，导致亮机卡被禁用后
            //   从 DisplayGpus 消失 → 实体显卡精细操作检测不到、也无法启用回来。
            //   现在：物理卡（非 NVIDIA 算卡）即使无活动输出也入列，带 Status/Problem 反映真实状态。
            // 2026-12-08 修正2（11:50 实测）：荣耀虚拟屏是 INDIRECTDSP\VIRTUALDISPLAYDRIVER，
            //   没有 ROOT\DISPLAY 前缀，之前落进"非 NVIDIA 物理卡"分支被当成亮机卡；
            //   PhysicalGpuCore 取 FirstOrDefault 正好取到它 → 启停被 PCI 硬门拒绝并报错。
            //   硬门：物理卡必须 PCI\VEN_ 前缀 + 名字不是虚拟适配器。
            bool isNvidiaPhysical = name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            bool isPciPhysical = adapter.InstanceId.StartsWith(@"PCI\VEN_", StringComparison.OrdinalIgnoreCase)
                                 && !HardwareScan.IsVirtualName(name)
                                 && !HardwareScan.IsVirtualName(adapter.Name);
            if (isPciPhysical && (active || !isNvidiaPhysical))
            {
                report.DisplayGpus.Add(new DisplayGpuInfo
                {
                    Name = name,
                    DriverVersion = adapter.DriverVersion,
                    InstanceId = adapter.InstanceId,
                    NameSource = nameSource,
                    Status = status,
                    Problem = problem,
                });

                // 2026-12-11 用户要求主页环境检测显示 ICD：复用 EnvFingerprint 的
                // 唯一 ICD 读取实现（槽位映射 + OpenGLVendorName 数组读取），不另造。
                // 每张物理卡一条，主页与检测中心共用 report.Icd 同一份数据。
                (string classKey, string icdPath, bool icdExists) =
                    EnvFingerprint.ReadIcdForInstance(adapter.InstanceId);
                report.Icd.Add(new IcdEntry
                {
                    Name = name,
                    ClassKey = classKey,
                    IcdPath = icdPath,
                    IcdExists = icdExists,
                });
            }

            // 算力卡：NVIDIA 且 GDI 无活动输出。
            // 这与 WDDM/TCC 无关 —— SXM2 的 WDDM 版同样无物理输出口。
            if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                && !HardwareScan.IsVirtualName(name))
            {
                report.ComputeGpu.Add(new GpuInfo
                {
                    Name = name,
                    InstanceId = adapter.InstanceId,
                    IsCompute = !active,
                    DriverVersion = adapter.DriverVersion,
                    DriverDate = driverDate,
                    Status = status,
                    Problem = problem,
                    NameSource = nameSource,
                });
            }
        }

        // 按 InstanceId 去重（等价 Sort-Object InstanceId -Unique）
        report.VirtualDevs = report.VirtualDevs
            .GroupBy(v => v.InstanceId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(v => v.InstanceId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Get-PhysicalResolution：首个非虚拟且分辨率&gt;0 的 GDI 输出。</summary>
    private static Resolution? FirstPhysicalResolution(List<ActiveOutput> outputs)
    {
        foreach (ActiveOutput o in outputs)
        {
            if (HardwareScan.IsVirtualName(o.DeviceString)) continue;
            if (o.Width > 0 && o.Height > 0)
            {
                return new Resolution
                {
                    Adapter = o.DeviceString,
                    Width = o.Width,
                    Height = o.Height,
                    Refresh = o.Refresh,
                };
            }
        }
        return null;
    }

    /// <summary>
    /// 网易 UU 远程串流栈检测：安装 / 进程 / 驱动启用三类（2026-12-08 用户要求）。
    /// 荣耀按用户 13:25 拍板不做（屏幕共享/多屏协同，与本工具箱无关）。
    /// 不创建虚拟屏窗口（出屏）判据：UU 走 ROOT\DISPLAY 可做但本次范围只三项；
    /// 荣耀走 IddCx 是否进 GDI 活动列表无证据，不猜。
    /// 全部只读；复用 Status() 已取好的 adapters / wmiById / report.VirtualDevs，不重复扫硬件。
    /// 进程检测集中在这一处，不在各 Core 里散落 GetProcessesByName。
    /// </summary>
    private static void ScanRemoteStacks(
        DetectReport report, List<SetupAdapter> adapters, Dictionary<string, WmiDeviceInfo> wmiById)
    {
        var uu = new RemoteStackInfo
        {
            Kind = "UU",
            Name = "网易 UU 远程串流",
            Note = "仅检测安装/进程/驱动启用；虚拟屏出屏判据未纳入本项。",
        };

        // 1) 安装：注册表卸载项（UU远程 / 网易UU / GameViewer）+ 常见目录
        uu.InstallEvidence = ConfigFinder.FindInstallEvidence(
            new[] { "UU远程", "网易UU", "UU 远程", "NetEase GameViewer", "GameViewer" },
            new[] { @"Program Files\NetEase\GameViewer", @"Program Files (x86)\NetEase\GameViewer" });
        uu.Installed = !string.IsNullOrEmpty(uu.InstallEvidence);

        // 2) 进程：GameViewer  healthd/server/service（实测本机三个在跑）
        var running = new List<string>();
        foreach (string proc in new[] { "GameViewer", "GameViewerServer", "GameViewerService", "GameViewerHealthd" })
        {
            try
            {
                if (System.Diagnostics.Process.GetProcessesByName(proc).Length > 0) running.Add(proc);
            }
            catch { /* 取进程失败不阻断检测 */ }
        }
        uu.Processes = running;

        // 3) 驱动启用：GameViewer Virtual Display Adapter（ROOT\DISPLAY，命中 VirtualDevs）
        //    复用 ScanAdapters 已建好的 VirtualDevs，不重新查 SetupAPI。
        VirtualDeviceInfo? gv = report.VirtualDevs.FirstOrDefault(
            v => v.Name.Contains("GameViewer", StringComparison.OrdinalIgnoreCase));
        if (gv is not null)
        {
            uu.DriverEnabled = gv.Enabled && gv.Problem == 0;
            uu.DriverEvidence = $"{gv.Name} · {gv.InstanceId} · {gv.Status} · Problem={gv.Problem}";
        }
        else
        {
            // VirtualDevs 没有，但 adapters 里可能仍认得到（兜底，仍用已取数据）
            SetupAdapter? a = adapters.FirstOrDefault(
                x => x.Name.Contains("GameViewer", StringComparison.OrdinalIgnoreCase));
            if (a is not null)
            {
                wmiById.TryGetValue(a.InstanceId, out WmiDeviceInfo? wmi);
                uint problem = wmi?.Problem ?? 0;
                uu.DriverEnabled = problem == 0;
                uu.DriverEvidence = $"{a.Name} · {a.InstanceId} · {wmi?.Status ?? "Unknown"} · Problem={problem}";
            }
            else
            {
                uu.DriverEvidence = "未检测到 GameViewer 虚拟显示适配器";
            }
        }

        report.RemoteStacks.Add(uu);
    }

    /// <summary>总判定：逐字照搬 detect.ps1 第 6 步的 $report.Verdict 分支树。</summary>
    private static void ApplyVerdict(DetectReport r)
    {
        bool hasCompute = r.ComputeGpu.Any(g => g.IsCompute);

        bool installedMtt = r.VirtualDevs.Any(v => v.Kind == "MTT");
        bool installedZako = r.VirtualDevs.Any(v => v.Kind == "Zako");
        bool enabledMtt = r.VirtualDevs.Any(v => v.Kind == "MTT" && v.Enabled);
        bool enabledZako = r.VirtualDevs.Any(v => v.Kind == "Zako" && v.Enabled);
        // 2026-12-08：Python 不再是门槛——Zako 控制已全部 C# P/Invoke，运行时零 Python 调用。
        // r.Python 仅作诊断参考信息显示，不参与任何 VERDICT/Ready 判定。

        r.InstallCombo = (installedMtt, installedZako) switch
        {
            (true, true) => "BOTH",
            (true, false) => "MTT-ONLY",
            (false, true) => "ZAKO-ONLY",
            _ => "NONE",
        };

        bool bothEnabled = enabledMtt && enabledZako;

        r.Verdict = !r.Topology.Ready ? "TOPOLOGY-NOT-SUPPORTED"
            : !hasCompute ? "NO-COMPUTE-GPU"
            : r.InstallCombo == "NONE" ? "NO-VDD"
            : !(enabledMtt || enabledZako) ? "NEED-ENABLE"
            : r.InstallCombo == "ZAKO-ONLY"
                ? (enabledZako ? "READY-ZAKO" : "NEED-ENABLE")
            : r.InstallCombo == "BOTH"
                ? bothEnabled ? "BOTH-ENABLED"
                    : enabledMtt ? "READY-MTT"
                    : enabledZako ? "READY-ZAKO"
                    : "NEED-ENABLE"
            : enabledMtt ? "READY-MTT"
            : enabledZako ? "READY-ZAKO"
            : "NEED-ENABLE";

        r.VerdictText = r.Verdict switch
        {
            "READY-MTT" => "可以工作：只用 MTT VDD 走达芬奇，可直接启动",
            "READY-ZAKO" => "能工作但非推荐：没装 MTT，只有 Zako。Zako 绑算卡会占用 Sunshine 的编码卡 —— 建议装 MTT 给达芬奇用，Zako 留给 Sunshine",
            "NEED-ENABLE" => "虚拟显示驱动已安装但被禁用 —— 请启用，不用重装",
            "NO-COMPUTE-GPU" => "缺少无接口的算力卡，本方案不适用这台机器",
            "NO-VDD" => "确实没装虚拟显示驱动 —— 装 MTT VDD 即可（不用为达芬奇装 Zako）",
            "BOTH-ENABLED" => "MTT 和 Zako 都装了且都启用 —— 两块同时在线会抢屏！启动流程会自动只留一块",
            "TOPOLOGY-NOT-SUPPORTED" => "不适用：机器不满足双显卡结构",
            _ => "",
        };
    }

    /// <summary>
    /// 诊断报告：DetectCore.Diagnose。把 Status 报告 + 关键证据渲染成人可读文本，
    /// 供 GUI「诊断报告」和 CLI 共用（原来 diagnose.ps1 的功能，并入本 Core）。
    /// </summary>
    public static string Diagnose() => Diagnose(Status());

    /// <summary>
    /// 纯渲染重载：接收已取好的报告，不重复跑 Status()。
    /// 检测中心页四个标签共享一次取数时用这个。
    /// </summary>
    public static string Diagnose(DetectReport r)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== 达芬奇算力卡诊断报告 ===");
        sb.AppendLine($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"管理员权限：{r.IsAdmin}");
        sb.AppendLine();
        sb.AppendLine("-- 四项结论 --");
        sb.AppendLine($"能不能用：{r.Verdict}（{r.VerdictText}）");
        sb.AppendLine($"缺什么：{(r.Missing.Count == 0 ? "NONE" : string.Join(",", r.Missing))}");
        sb.AppendLine($"count：mtt={r.MttConfig?.Count ?? "-"};zako={r.ZakoConfig?.Count ?? "-"}");
        sb.AppendLine($"安装组合：{r.InstallCombo}");
        sb.AppendLine();
        sb.AppendLine("-- 拓扑 --");
        sb.AppendLine($"ready={r.Topology.Ready}");
        sb.AppendLine($"算卡：{string.Join(" / ", r.Topology.ComputeGpus)}");
        sb.AppendLine($"显示卡：{string.Join(" / ", r.Topology.DisplayGpus)}");
        foreach (string reason in r.Topology.Reasons) sb.AppendLine("  · " + reason);
        sb.AppendLine();
        sb.AppendLine("-- 显卡 --");
        foreach (GpuInfo g in r.ComputeGpu)
            sb.AppendLine($"  {g.Name} | isCompute={g.IsCompute} | driver={g.DriverVersion} | source={g.NameSource}");
        foreach (DisplayGpuInfo d in r.DisplayGpus)
            sb.AppendLine($"  物理卡 {d.Name} | driver={d.DriverVersion} | source={d.NameSource}");
        sb.AppendLine($"物理屏：{(r.PhysRes is { } p ? $"{p.Width}x{p.Height}@{p.Refresh}Hz" : "无")}");
        sb.AppendLine();
        sb.AppendLine("-- 虚拟驱动 --");
        foreach (VirtualDeviceInfo v in r.VirtualDevs)
            sb.AppendLine($"  {v.Kind} | {v.Name} | enabled={v.Enabled} | status={v.Status}");
        sb.AppendLine($"MTT 配置：{r.MttConfig?.Path ?? "无"}（count={r.MttConfig?.Count ?? "-"}）");
        sb.AppendLine($"Zako 配置：{r.ZakoConfig?.Path ?? "无"}（count={r.ZakoConfig?.Count ?? "-"}）");
        sb.AppendLine();
        sb.AppendLine("-- 路径 --");
        sb.AppendLine($"Resolve：{(r.Resolve.Count == 0 ? "未找到" : string.Join("; ", r.Resolve))}");
        sb.AppendLine($"Python（仅供参考，运行不需要）：{r.Python ?? "未找到"}");
        return sb.ToString();
    }

    /// <summary>
    /// InspectZako：检测 Sunshine 的 Zako（只读）。原来 inspect-sunshine-zako.ps1 的功能，
    /// 并入 DetectCore。串流判据沿用 DisplaySafety（读日志尾部事件，不用进程名）。
    /// </summary>
    public static string InspectZako() => InspectZako(Status());

    /// <summary>纯渲染重载：复用已取好的报告，供检测中心页一次取数用。</summary>
    public static string InspectZako(DetectReport r)
    {
        StreamSafety safety = DisplaySafety.Check();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== Sunshine / Zako 只读诊断 ===");
        VirtualDeviceInfo? zako = r.VirtualDevs.FirstOrDefault(v => v.Kind == "Zako");
        sb.AppendLine($"Zako 设备：{(zako is null ? "未检测到" : $"{zako.Name} | enabled={zako.Enabled} | status={zako.Status}")}");
        sb.AppendLine($"Zako 配置：{r.ZakoConfig?.Path ?? "未找到"}");
        sb.AppendLine($"friendlyname：{r.ZakoConfig?.FriendlyName ?? "-"}");
        sb.AppendLine($"count：{r.ZakoConfig?.Count ?? "-"}");
        sb.AppendLine($"驱动版本：{(zako?.DriverVersion ?? "-")}");
        sb.AppendLine($"Sunshine 日志：{safety.LogPath}");
        sb.AppendLine($"串流状态：{safety.Streaming}（{safety.Reason}）");
        sb.AppendLine($"串流客户端：{(string.IsNullOrEmpty(safety.Client) ? "-" : safety.Client)}");
        sb.AppendLine($"stream-mode 标志：{State.WbhState.Exists(State.WbhState.StreamMode)}");
        return sb.ToString();
    }

    /// <summary>
    /// 主界面「环境状态」用的五项只读快照：
    ///   Sunshine 是否运行 / 是否正在用 Zako 串流 / 已配对设备 / 串流会话 / 实测黑屏耗时。
    /// 串流判据直接复用 DisplaySafety（读日志尾部事件，不靠进程名）；
    /// 配对设备读 sunshine_state.json 的 named_devices（只取有 cert 的）；
    /// 黑屏耗时取 LaunchTiming 实测固化值（来自真实启动，不是猜的）。
    /// </summary>
    public static SunshineSnapshot SunshineSnapshot()
    {
        var s = new SunshineSnapshot();

        StreamSafety safety = DisplaySafety.Check();
        s.Running = System.Linq.Enumerable.Any(System.Diagnostics.Process.GetProcessesByName("sunshine"));
        s.Streaming = safety.Streaming;
        s.StreamingReason = safety.Reason;
        s.StreamingClient = safety.Client;

        // 已配对客户端：root.named_devices[] 里有 cert 的
        string? statePath = FindSunshineStatePath();
        if (statePath is not null && File.Exists(statePath))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statePath));
                if (doc.RootElement.TryGetProperty("root", out var root)
                    && root.TryGetProperty("named_devices", out var devices))
                {
                    foreach (var d in devices.EnumerateArray())
                    {
                        string name = d.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        bool hasCert = d.TryGetProperty("cert", out var c)
                                       && c.ValueKind == System.Text.Json.JsonValueKind.String
                                       && !string.IsNullOrWhiteSpace(c.GetString());
                        if (hasCert && !string.IsNullOrEmpty(name)) s.PairedClients.Add(name);
                    }
                }
            }
            catch { /* 读不了就当无配对，不阻断界面 */ }
        }

        // 实测黑屏耗时：只有成功启动固化的值才算
        var timing = Launch.LaunchTiming.Get();
        if (timing is not null && timing.MeasuredSeconds > 0)
        {
            s.BlackSeconds = Math.Round(timing.MeasuredSeconds, 1);
            s.TimingSource = timing.MeasuredAt;
        }

        // 串流现场快照（2026-12-08 新增）：复用 SunshineApi 单一实现，只读。
        // 失败不抛、不假装成功——SessionInfoRead=false 表示这次没读到。
        (bool infoOk, var sessions, _) = Sunshine.SunshineApi.ReadSessionInfo();
        if (infoOk && sessions.Count > 0)
        {
            var live = sessions[0];
            s.SessionInfoRead = true;
            s.SessionWidth = live.Width;
            s.SessionHeight = live.Height;
            s.SessionFps = live.Fps;
            s.SessionBitrate = live.Bitrate;
            s.SessionCodec = live.Codec;
            s.SessionClient = live.ClientName;
            s.SessionUseVdd = live.UseVdd;
        }

        // OpenGL 落点（2026-12-09）：复用与 DetectReport 同一份判据/数据源，主页状态卡直接显示。
        // 算卡列表与 Status() 同一判据：BuildTopology 认出的无物理接口 NVIDIA 卡。
        TopologyInfo topoForGl = BuildTopology(
            HardwareScan.EnumerateDisplayAdapters(), HardwareScan.EnumerateActiveOutputs());
        GlContextInfo gl = GlContextSnapshot(topoForGl.ComputeGpus);
        s.GlHasRecord = gl.HasRecord;
        s.GlOnCompute = gl.OnCompute;
        s.GlHuman = gl.Human;
        s.GlDevice = gl.Device;
        s.GlMeasuredAt = gl.MeasuredAt;
        // 当前会话实时快照：用与 Status() 同一份 BuildTopology 算卡列表。
        s.Health = ResolveHealthCore.Snapshot(topoForGl.ComputeGpus);
        return s;
    }

    private static string? FindSunshineStatePath()
    {
        foreach (string? pf in new[]
        {
            Environment.GetEnvironmentVariable("ProgramFiles"),
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            Environment.GetEnvironmentVariable("ProgramData"),
        })
        {
            if (string.IsNullOrEmpty(pf)) continue;
            string root = Path.Combine(pf, "Sunshine");
            string cfg = Path.Combine(root, "config", "sunshine_state.json");
            if (File.Exists(cfg)) return cfg;
        }
        return null;
    }

    /// <summary>缺什么：顺序与 detect.ps1 的 Warn 一致。</summary>
    private static void BuildMissing(DetectReport r)
    {
        var missing = new List<string>();
        if (!r.Topology.Ready) missing.Add("TOPOLOGY");
        if (r.Resolve.Count == 0) missing.Add("RESOLVE");
        if (!r.ComputeGpu.Any(g => g.IsCompute)) missing.Add("COMPUTE-GPU");
        if (r.PhysRes is null) missing.Add("PHYS-RES");
        if (!r.VirtualDevs.Any(v => v.Kind is "MTT" or "Zako")) missing.Add("VDD");
        // Python 不再是缺失项：Zako 控制已 C# 化，运行不需要 Python（2026-12-08）
        r.Missing = missing;
    }
}
