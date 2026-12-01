using System.Text.RegularExpressions;

namespace WordCompress.Core;

public sealed record Relationship(string Id, string Target, string TargetMode);

/// <summary>解析所有 .rels，构建部件引用图；并提供媒体部件的最大显示尺寸。
/// rels 字典以宿主部件路径为键（如 word/document.xml；根包用 ""）。</summary>
public static class ReferenceGraph
{
    private static readonly Regex RelRegex = new("<Relationship\\b([^>]*?)/>", RegexOptions.Compiled);
    private static readonly Regex AttrRegex = new("(\\w+)\\s*=\\s*[\"']([^\"']*)[\"']", RegexOptions.Compiled);

    /// <summary>word/_rels/document.xml.rels -> word/document.xml；_rels/.rels -> ""。</summary>
    public static string OwnerPartOfRels(string relsPath)
    {
        int i = relsPath.LastIndexOf('/');
        string dir = i < 0 ? "" : relsPath.Substring(0, i);
        string file = relsPath.Substring(i + 1);
        if (!dir.EndsWith("_rels", StringComparison.OrdinalIgnoreCase)) return "";
        string ownerDir = dir.Substring(0, dir.Length - "_rels".Length).TrimEnd('/');
        if (file == ".rels") return ownerDir.Length == 0 ? "" : "";
        string ownerName = file.Substring(0, file.Length - ".rels".Length); // document.xml
        return ownerDir.Length == 0 ? ownerName : ownerDir + "/" + ownerName;
    }

    public static Dictionary<string, List<Relationship>> LoadRels(DocxArchive arc)
    {
        var map = new Dictionary<string, List<Relationship>>(StringComparer.Ordinal);
        foreach (var (name, data) in arc.Entries)
        {
            if (!name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            string owner = OwnerPartOfRels(name);
            if (!name.Equals("_rels/.rels", StringComparison.Ordinal) && owner.Length == 0) continue;
            var xml = System.Text.Encoding.UTF8.GetString(data);
            var list = new List<Relationship>();
            foreach (Match m in RelRegex.Matches(xml))
            {
                string id = "", target = "", mode = "Internal";
                foreach (Match a in AttrRegex.Matches(m.Groups[1].Value))
                {
                    switch (a.Groups[1].Value)
                    {
                        case "Id": id = a.Groups[2].Value; break;
                        case "Target": target = a.Groups[2].Value; break;
                        case "TargetMode": mode = a.Groups[2].Value; break;
                    }
                }
                if (id.Length > 0 && target.Length > 0)
                    list.Add(new Relationship(id, target, mode));
            }
            map[owner] = list;
        }
        return map;
    }

    /// <summary>把关系 Target 解析成包内绝对路径（相对宿主部件目录）；External 返回空串。</summary>
    public static string Resolve(string ownerPart, Relationship rel)
    {
        if (string.Equals(rel.TargetMode, "External", StringComparison.OrdinalIgnoreCase))
            return "";
        string dir = DirOf(ownerPart);
        string t = rel.Target.Replace('\\', '/');
        if (t.StartsWith("/")) return t.TrimStart('/');
        return Combine(dir, t);
    }

    public static string DirOf(string path)
    {
        int i = path.LastIndexOf('/');
        return i < 0 ? "" : path.Substring(0, i);
    }

    public static string Combine(string dir, string relPath)
    {
        var stack = new List<string>();
        if (dir.Length > 0) stack.AddRange(dir.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var seg in relPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            else if (seg == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
            else stack.Add(seg);
        }
        return string.Join('/', stack);
    }

    /// <summary>从包根 + word/document.xml 出发沿引用图可达的部件集合。</summary>
    public static HashSet<string> ReachableParts(DocxArchive arc, Dictionary<string, List<Relationship>> rels)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        void Enqueue(string part)
        {
            if (part.Length == 0 || !seen.Add(part)) return;
            queue.Enqueue(part);
        }
        Enqueue(""); // 包根：对应 _rels/.rels
        Enqueue("word/document.xml");

        while (queue.Count > 0)
        {
            var part = queue.Dequeue();
            if (!rels.TryGetValue(part, out var list)) continue;
            foreach (var rel in list)
            {
                string target = Resolve(part, rel);
                if (target.Length > 0) Enqueue(target);
            }
        }
        // 结构部件总是保留
        foreach (var (name, _) in arc.Entries)
        {
            if (name == "[Content_Types].xml" || name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                seen.Add(name);
        }
        return seen;
    }

    private static readonly Regex AnchorRegex =
        new("<wp:(?:inline|anchor)\\b[^>]*>(.*?)</wp:(?:inline|anchor)>", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex ExtentRegex =
        new("<wp:extent\\b([^>]*?)/?>", RegexOptions.Compiled);
    private static readonly Regex EmbedRegex =
        new("r:(?:embed|link)\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.Compiled);

    /// <summary>EMU / 英寸</summary>
    private const double EmuPerInch = 914400.0;

    /// <summary>每张媒体部件在页面上的显示尺寸（像素）。
    /// 必须取 wp:inline / wp:anchor 上的 &lt;wp:extent&gt;——那是版面框；
    /// pic:pic 里的 a:extent 是图片自身尺寸，两者可以不同（曾经只匹配 a:extent，
    /// 真实文档 0/336 命中，"按显示尺寸缩图"整条链路因此从未生效）。
    /// 一张图被多处引用时取最大的一次显示。</summary>
    public static Dictionary<string, (int wPx, int hPx)> MediaDisplaySizes(
        DocxArchive arc, Dictionary<string, List<Relationship>> rels, double dpi)
    {
        var best = new Dictionary<string, (int wPx, int hPx)>(StringComparer.Ordinal);
        double perEmu = dpi / EmuPerInch;
        foreach (var (partName, data) in arc.Entries)
        {
            if (!partName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            if (!rels.TryGetValue(partName, out var list) || list.Count == 0) continue;
            string xml;
            try { xml = System.Text.Encoding.UTF8.GetString(data); } catch { continue; }
            if (xml.IndexOf("wp:extent", StringComparison.Ordinal) < 0) continue;
            foreach (Match blk in AnchorRegex.Matches(xml))
            {
                string body = blk.Groups[1].Value;
                Match rid = EmbedRegex.Match(body);
                if (!rid.Success) continue;
                Match ex = ExtentRegex.Match(body);
                if (!ex.Success) continue;
                int cx = 0, cy = 0;
                foreach (Match a in AttrRegex.Matches(ex.Groups[1].Value))
                {
                    if (a.Groups[1].Value == "cx") int.TryParse(a.Groups[2].Value, out cx);
                    else if (a.Groups[1].Value == "cy") int.TryParse(a.Groups[2].Value, out cy);
                }
                if (cx <= 0 || cy <= 0) continue;
                var rel = list.FirstOrDefault(r => r.Id == rid.Groups[1].Value);
                if (rel == null) continue;
                string target = Resolve(partName, rel);
                if (!target.StartsWith("word/media", StringComparison.OrdinalIgnoreCase)) continue;
                int w = (int)Math.Round(cx * perEmu), h = (int)Math.Round(cy * perEmu);
                if (w < 1 || h < 1) continue;
                if (!best.TryGetValue(target, out var old) || w * h > old.wPx * old.hPx)
                    best[target] = (w, h);
            }
        }
        return best;
    }

    /// <summary>正文版心宽度（像素）：各节里取最窄的一节，作为没有 wp:extent 时的兜底上限。
    /// w:pgSz / w:pgMar 单位是 twip（1440 / 英寸）。</summary>
    public static int ContentWidthPx(DocxArchive arc, double dpi)
    {
        if (!arc.Entries.Any(e => string.Equals(e.Key, "word/document.xml", StringComparison.Ordinal))) return 0;
        var bytes = arc.Entries.First(e => string.Equals(e.Key, "word/document.xml", StringComparison.Ordinal)).Value;
        var xml = System.Text.Encoding.UTF8.GetString(bytes);
        int narrowest = 0;
        // 分节属性既可能成对出现也可能自闭合，逐节解析才不会把 A 节的纸宽配到 B 节的边距上
        foreach (Match sect in Regex.Matches(xml, "<w:sectPr\\b[^>]*>(?<b>.*?)</w:sectPr>|<w:sectPr\\b[^>]*/>",
            RegexOptions.Singleline))
        {
            Match sz = Regex.Match(sect.Value, "<w:pgSz\\b([^>]*?)/?>", RegexOptions.Singleline);
            if (!sz.Success) continue;
            Match mar = Regex.Match(sect.Value, "<w:pgMar\\b([^>]*?)/?>", RegexOptions.Singleline);
            int w = 0, l = 0, r = 0;
            foreach (Match a in AttrRegex.Matches(sz.Groups[1].Value))
                if (a.Groups[1].Value == "w") int.TryParse(a.Groups[2].Value, out w);
            if (mar.Success)
                foreach (Match a in AttrRegex.Matches(mar.Groups[1].Value))
                    switch (a.Groups[1].Value)
                    {
                        case "left": int.TryParse(a.Groups[2].Value, out l); break;
                        case "right": int.TryParse(a.Groups[2].Value, out r); break;
                    }
            int content = w - l - r;
            if (content > 0 && (narrowest == 0 || content < narrowest)) narrowest = content;
        }
        return narrowest == 0 ? 0 : Math.Max(1, (int)Math.Round(narrowest / 1440.0 * dpi));
    }
}
