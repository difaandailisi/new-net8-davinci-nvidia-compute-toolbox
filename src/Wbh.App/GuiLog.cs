using System.IO;
using System.Text;

namespace Wbh.App;

/// <summary>
/// GUI 执行日志：落盘到 %APPDATA%\wbh\logs\wbh_gui_current.log。
///
/// 与旧 Rust 版的 wbh_rCURRENT.log 物理分开，避免混淆。
/// 只记录 GUI 侧链路（点击 / 确认 / 开始 / 完成 / 异常 / JS 错误），
/// 不碰 Core 判据、不进单一动作清单。每次启动清空上一轮，便于对照当次操作。
///
/// 每行格式：HH:mm:ss.fff LEVEL  key=value key=value ...
/// 用空格分隔的 key=value，不用 JSON——人眼直接可读，失败也能看半行。
/// </summary>
internal static class GuiLog
{
    private static readonly object Gate = new();
    private static string? _path;

    private static string PathOf
    {
        get
        {
            if (_path is not null) return _path;
            string appdata = System.Environment.GetEnvironmentVariable("APPDATA")
                             ?? System.IO.Path.GetTempPath();
            string dir = System.IO.Path.Combine(appdata, "wbh", "logs");
            Directory.CreateDirectory(dir);
            _path = System.IO.Path.Combine(dir, "wbh_gui_current.log");
            return _path;
        }
    }

    static GuiLog()
    {
        try
        {
            // 每次启动清空：只保留本次会话，避免旧记录干扰判断
            File.WriteAllText(PathOf,
                $"===== GUI 会话开始 {System.DateTime.Now:yyyy-MM-dd HH:mm:ss} =====\n",
                new UTF8Encoding(false));
        }
        catch { /* 日志失败不影响功能 */ }
    }

    private static void Write(string level, string what)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(PathOf,
                    $"{System.DateTime.Now:HH:mm:ss.fff} {level,-6} {what}\n",
                    new UTF8Encoding(false));
            }
        }
        catch { /* 日志失败不影响功能 */ }
    }

    public static void Click(string id, bool confirmed, bool readOnly) =>
        Write("CLICK", $"id={id} confirmed={confirmed} readOnly={readOnly}");

    public static void Start(string id, bool confirmed) =>
        Write("START", $"id={id} confirmed={confirmed}");

    public static void Done(string id, string view, bool ok, long ms, string message)
    {
        string safe = message.Replace('\n', ' ').Replace('\r', ' ');
        if (safe.Length > 160) safe = safe[..160];
        Write("DONE", $"id={id} view={view} ok={ok} elapsed={ms}ms message={safe}");
    }

    public static void NeedConfirm(string id) =>
        Write("WAIT", $"id={id} reason=need-second-click-within-15s");

    public static void Error(string id, string where, string error)
    {
        string safe = error.Replace('\n', ' ').Replace('\r', ' ');
        if (safe.Length > 300) safe = safe[..300];
        Write("ERROR", $"id={id} where={where} error={safe}");
    }

    /// <summary>JS 侧 window.onerror / 未捕获异常回传。</summary>
    public static void JsError(string what) =>
        Write("JSERR", what.Length > 300 ? what[..300] : what);

    public static void Bridge(string what) => Write("BRIDGE", what);

    /// <summary>
    /// 执行步骤实时落盘（禁卡/独占/重绑/等待等 LaunchCore 进度）。
    /// 2026-12-08：原来步骤只推前端实时显示、不写文件，导致每次实测复盘只能看
    /// CLICK/START/DONE 三行、靠 Sunshine 日志反推。这里补上，GUI 和 CLI 都留痕。
    /// </summary>
    public static void Step(string what)
    {
        string safe = what.Replace('\n', ' ').Replace('\r', ' ');
        if (safe.Length > 300) safe = safe[..300];
        Write("STEP", safe);
    }
}
