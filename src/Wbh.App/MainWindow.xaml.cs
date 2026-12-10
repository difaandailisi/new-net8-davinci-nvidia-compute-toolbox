using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Wbh.Core.Actions;

namespace Wbh.App;

/// <summary>
/// WebView2 宿主。只负责三件事：
///   1. 用虚拟主机名映射把 toolbox.local 指到 AppContext.BaseDirectory 下的真实 html（不用 file://）
///   2. 收到 JS 的纯字符串消息（ready / act:动作Id），反序列化成 string 后交给 ActionCatalog
///   3. 把 ActionCatalog 的清单和执行结果注入回页面
///
/// 这里没有任何功能判据、没有任何按钮清单——全在 Core 的 ActionCatalog。
/// </summary>
public partial class MainWindow : Window
{
    private bool _catalogInjected;
    private bool _closing;

    /// <summary>
    /// 启动进度实时推送出口。LaunchCore 的 L() 每写一行就调 hooks.Log；
    /// HostLaunchHooks.Log 再转到这里，把这一行立刻推到前端实时日志，
    /// 不再等整个流程结束才一次性灌入（用户反馈启动 90 秒里实时日志一片空白）。
    /// 静态入口：Core 在线程池里跑、拿不到 MainWindow 实例，由 App 层钩子间接调用。
    /// CLI 路径不注册（保持 null），自动静默。
    /// </summary>
    internal static Action<string>? LiveLogSink;

    // 二次确认状态机。权威来源是 ActionCatalog 清单的 NeedConfirm 字段——
    // GUI 不另建"哪些动作只读"白名单（那份白名单曾和清单不一致，导致点第二次没执行）。
    private readonly object _confirmLock = new();
    private string? _pendingConfirmId;
    private DateTime _pendingConfirmTime;
    private readonly HashSet<string> _executingIds = new(StringComparer.Ordinal);

    public MainWindow()
    {
        // 启动时即落一条，保证日志文件马上存在（不用等操作发生）
        GuiLog.Bridge("GUI started pid=" + Environment.ProcessId);
        InitializeComponent();

        // 窗口图标：从 exe 同目录加载（XAML Icon Pack URI 在 SDK 项目里易找不到资源）
        try
        {
            // WPF 对 PIL 生成的 .ico 解码不稳，用 PNG 作图标源（WPF 原生支持）
            string png = Path.Combine(AppContext.BaseDirectory, "logo.png");
            if (File.Exists(png))
                Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri(png));
        }
        catch (Exception ex) { GuiLog.Error("(startup)", "window-icon", ex.Message); }
        // ContentRendered：WPF 控件已完成布局，WebView2 此时初始化最稳。
        // Loaded 时 EnsureCoreWebView2Async 后立即 Navigate 在实测中会丢导航。
        ContentRendered += MainWindow_ContentRendered;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        LiveLogSink = null; // 停止实时推送，避免关闭竞态里再碰 WebView2
        // 宿主窗口关闭时通知守卫收尾（看门狗会在独立进程兜底）
        try { Wbh.Core.State.WbhState.Write(Wbh.Core.State.WbhState.EmergencyStop, "1"); }
        catch { /* 关闭时不抛异常 */ }
    }

    private async void MainWindow_ContentRendered(object? sender, EventArgs e)
    {
        try
        {
            // 用绝对路径拼，不依赖当前工作目录（提权后 UAC 可能把 CurrentDirectory 重置到 System32）
            string baseDir = AppContext.BaseDirectory;
            string toolboxDir = Path.Combine(baseDir, "toolbox");
            // 交付主文件用中文名；index.html 是它的英文别名副本，规避中文 URL 编码问题
            string htmlPath = Path.Combine(toolboxDir, "GUI原型.html");

            if (!File.Exists(htmlPath))
            {
                MessageBox.Show($"找不到界面文件：{htmlPath}\n请确认 toolbox\\GUI原型.html 与 exe 同目录。",
                    "工具箱", MessageBoxButton.OK, MessageBoxImage.Error);
                Close();
                return;
            }

            // WebView2 需目标机有 Evergreen Runtime（Win10/11 多数自带，非 100%）
            // 关键：用独立 userData 目录 + 自定义环境选项（复刻旧脚本版验证过的方式）。
            // 用默认环境会和宿主的 WebView2 实例共享 userData，渲染进程可能异常（实测空白）。
            var envOpts = new CoreWebView2EnvironmentOptions("--disable-features=TranslateUI");
            string userData = Path.Combine(Path.GetTempPath(), "WbhGuiWebView2");
            await Web.EnsureCoreWebView2Async(
                await CoreWebView2Environment.CreateAsync(null, userData, envOpts));

            Web.CoreWebView2.WebMessageReceived += OnWebMessage;

            // 2026-12-08 用户拍板 A：外链走系统默认浏览器，不在 WebView2 窗口内打开。
            // WebView2 未处理 NewWindowRequested 时默认在自身窗口开新页（深色 GUI 里挤成一团，
            // 且默认蓝色链接看不清）。这里拦截并用 ShellExecute 交给用户浏览器，Handled=true
            // 阻止 WebView2 再开。process 启动失败时不吞异常，日志记录，避免点了没反应。
            Web.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                string url = args.Uri;
                if (string.IsNullOrWhiteSpace(url)) return;
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(url)
                    {
                        UseShellExecute = true,
                    };
                    System.Diagnostics.Process.Start(psi);
                    // 2026-12-11 访问解锁：确实打开成功后才记，打开失败不记。
                    // 严格匹配两个具体资源；短链 b23.tv/VC58Sl3 与长链 space.bilibili.com/629073869 都认。
                    string norm = url.ToLowerInvariant();
                    if (norm.StartsWith("https://space.bilibili.com/629073869")
                        || norm.StartsWith("https://b23.tv/vc58sl3"))
                    {
                        Wbh.Core.State.WbhState.Write(Wbh.Core.State.WbhState.UnlockAuthor,
                            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                        LiveLogSink?.Invoke("[解锁] 已记录访问作者 B站，新主页解锁进度 1/2");
                    }
                    else if (norm.StartsWith("https://github.com/difaandailisi/new-net8-davinci-nvidia-compute-toolbox"))
                    {
                        Wbh.Core.State.WbhState.Write(Wbh.Core.State.WbhState.UnlockRepo,
                            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                        LiveLogSink?.Invoke("[解锁] 已记录访问 GitHub 仓库，新主页解锁进度 2/2");
                    }
                    // 刚完成 2/2 时立刻通知前端切新主页，不必等下次启动。
                    // 背景图也一并即时注入（同一套 data URL），本次会话就能看到图。
                    if (Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.UnlockAuthor)
                        && Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.UnlockRepo))
                    {
                        string[] bgs = LoadBackgroundDataUrls();
                        string bgExpr = bgs.Length > 0
                            ? "window.__bgImages=" + JsonSerializer.Serialize(bgs) + ";"
                            : "";
                        Dispatcher.Invoke(() =>
                        {
                            try
                            {
                                Web.ExecuteScriptAsync(bgExpr + "window.__unlocked=true;"
                                    + "if(window.__wbhApplyUnlock)window.__wbhApplyUnlock();"
                                    + "if(window.__wbhReloadBg)window.__wbhReloadBg();");
                            }
                            catch { }
                        });
                        LiveLogSink?.Invoke("[解锁] 新主页已激活，背景图已加载");
                    }
                }
                catch (Exception ex)
                {
                    LiveLogSink?.Invoke("[外链] 无法打开系统浏览器：" + ex.Message + " 链接：" + url);
                }
            };

            // 启动进度实时推送：hooks.Log 在线程池里被调用，这里切回 UI 线程再推 WebView2。
            // 前端 __wbhLiveLine 逐行显示并给关键节点加标记；结束时不再重复灌一遍。
            LiveLogSink = line =>
            {
                if (_closing) return;
                try
                {
                    string js = "if(window.__wbhLiveLine)window.__wbhLiveLine(" +
                                JsonSerializer.Serialize(line) + ");";
                    Dispatcher.Invoke(() => { if (!_closing) Web.ExecuteScriptAsync(js); });
                }
                catch { /* 窗口关闭竞态：忽略，不影响启动流程 */ }
            };

            // JS 侧未捕获异常回传落盘：界面"卡死/没反应"时一眼区分是不是脚本挂了
            _ = Web.ExecuteScriptAsync(
                "window.onerror=function(m,s,l,c,e){" +
                "if(window.chrome&&window.chrome.webview)window.chrome.webview.postMessage('jserr:'+m+' @'+l+':'+c);" +
                "};");

            // 虚拟主机名映射：规范要求（不能用 file://，否则 postMessage 被禁）。
            // 映射根 = toolbox 目录；index.html 是 GUI原型.html 的英文别名副本。
            Web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "toolbox.local", toolboxDir, CoreWebView2HostResourceAccessKind.Allow);

            // 本 HTML 的 CSS/JS/SVG 全部内联、无相对资源依赖，
            // 因此用 NavigateToString 直接喂内容：既满足"不依赖 file://"，
            // 又避开虚拟主机名在含空格/中文路径下偶发 ConnectionAborted 的问题。
            // 如需外部资源，把上面 SetVirtualHostNameToFolderMapping 的 URL 用在 fallback 里。
            string html = File.ReadAllText(htmlPath);

            // NavigateToString 的页面是 about:blank 源，相对路径资源（logo.png）加载不了。
            // 把 logo 转成 data URL 注入，JS 侧设置给标题栏 img 与 favicon。
            string logoPath = Path.Combine(toolboxDir, "logo.png");
            if (File.Exists(logoPath))
            {
                string dataUrl = "data:image/png;base64," +
                                 Convert.ToBase64String(File.ReadAllBytes(logoPath));
                string logoJs = "window.__wbhLogo=" + JsonSerializer.Serialize(dataUrl) + ";";
                // 必须在内容注入后执行；用 ExecuteScriptAsync 在文档就绪后设置
                Web.CoreWebView2.NavigationCompleted += (_, args) =>
                {
                    if (!args.IsSuccess) return;
                    try
                    {
                        Web.ExecuteScriptAsync(
                            "document.querySelectorAll('.logo').forEach(function(i){i.src=window.__wbhLogo;});" +
                            "var f=document.querySelector('link[rel=icon]');if(f)f.href=window.__wbhLogo;");
                    }
                    catch { }
                };
                InjectBeforeFirstScript(ref html, logoJs);
            }

            // 2026-12-11 新主页背景图：NavigateToString 是 about:blank 源，JS 里的相对路径
            // bg/bgN.png 加载不了（用户实测真机没图）。和 logo 一样转 data URL 注入。
            // 只在解锁时注入（未解锁显示旧主页，不需要图）。
            bool unlockedNow = Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.UnlockAuthor)
                               && Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.UnlockRepo);
            // 2026-12-11 03:09 修"先闪旧页再跳新页"：解锁标志必须在页面初始化前就注入。
            // 原来只在 ready(306 行)注入，页面加载时 __unlocked=undefined → 先显示旧主页，
            // 注入后才切新主页，肉眼看到闪烁。这里提前写进 HTML，页面一加载就是正确页。
            InjectBeforeFirstScript(ref html,
                "window.__unlocked=" + (unlockedNow ? "true" : "false") + ";");
            if (unlockedNow)
            {
                string[] bgUrls = LoadBackgroundDataUrls();
                if (bgUrls.Length > 0)
                {
                    string bgJs = "window.__bgImages=" + JsonSerializer.Serialize(bgUrls) + ";";
                    InjectBeforeFirstScript(ref html, bgJs);
                }
            }
            Web.CoreWebView2.NavigateToString(html);
        }
        catch (Exception ex)
        {
            // 2026-12-11：把完整堆栈落盘，真机再崩时精确定位到行，不再靠猜。
            try
            {
                string logDir = Wbh.Core.State.WbhState.StateDir;
                Directory.CreateDirectory(logDir);
                string logFile = Path.Combine(logDir, "webview2-init-error.log");
                File.AppendAllText(logFile,
                    "===== WebView2 初始化失败 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " =====\n"
                    + ex.ToString() + "\n\n");
            }
            catch { /* 日志失败不能影响提示 */ }
            MessageBox.Show(
                "WebView2 初始化失败：" + ex.Message +
                "\n\n本工具依赖 WebView2 Runtime。请确认已安装 Microsoft Edge WebView2 Runtime，或用全新 Edge 修复。" +
                "\n\n详细堆栈已写入 %APPDATA%\\wbh\\state\\webview2-init-error.log",
                "工具箱", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    /// <summary>
    /// 只在第一个 &lt;script&gt; 前注入一段 JS（一次，不重复）。
    /// 2026-12-11 修真机没图：原来用 html.Replace 会把 8MB base64 注入到全部 2 个 script
    /// （共 16MB），NavigateToString 超长被截断 → 真机没图。改成只插一次。
    /// 注入点必须在背景 JS（第一个 script）之前，才能让 __bgImages 在选图时已定义。
    /// </summary>
    private static void InjectBeforeFirstScript(ref string html, string js)
    {
        const string tag = "<script>";
        int idx = html.IndexOf(tag, StringComparison.Ordinal);
        if (idx < 0) return;   // 页面无 script，放弃注入（不应发生）
        // 必须插在 <script> 标签"内部"（idx+tag.Length 之后），
        // 不是标签之前。否则会形成 js<script>原内容 的嵌套 → JS 语法错误 → 背景脚本整体失效。
        html = html.Insert(idx + tag.Length, js);
    }

    /// <summary>
    /// 背景图 URL：用 WebView2 已映射的虚主机名 toolbox.local 指向 toolbox\bg\，
    /// 由 WebView2 自己去读文件，不再把 base64 塞进 NavigateToString。
    /// 2026-12-11 真机崩溃教训：把 1.6MB base64 注入 HTML 再 NavigateToString，
    /// WebView2 抛 "Value does not fall within the expected range" 直接起不来。
    /// 虚主机名映射在 MainWindow 初始化里已建立，Standard 做法，短字符串零风险。
    /// </summary>
    private static string[] LoadBackgroundDataUrls()
    {
        // 用压缩后的 .jpg，加载更快；虚主机名映射到 toolbox 目录。
        return new[]
        {
            "http://toolbox.local/bg/bg1.jpg",
            "http://toolbox.local/bg/bg2.jpg",
            "http://toolbox.local/bg/bg3.jpg",
        };
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // JS 只发纯字符串（'ready' / 'act:xxx' / 'exit'），WebMessageAsJson 会 JSON 编码，
        // 例如 "act:detect.status"。用 Deserialize<string> 解析，不做复杂对象解析。
        string msg;
        try { msg = JsonSerializer.Deserialize<string>(e.WebMessageAsJson) ?? ""; }
        catch { GuiLog.Bridge("unparsable web message: " + e.WebMessageAsJson); return; }

        if (msg.StartsWith("jserr:", StringComparison.Ordinal))
        {
            GuiLog.JsError(msg[6..]);
            return;
        }

        if (msg == "ready")
        {
            if (_catalogInjected) return;
            _catalogInjected = true;

            // 注入解锁标志：两个链接都访问过才显示新主页（判据存 WbhState，不验星）。
            bool unlocked = Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.UnlockAuthor)
                            && Wbh.Core.State.WbhState.Exists(Wbh.Core.State.WbhState.UnlockRepo);
            try
            {
                Web.ExecuteScriptAsync("window.__unlocked=" + (unlocked ? "true" : "false")
                    + ";if(window.__wbhApplyUnlock)window.__wbhApplyUnlock();");
            }
            catch { /* 页面可能还在加载，忽略 */ }

            // 注入唯一动作清单，页面据此生成按钮（HTML 不硬编码）
            string catalogJson = ActionCatalog.ToJson();
            string js = "window.__catalog=" + catalogJson + ";if(window.__wbhRender)window.__wbhRender();";
            try { Web.ExecuteScriptAsync(js); }
            catch { /* 页面可能还在加载，忽略 */ }

            // 启动时自动取一次 Sunshine / 串流五项快照，填进主界面「环境状态」。
            // 只读、无副作用，和检测中心同一份 Core 数据。
            RefreshStatus();

            AppendLog("工具箱就绪：动作清单由 Core 提供（GUI 与 CLI 同一份）", "ok");
            return;
        }

        if (msg == "exit")
        {
            Dispatcher.Invoke(() => Close());
            return;
        }

        if (msg == "openlog")
        {
            // 诊断工具，不是业务动作：不进 ActionCatalog 单一清单
            try
            {
                string appdata = Environment.GetEnvironmentVariable("APPDATA") ?? Path.GetTempPath();
                string logFile = Path.Combine(appdata, "wbh", "logs", "wbh_gui_current.log");
                if (File.Exists(logFile))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(logFile)
                    {
                        UseShellExecute = true,
                    });
                }
                else
                {
                    AppendLog("日志文件尚未生成", "warn");
                }
            }
            catch (Exception ex) { AppendLog("打开日志失败：" + ex.Message, "warn"); }
            return;
        }

        if (!msg.StartsWith("act:", StringComparison.Ordinal)) return;
        string id = msg[4..];

        // 文档本地副本（在线为主、本地兜底）：不是业务动作，不进 ActionCatalog 单一清单。
        // HTML 的 <a> 直接开在线 GitHub；这里的「本地」按钮走此分支打开 exe 同目录 docs\ 下的副本。
        if (id.StartsWith("doc.", StringComparison.Ordinal))
        {
            string file = id switch
            {
                "doc.readme" => "README-new.md",
                "doc.cli" => "CLI_COMMAND_GUIDE-new.md",
                "doc.spec" => "CODEBUDDY.md",
                _ => "",
            };
            string docPath = Path.Combine(AppContext.BaseDirectory, "docs", file);
            if (!string.IsNullOrEmpty(file) && File.Exists(docPath))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(docPath)
                    {
                        UseShellExecute = true,
                    });
                    AppendLog("已打开本地文档：" + file, "ok");
                }
                catch (Exception ex) { AppendLog("打开本地文档失败：" + ex.Message, "warn"); }
            }
            else
            {
                AppendLog("本地未找到文档副本（" + file + "），请点在线链接", "warn");
            }
            return;
        }

        // 是否需确认，唯一权威 = 清单的 NeedConfirm 字段。GUI 不再复制白名单。
        ActionItem? item = ActionCatalog.All.FirstOrDefault(a => a.Id == id);
        bool needConfirm = item?.NeedConfirm ?? false;
        bool readOnly = !needConfirm;

        bool confirmed;
        lock (_confirmLock)
        {
            // 只读动作：直接放行，且绝不碰 pending（之前就是这里污染了别的动作的确认状态）
            if (!needConfirm) { confirmed = true; }
            else
            {
                // 正在执行的动作不接受新点击，防止重复执行
                if (_executingIds.Contains(id)) return;

                confirmed = _pendingConfirmId == id
                            && (DateTime.Now - _pendingConfirmTime).TotalSeconds < 15;
                if (confirmed)
                {
                    _pendingConfirmId = null;
                    _executingIds.Add(id); // 置"执行中"，直到 DONE/异常才移除
                }
                else
                {
                    // 只有写动作才登记 pending；点别的写动作会正常覆盖（预期行为）
                    _pendingConfirmId = id;
                    _pendingConfirmTime = DateTime.Now;
                }
            }
        }

        GuiLog.Click(id, confirmed, readOnly);

        // 执行在线程池，避免耗时动作（启动/清理）卡住 UI 线程
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            GuiLog.Start(id, confirmed);

            ActionResult result;
            try
            {
                result = ActionCatalog.Execute(id, confirmed);
            }
            catch (Exception ex)
            {
                lock (_confirmLock) { _executingIds.Remove(id); }
                GuiLog.Error(id, "ActionCatalog.Execute", ex.ToString());
                // 异常也要让用户看见，不能静默卡住
                try
                {
                    string payload = JsonSerializer.Serialize(new
                    {
                        ok = false,
                        message = "执行异常：" + ex.Message,
                        lines = new[] { "执行异常：" + ex.Message },
                    });
                    string jsErr = "if(window.__wbhAppend)window.__wbhAppend(" +
                                   JsonSerializer.Serialize(payload) + ");";
                    Dispatcher.Invoke(() => { try { Web.ExecuteScriptAsync(jsErr); } catch { } });
                }
                catch { }
                return;
            }
            if (_closing) { lock (_confirmLock) { _executingIds.Remove(id); } return; }

            // 需要确认但尚未确认：不建页，只在日志里明确提示"再点一次"
            if (result.View == "need-confirm")
            {
                GuiLog.NeedConfirm(id);
                Dispatcher.Invoke(() =>
                {
                    // 必须两层序列化：payload 是 JSON 字符串，再序列化成 JS 字符串字面量。
                    // 只序列化一层会得到 JS 对象，JS 侧 JSON.parse 报 "[object Object] is not valid JSON"。
                    string payload = JsonSerializer.Serialize(new
                    {
                        ok = false,
                        message = result.Message,
                        lines = new[] { result.Message },
                    });
                    string hint = "if(window.__wbhAppend)window.__wbhAppend(" +
                        JsonSerializer.Serialize(payload) + ");";
                    try { Web.ExecuteScriptAsync(hint); } catch { }
                });
                return;
            }

            // 必须 CamelCase：JS 侧 __wbhAppend 读 o.ok/o.message/o.lines/o.detail/o.exitRequested。
            // 之前用默认 PascalCase，C# 输出 Ok/Message/Lines/ExitRequested，JS 全读不到 →
            // 执行明明成功，界面却显示"✗ 失败：操作未完成（无详细说明）"，退出按钮也失效。
            var jsonOpts = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };
            string js;

            // View 决定结果呈现方式；GUI 不复制动作清单，只按 View 分派。
            switch (result.View)
            {
                case "detect":
                    // 检测中心页：一次性注入四标签数据，切标签在 JS 侧完成
                    js = "if(window.__wbhShowDetect)window.__wbhShowDetect(" +
                         JsonSerializer.Serialize(result.DataJson, jsonOpts) + ");";
                    break;
                case "launch":
                    // 启动过程页：步骤时间线
                    js = "if(window.__wbhShowLaunch)window.__wbhShowLaunch(" +
                         JsonSerializer.Serialize(result.DataJson, jsonOpts) + ");";
                    break;
                default:
                    string payload = JsonSerializer.Serialize(result, jsonOpts);
                    js = "if(window.__wbhAppend)window.__wbhAppend(" +
                         JsonSerializer.Serialize(payload, jsonOpts) + ");";
                    break;
            }

            try { Dispatcher.Invoke(() => Web.ExecuteScriptAsync(js)); }
            catch (Exception ex) { GuiLog.Error(id, "inject-script", ex.Message); }

            // 写操作后联动刷新主页状态：绑卡/解绑/清理/启动/串流模式切换都会改虚拟屏状态，
            // 不刷新就会停在 ready 那一刻的旧快照（用户反馈"解绑了主页还显示已绑"）。
            if (ShouldRefreshStatus(id)) RefreshStatus();

            long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0
                             / System.Diagnostics.Stopwatch.Frequency);
            GuiLog.Done(id, string.IsNullOrEmpty(result.View) ? "log" : result.View,
                        result.Ok, ms, result.Message);

            lock (_confirmLock) { _executingIds.Remove(id); }
            if (result.ExitRequested) Dispatcher.Invoke(() => Close());
        });
    }

    /// <summary>
    /// 刷新主页「环境状态」：Sunshine 快照 + 完整检测（含 license / 两块虚拟屏绑卡）。
    /// 只读、无副作用；启动时调用一次，绑定/解绑/清理/启动等写操作后也要调用，
    /// 否则主页永远停留在 ready 那一刻的过期快照（用户反馈"解绑了还显示已绑"）。
    /// </summary>
    private void RefreshStatus()
    {
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var snap = Wbh.Core.Detect.DetectCore.SunshineSnapshot();
                // 必须 SnakeCaseLower：JS 侧读 running/streaming/paired_clients/black_seconds。
                var snakeOpts = new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                };
                string payload = JsonSerializer.Serialize(snap, snakeOpts);
                string envJs = "if(window.__wbhShowEnv)window.__wbhShowEnv(" +
                               JsonSerializer.Serialize(payload) + ");";
                try { Dispatcher.Invoke(() => Web.ExecuteScriptAsync(envJs)); } catch { }

                var report = Wbh.Core.Detect.DetectCore.Status();
                string reportJson = JsonSerializer.Serialize(report, snakeOpts);
                string statusJs = "if(window.__wbhShowStatus)window.__wbhShowStatus(" +
                                  JsonSerializer.Serialize(reportJson) + ");";
                try { Dispatcher.Invoke(() => Web.ExecuteScriptAsync(statusJs)); } catch { }
            }
            catch (Exception ex) { GuiLog.Error("detect.sunshine", "refresh-status", ex.Message); }
        });
    }

    /// <summary>写操作后联动刷新主页状态，避免显示过期快照。</summary>
    private static bool ShouldRefreshStatus(string id) =>
        id.StartsWith("display.", StringComparison.Ordinal)
        || id.StartsWith("clean.", StringComparison.Ordinal)
        || id.StartsWith("launch.", StringComparison.Ordinal)
        || id.StartsWith("guard.stream.", StringComparison.Ordinal);

    private void AppendLog(string text, string cls = "")
    {
        string payload = JsonSerializer.Serialize(new
        {
            ok = cls != "warn",
            message = text,
            lines = new[] { text },
        });
        string js = "if(window.__wbhAppend)window.__wbhAppend(" + JsonSerializer.Serialize(payload) + ");";
        try { Dispatcher.Invoke(() => Web.ExecuteScriptAsync(js)); }
        catch { /* 窗口尚未就绪 */ }
    }
}
