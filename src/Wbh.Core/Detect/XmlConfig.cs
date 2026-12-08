using System.Text;
using System.Text.RegularExpressions;

namespace Wbh.Core.Detect;

/// <summary>vdd_settings.xml 的安全写入：首次修改前备份 .bak，UTF-8 无 BOM 写回。</summary>
public static class XmlConfig
{
    public sealed record WriteResult(bool Success, string Message, string BackupPath);

    /// <summary>
    /// 替换 &lt;tag&gt;value&lt;/tag&gt;。默认 DryRun，只报告将要做什么。
    /// </summary>
    public static WriteResult SetValue(string path, string tag, string value, bool dryRun)
    {
        if (!File.Exists(path))
            return new WriteResult(false, $"配置文件不存在：{path}", "");

        string backup = path + ".bak";
        string content;
        try
        {
            content = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return new WriteResult(false, $"读取失败：{ex.Message}", "");
        }

        string pattern = $"(<{Regex.Escape(tag)}>)[^<]*(</{Regex.Escape(tag)}>)";
        if (!Regex.IsMatch(content, pattern, RegexOptions.IgnoreCase))
            return new WriteResult(false, $"配置里没有 <{tag}> 节点", backup);

        string updated = Regex.Replace(
            content, pattern,
            m => m.Groups[1].Value + value + m.Groups[2].Value,
            RegexOptions.IgnoreCase);

        if (updated == content)
            return new WriteResult(true, $"<{tag}> 已是 {value}，无需修改", backup);

        if (dryRun)
            return new WriteResult(true, $"[DryRun] 将把 <{tag}> 设为 {value}", backup);

        try
        {
            if (!File.Exists(backup))
                File.Copy(path, backup, overwrite: false);

            File.WriteAllText(path, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new WriteResult(true, $"<{tag}> 已设为 {value}（备份：{backup}）", backup);
        }
        catch (Exception ex)
        {
            return new WriteResult(false, $"写入失败：{ex.Message}", backup);
        }
    }

    /// <summary>恢复默认不出屏：count=0 + friendlyname=default。</summary>
    public static List<WriteResult> ResetNoMonitor(string path, bool dryRun)
    {
        return new List<WriteResult>
        {
            SetValue(path, "count", "0", dryRun),
            SetValue(path, "friendlyname", "default", dryRun),
        };
    }

    /// <summary>
    /// 强制虚拟屏首选分辨率为指定值（MTT 默认 1920x1080@60）。
    ///
    /// 2026-12-08 用户要求：每次启用 MTT 虚拟屏都默认 1920x1080 60fps，不再默认 720p。
    /// 驱动取 <resolutions> 的第一个 <resolution> 作为首选，所以只改第一块，
    /// 其余候选分辨率列表原样保留（不会把 2560x1440 / 3840x2160 删掉）。
    /// 兼容两种配置：MTT 第一块带 <refresh_rate>，Zako 只有 <width>/<height>——两种都只改第一块。
    /// g_refresh_rate 列表的首项也对齐为 refresh，避免首选刷新率被旧值带偏。
    /// 幂等：已是目标值时返回 Success=true 且 Message 标"无需修改"。
    /// </summary>
    public static WriteResult EnsurePrimaryResolution(
        string path, int width, int height, int refresh, bool dryRun)
    {
        if (!File.Exists(path))
            return new WriteResult(false, $"配置文件不存在：{path}", "");

        string backup = path + ".bak";
        string content;
        try { content = File.ReadAllText(path); }
        catch (Exception ex) { return new WriteResult(false, $"读取失败：{ex.Message}", ""); }

        // 只取第一个 <resolution>...</resolution> 块，块内替换——绝不全局替换所有块。
        // 关键：先在 content 里定位第一个块，只在 block 这个子串上做替换，再拼回去。
        string blockPattern = @"(?s)(<resolution>\s*)(.*?)(</resolution>)";
        Match m = Regex.Match(content, blockPattern, RegexOptions.IgnoreCase);
        if (!m.Success)
            return new WriteResult(false, "配置里找不到 <resolution> 块（结构不认识，拒绝盲写）", backup);

        string block = m.Groups[2].Value;
        string newBlock = Regex.Replace(block, @"(<width>)[^<]*(</width>)",
            mm => mm.Groups[1].Value + width + mm.Groups[2].Value, RegexOptions.IgnoreCase);
        newBlock = Regex.Replace(newBlock, @"(<height>)[^<]*(</height>)",
            mm => mm.Groups[1].Value + height + mm.Groups[2].Value, RegexOptions.IgnoreCase);
        // Zako 配置无 <refresh_rate> 子节点时，下面这步自然不匹配（跳过）；MTT 有则写入。
        newBlock = Regex.Replace(newBlock, @"(<refresh_rate>)[^<]*(</refresh_rate>)",
            mm => mm.Groups[1].Value + refresh + mm.Groups[2].Value, RegexOptions.IgnoreCase);

        string updated = content.Substring(0, m.Index)
            + m.Groups[1].Value + newBlock + m.Groups[3].Value
            + content.Substring(m.Index + m.Length);

        // 首选刷新率：g_refresh_rate 第一个节点对齐为 60（不重排整个列表，避免驱动不认）。
        string refreshPattern = @"(<g_refresh_rate>)[^<]*</g_refresh_rate>";
        Match rm = Regex.Match(updated, refreshPattern, RegexOptions.IgnoreCase);
        if (rm.Success)
        {
            string first = rm.Groups[1].Value + refresh + "</g_refresh_rate>";
            int idx = rm.Index;
            updated = updated.Substring(0, idx) + first + updated.Substring(idx + rm.Length);
        }

        if (updated == content)
            return new WriteResult(true, $"首选分辨率已是 {width}x{height}@{refresh}，无需修改", backup);

        if (dryRun)
            return new WriteResult(true, $"[DryRun] 将把首选分辨率设为 {width}x{height}@{refresh}", backup);

        try
        {
            if (!File.Exists(backup)) File.Copy(path, backup, overwrite: false);
            File.WriteAllText(path, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new WriteResult(true, $"首选分辨率已设为 {width}x{height}@{refresh}（备份：{backup}）", backup);
        }
        catch (Exception ex)
        {
            return new WriteResult(false, $"写入失败：{ex.Message}", backup);
        }
    }
}
