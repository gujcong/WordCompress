using System.Text;
using System.Text.RegularExpressions;

namespace WordCompress.Core;

/// <summary>压缩前后内容一致性校验：文本逐字符一致 + 结构计数一致 + zip 完整性。</summary>
public static class Validator
{
    private static readonly Regex TextRunRegex = new("<w:t(?:\\s[^>]*)?>(.*?)</w:t>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ParaRegex = new("<w:p[ >]", RegexOptions.Compiled);
    private static readonly Regex TableRegex = new("<w:tbl[ >]", RegexOptions.Compiled);
    private static readonly Regex BlipRegex = new("r:embed\\s*=\\s*\"", RegexOptions.Compiled);

    public readonly record struct DocFingerprint(string Text, int Paragraphs, int Tables, int ImageRefs);

    public static DocFingerprint Fingerprint(DocxArchive arc)
    {
        var text = new StringBuilder();
        int paras = 0, tables = 0, imgRefs = 0;
        foreach (var (name, data) in arc.Entries)
        {
            bool isBody = name == "word/document.xml";
            bool isAux = (name.StartsWith("word/header", StringComparison.OrdinalIgnoreCase) ||
                          name.StartsWith("word/footer", StringComparison.OrdinalIgnoreCase) ||
                          name.StartsWith("word/footnotes.xml", StringComparison.OrdinalIgnoreCase) ||
                          name.StartsWith("word/endnotes.xml", StringComparison.OrdinalIgnoreCase)) &&
                         name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
            if (!isBody && !isAux) continue;
            var xml = Encoding.UTF8.GetString(data);
            foreach (Match m in TextRunRegex.Matches(xml))
                text.Append(Unescape(m.Groups[1].Value));
            paras += ParaRegex.Matches(xml).Count;
            tables += TableRegex.Matches(xml).Count;
            imgRefs += BlipRegex.Matches(xml).Count;
        }
        return new DocFingerprint(text.ToString(), paras, tables, imgRefs);
    }

    private static string Unescape(string s) => s
        .Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"")
        .Replace("&apos;", "'").Replace("&amp;", "&");

    /// <summary>返回差异描述列表；空列表 = 一致。</summary>
    public static List<string> Compare(DocFingerprint a, DocFingerprint b)
    {
        var issues = new List<string>();
        if (a.Text != b.Text)
        {
            int i = 0;
            while (i < Math.Min(a.Text.Length, b.Text.Length) && a.Text[i] == b.Text[i]) i++;
            issues.Add($"文本内容不一致（首个差异位置 {i}）");
        }
        if (a.Paragraphs != b.Paragraphs)
            issues.Add($"段落数不一致：{a.Paragraphs} -> {b.Paragraphs}");
        if (a.Tables != b.Tables)
            issues.Add($"表格数不一致：{a.Tables} -> {b.Tables}");
        if (a.ImageRefs != b.ImageRefs)
            issues.Add($"图片引用数不一致：{a.ImageRefs} -> {b.ImageRefs}");
        return issues;
    }

    public static bool ZipIntegrity(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data);
            using var zip = new System.IO.Compression.ZipArchive(ms);
            foreach (var e in zip.Entries)
            {
                using var es = e.Open();
                es.CopyTo(Stream.Null);
            }
            return true;
        }
        catch { return false; }
    }
}
