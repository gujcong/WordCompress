using System.Text;
using System.Text.RegularExpressions;

namespace WordCompress.Core;

/// <summary>Stage1 无损清理：删缩略图、去 BOM、删除不可达冗余部件。</summary>
public static class LosslessCleaner
{
    private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

    public static void Clean(DocxArchive arc, CompressOptions opt, CompressReport report)
    {
        // 1) 缩略图（Word 打开时会自动重建，删除无视觉影响）
        foreach (var (name, _) in arc.Entries.ToList())
        {
            if (name.StartsWith("docProps/thumbnail", StringComparison.OrdinalIgnoreCase))
            {
                arc.Remove(name);
                report.Actions.Add($"删除缩略图部件 {name}");
            }
        }
        // 从引用它的 .rels 中移除对应 Relationship（保险起见仅当引用存在）
        PruneDanglingRels(arc, report);

        // 2) XML 去 BOM（无损，UTF-8 XML 声明不要求 BOM）
        int bomCount = 0;
        foreach (var (name, data) in arc.Entries.ToList())
        {
            if ((name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) &&
                data.Length > 3 && data[0] == Utf8Bom[0] && data[1] == Utf8Bom[1] && data[2] == Utf8Bom[2])
            {
                var trimmed = new byte[data.Length - 3];
                Array.Copy(data, 3, trimmed, 0, trimmed.Length);
                arc.Set(name, trimmed);
                bomCount++;
            }
        }
        if (bomCount > 0) report.Actions.Add($"去除 {bomCount} 个 XML 部件的 BOM");

        // 3) 删除不可达部件（从 word/document.xml 的引用图出发不可达的媒体/嵌入对象/字体）
        var rels = ReferenceGraph.LoadRels(arc);
        var reachable = ReferenceGraph.ReachableParts(arc, rels);
        foreach (var (name, _) in arc.Entries.ToList())
        {
            bool isRemovable = name.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("word/embeddings/", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("word/fonts/", StringComparison.OrdinalIgnoreCase);
            if (!isRemovable) continue;
            if (name.StartsWith("word/fonts/") && !opt.AllowRemoveUnusedFonts) continue;
            if (!reachable.Contains(name))
            {
                arc.Remove(name);
                report.Actions.Add($"删除未被引用的部件 {name}");
            }
        }
    }

    private static void PruneDanglingRels(DocxArchive arc, CompressReport report)
    {
        foreach (var (name, data) in arc.Entries.ToList())
        {
            if (!name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            var xml = Encoding.UTF8.GetString(data);
            if (!xml.Contains("docProps/thumbnail")) continue;
            string owner = ReferenceGraph.OwnerPartOfRels(name);
            bool changed = false;
            var sb = new StringBuilder();
            int pos = 0;
            foreach (Match m in Regex.Matches(xml, "<Relationship\\b[^>]*?/>"))
            {
                string tag = m.Value;
                var tgtM = Regex.Match(tag, "Target\\s*=\\s*\"([^\"]+)\"");
                bool drop = false;
                if (tgtM.Success)
                {
                    string abs = ReferenceGraph.Combine(ReferenceGraph.DirOf(owner), tgtM.Groups[1].Value.TrimStart('/'));
                    if (abs.StartsWith("docProps/thumbnail", StringComparison.OrdinalIgnoreCase) && !arc.Contains(abs))
                        drop = true;
                }
                if (drop)
                {
                    changed = true;
                    sb.Append(xml, pos, m.Index - pos);
                    pos = m.Index + m.Length;
                }
            }
            if (changed)
            {
                sb.Append(xml, pos, xml.Length - pos);
                arc.Set(name, Encoding.UTF8.GetBytes(sb.ToString()));
                report.Actions.Add($"清理 {name} 中指向已删除缩略图的关系");
            }
        }
    }
}
