using System.Net.Http;
using System.Text.Json;

namespace Wbh.Core.Sunshine;

/// <summary>
/// Sunshine 本机 WebUI（127.0.0.1:47990）的单一底层调用实现。
///
/// 设计纪律（2026-12-08 实测后定）：
///   1. 凭证每次现读 local-auth.token，绝不缓存——Sunshine 每次启动都会轮换这张通行证。
///   2. 只走 127.0.0.1 回环，数据包不出网卡；断网、无 AI 密钥均可用。
///   3. 自签证书只在指向本机回环的这个 HttpClient 上放行，不影响其他 HTTPS 调用。
///   4. 读失败明确返回 Ok=false + Error，绝不假装成功（照 detect.update 的降级纪律）。
///
/// 归属：GUI / CLI / 通用模式流程都调这里，token 怎么读、接口怎么调全世界只有这一份。
/// </summary>
public static class SunshineApi
{
    private const string BaseUrl = "https://127.0.0.1:47990";
    private const string TokenHeader = "X-Sunshine-Local-Token";
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(6);

    /// <summary>一次会话快照的字段（来自 /api/runtime/sessions）。</summary>
    public sealed record SessionInfo(
        int SessionId,
        string ClientName,
        string ClientAddress,
        string ClientUuid,
        int Width,
        int Height,
        int Fps,
        long Bitrate,
        string Codec,
        bool EnableHdr,
        string State,
        bool UseVdd,
        double MeasuredBitrateKbps);

    /// <summary>
    /// 现读本机令牌。每次调用都读文件，不缓存。
    /// ProgramFiles 环境变量定位，避免硬编码盘符。
    /// </summary>
    public static (bool Ok, string Token, string Error) ReadLocalToken()
    {
        try
        {
            string? pf = Environment.GetEnvironmentVariable("ProgramFiles");
            if (string.IsNullOrEmpty(pf))
                return (false, "", "找不到 ProgramFiles 环境变量，无法定位 Sunshine 令牌");

            string path = System.IO.Path.Combine(pf, "Sunshine", "config", "local-auth.token");
            if (!System.IO.File.Exists(path))
                return (false, "", $"本机令牌文件不存在：{path}（Sunshine 未安装或未启动过）");

            string token = System.IO.File.ReadAllText(path).Trim();
            if (token.Length == 0)
                return (false, "", $"本机令牌文件为空：{path}");

            return (true, token, "");
        }
        catch (Exception ex)
        {
            return (false, "", "读取本机令牌失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 只读查询当前活动会话（抓串流现场快照）。必须在停流之前调用——停流后 sessions 为空。
    /// 无会话时 Ok=true + 空列表，不视为错误。
    /// </summary>
    public static (bool Ok, List<SessionInfo> Sessions, string Error) ReadSessionInfo()
    {
        (bool tokOk, string token, string tokErr) = ReadLocalToken();
        if (!tokOk) return (false, new List<SessionInfo>(), tokErr);

        try
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler) { Timeout = ApiTimeout };
            using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/api/runtime/sessions");
            req.Headers.TryAddWithoutValidation(TokenHeader, token);

            using var resp = client.Send(req);
            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                return (false, new List<SessionInfo>(), $"查询会话失败：HTTP {(int)resp.StatusCode} {body}");

            using var doc = JsonDocument.Parse(body);
            var list = new List<SessionInfo>();
            if (doc.RootElement.TryGetProperty("sessions", out var sessions)
                && sessions.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in sessions.EnumerateArray())
                {
                    list.Add(new SessionInfo(
                        SessionId: GetInt(s, "session_id"),
                        ClientName: GetStr(s, "client_name"),
                        ClientAddress: GetStr(s, "client_address"),
                        ClientUuid: GetStr(s, "client_uuid"),
                        Width: GetInt(s, "width"),
                        Height: GetInt(s, "height"),
                        Fps: GetInt(s, "fps"),
                        Bitrate: GetLong(s, "bitrate"),
                        Codec: GetStr(s, "codec"),
                        EnableHdr: GetBool(s, "enable_hdr"),
                        State: GetStr(s, "state"),
                        UseVdd: GetBool(s, "use_vdd"),
                        MeasuredBitrateKbps: GetDouble(s, "measured_bitrate_kbps")));
                }
            }
            return (true, list, "");
        }
        catch (Exception ex)
        {
            return (false, new List<SessionInfo>(), "查询会话异常：" + ex.Message);
        }
    }

    /// <summary>
    /// 停掉全部 Sunshine 会话（POST /api/runtime/sessions/stop）。
    /// 实测：只停会话（host_terminate），不销毁 VDD、不恢复显示拓扑——拆屏要另调 Zako 命令。
    /// 不需要 body、不需要 session_id；Basic Auth 或本机 token 都能过认证，这里用 token。
    /// </summary>
    public static (bool Ok, string Error) StopSessions()
    {
        (bool tokOk, string token, string tokErr) = ReadLocalToken();
        if (!tokOk) return (false, tokErr);

        try
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler) { Timeout = ApiTimeout };
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/runtime/sessions/stop");
            req.Headers.TryAddWithoutValidation(TokenHeader, token);

            using var resp = client.Send(req);
            string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                return (false, $"停流失败：HTTP {(int)resp.StatusCode} {body}");

            // 成功体：{"status_message":"session termination requested","success":true}
            using var doc = JsonDocument.Parse(body);
            bool success = doc.RootElement.TryGetProperty("success", out var ok)
                           && ok.ValueKind == JsonValueKind.True;
            return success
                ? (true, "")
                : (false, "停流接口返回 success=false：" + body);
        }
        catch (Exception ex)
        {
            return (false, "停流异常：" + ex.Message);
        }
    }

    private static string GetStr(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int GetInt(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : 0;

    private static long GetLong(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : 0L;

    private static double GetDouble(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double n) ? n : 0d;

    private static bool GetBool(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
