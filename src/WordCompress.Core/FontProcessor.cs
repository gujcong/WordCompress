using System.Text;

namespace WordCompress.Core;

/// <summary>嵌入字体处理（视觉无损）：删除未被任何 .rels 引用的字体部件；
/// 对引用的 .odttf 按文档字符集做保守子集化（只清零未使用字形，不改任何已用字形）。</summary>
public static class FontProcessor
{
    public static void Process(DocxArchive arc, CompressOptions opt, CompressReport report)
    {
        var fontParts = arc.Entries.Where(e =>
            e.Key.StartsWith("word/fonts/", StringComparison.OrdinalIgnoreCase) &&
            e.Key.EndsWith(".odttf", StringComparison.OrdinalIgnoreCase)).ToList();
        if (fontParts.Count == 0) return;

        var rels = ReferenceGraph.LoadRels(arc);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (owner, list) in rels)
            foreach (var r in list)
            {
                var t = ReferenceGraph.Resolve(owner, r);
                if (t.StartsWith("word/fonts/", StringComparison.OrdinalIgnoreCase))
                    referenced.Add(t);
            }

        if (opt.AllowRemoveUnusedFonts)
        {
            foreach (var (name, _) in fontParts.ToList())
            {
                if (!referenced.Contains(name))
                {
                    arc.Remove(name);
                    fontParts.RemoveAll(f => f.Key == name);
                    report.Actions.Add($"删除未引用的嵌入字体 {name}");
                }
            }
        }

        if (!opt.AllowFontSubsetting || fontParts.Count == 0) return;

        var codepoints = CollectCodepoints(arc);
        if (codepoints.Count == 0) return;

        int ok = 0;
        long saved = 0;
        foreach (var (name, data) in fontParts)
        {
            try
            {
                var subset = SubsetOdttf(data, codepoints);
                if (subset != null && subset.Length < data.Length)
                {
                    arc.Set(name, subset);
                    saved += data.Length - subset.Length;
                    ok++;
                }
            }
            catch (Exception ex)
            {
                report.Warnings.Add($"字体 {name} 子集化失败（保留原样）：{ex.Message}");
            }
        }
        if (ok > 0)
            report.Actions.Add($"子集化 {ok} 个嵌入字体，节省 {saved / 1024.0 / 1024:0.00}MB（已用字形逐字节不变）");
    }

    /// <summary>扫描 word 下所有 XML 的标签间文本，收集用到的码点（偏保守=多收，不会少）。</summary>
    private static HashSet<uint> CollectCodepoints(DocxArchive arc)
    {
        var set = new HashSet<uint>();
        foreach (var (name, data) in arc.Entries)
        {
            if (!name.StartsWith("word/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            var xml = Encoding.UTF8.GetString(data);
            int pos = 0;
            while ((pos = xml.IndexOf('>', pos)) >= 0)
            {
                int end = xml.IndexOf('<', pos + 1);
                if (end < 0) break;
                var text = xml.AsSpan(pos + 1, end - pos - 1);
                if (text.Length > 0)
                {
                    string s = text.IndexOf('&') >= 0 ? UnescapeXml(text.ToString()) : text.ToString();
                    foreach (var rune in s.EnumerateRunes())
                        AddCp(set, rune.Value);
                }
                pos = end;
            }
        }
        return set;
    }

    private static void AddCp(HashSet<uint> set, int v)
    {
        if (v <= 0) return;
        uint cp = (uint)v;
        if (cp is 0xFEFF or 0xFFFE or 0xFFFD) return;
        set.Add(cp);
    }

    private static string UnescapeXml(string s) => s
        .Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"")
        .Replace("&apos;", "'").Replace("&amp;", "&");

    /// <summary>odttf: version(4)=0 -> origLength(4)+TTF；version=1 -> flags(4)+origLen(4)+compression(4)+TTF。</summary>
    private static byte[]? SubsetOdttf(byte[] odttf, HashSet<uint> codepoints)
    {
        if (odttf.Length < 12) return null;
        uint version = ReadU32(odttf, 0);
        int headerLen;
        bool lenAt4 = false; // version0 的 origLength 在 4-8
        if (version == 0)
        {
            headerLen = 8;
            lenAt4 = true;
        }
        else if (version == 1)
        {
            uint compression = ReadU32(odttf, 12);
            if (compression != 0) return null; // 带压缩的嵌入字体（罕见）不动
            headerLen = 16;
        }
        else return null;

        var ttf = new byte[odttf.Length - headerLen];
        Array.Copy(odttf, headerLen, ttf, 0, ttf.Length);

        var subset = TtfSubsetter.Subset(ttf, codepoints);
        if (subset == null || subset.Length == 0 || subset.Length >= ttf.Length) return null;

        var outBytes = new byte[headerLen + subset.Length];
        Array.Copy(odttf, 0, outBytes, 0, headerLen);
        Array.Copy(subset, 0, outBytes, headerLen, subset.Length);
        if (lenAt4) WriteU32(outBytes, 4, (uint)subset.Length);
        return outBytes;
    }

    private static uint ReadU32(byte[] b, int p) =>
        ((uint)b[p] << 24) | ((uint)b[p + 1] << 16) | ((uint)b[p + 2] << 8) | b[p + 3];
    private static void WriteU32(byte[] b, int p, uint v)
    {
        b[p] = (byte)(v >> 24); b[p + 1] = (byte)(v >> 16); b[p + 2] = (byte)(v >> 8); b[p + 3] = (byte)v;
    }
}
