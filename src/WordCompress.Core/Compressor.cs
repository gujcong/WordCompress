using System.Text;

namespace WordCompress.Core;

public sealed record CompressProgress(int Percent, string Message);

public sealed partial class Compressor
{
    // 质量梯：主要靠降质量换体积（尺寸由版面决定，见 DisplayLadder），
    // 中低段刻意加密（50 以下每档只差 4）——这一段每档省下的字节最多，梯度越细越能贴住目标。
    private static readonly int[] Qualities =
        { 95, 92, 89, 86, 83, 80, 76, 72, 68, 64, 60, 56, 52, 48, 44, 40, 36, 32, 28, 25 };

    /// <summary>版面比例梯：从 1.0（正好是该图在页面上的显示宽度）铺到保护下限 MinDisplayPct%。
    /// 越过下限的档只留给照片类兜底（<c>photoOnlyFrom</c> 之后的下标），图形类在 Prep 阶段根本不编这些档，
    /// 所以"截图不会被缩到看不清"是结构保证，不是分配器的自觉。</summary>
    internal static (double[] factors, int photoOnlyFrom) DisplayLadder(int minPct)
    {
        double floor = Math.Clamp(minPct, 10, 100) / 100.0;
        var list = new List<double>();
        int steps = 6;
        for (int i = 0; i < steps; i++) list.Add(1.0 + (floor - 1.0) * i / (steps - 1));
        int photoOnlyFrom = list.Count;
        list.Add(floor * 0.75); // 目标实在够不着时，照片类还可以再退两步
        list.Add(floor * 0.5);
        return (list.ToArray(), photoOnlyFrom);
    }
    private const string MediaPrefix = "word/media/";

    /// <summary>达不到目标时的提示。达标不再无条件可达：尺寸有版面保护下限，
    /// 下限之上再怎么降质量也有个限度，所以此时要说清是保护值挡住了，而不是"压缩失败"。</summary>
    private string FloorBlockedMessage(long reached)
    {
        string size = reached / 1048576.0 >= 1
            ? $"{reached / 1048576.0:0.00}MB" : $"{reached / 1024.0:0}KB";
        return optProtected > 0
            ? $"在图片不小于页面显示尺寸 {optProtected}% 的前提下，最小只能到约 {size}；" +
              "需要更小请把保护值调低（牺牲的是图片在页面上的清晰度）"
            : $"已使用最大压缩，仍大于目标大小（约 {size}）";
    }

    /// <summary>本次压缩使用的版面保护下限，仅用于把"达不到目标"的原因说清楚。</summary>
    private int optProtected;

    public CompressReport CompressFile(string srcPath, string? dstPath, CompressOptions opt,
        IProgress<CompressProgress>? progress = null, CancellationToken cancel = default)
    {
        if (Path.GetExtension(srcPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return CompressPdf(srcPath, dstPath, opt, progress, cancel);

        var report = new CompressReport { OriginalBytes = new FileInfo(srcPath).Length };
        optProtected = opt.AllowDownscale ? opt.MinDisplayPct : 0;
        var srcBytes = File.ReadAllBytes(srcPath);
        progress?.Report(new(1, "读取文档…"));
        cancel.ThrowIfCancellationRequested();

        var arc = DocxArchive.Load(new MemoryStream(srcBytes));
        var originals = new Dictionary<string, ZipUtil.Raw>(StringComparer.Ordinal);
        ZipUtil.CaptureOriginals(new MemoryStream(srcBytes), arc, originals);
        var fingerprintBefore = Validator.Fingerprint(arc);
        LosslessCleaner.Clean(arc, opt, report);
        progress?.Report(new(5, "清理冗余部件…"));

        var images = ImageMagician.Collect(arc, opt);

        // 版面尺寸是整条档位的几何基准（第一步就按页面显示宽度归一），必须在预编码之前挂上
        {
            var rels = ReferenceGraph.LoadRels(arc);
            var disp = ReferenceGraph.MediaDisplaySizes(arc, rels, opt.RenderDpi);
            foreach (var im in images)
                if (disp.TryGetValue(im.PartName, out var d)) im.DisplayWPx = d.wPx;
        }

        // 字体处理（无损：子集/删未引用），一次性完成，不进入档位搜索循环
        if (opt.AllowRemoveUnusedFonts || opt.AllowFontSubsetting)
        {
            progress?.Report(new(8, "处理嵌入字体…"));
            FontProcessor.Process(arc, opt, report);
        }
        cancel.ThrowIfCancellationRequested();

        long target = opt.TargetBytes;
        var cache = ZipUtil.NewCache();
        var baseEntries = arc.Entries
            .Where(e => !e.Key.StartsWith(MediaPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var origMedia = new List<KeyValuePair<string, byte[]>>();
        foreach (var (name, data) in arc.Entries)
            if (name.StartsWith(MediaPrefix, StringComparison.OrdinalIgnoreCase))
                origMedia.Add(new(name, data));

        byte[] best;
        try
        {
            best = ZipUtil.Build(baseEntries, new(), origMedia, originals, cache);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"docx 结构异常，无法重新打包：{ex.Message}", ex);
        }
        progress?.Report(new(12, "无损优化完成…"));

        if (target > 0 && best.Length > target)
        {
            // 基线已含全部无损优化且仍超标 -> 需要图片有损/降采样档
            if (images.Count == 0)
            {
                report.MinimalReachableBytes = best.Length;
                report.Warnings.Add("文档没有可压缩的图片，无损下限已超过目标大小");
                WriteOut(dstPath ?? DefaultDst(srcPath), best, report, fingerprintBefore, progress);
                return Finish(report, best, target, -1);
            }

            // 单图内部不再并行（见 ImagePerf）；图间并行度按可用物理内存现算，兼顾速度与峰值内存
            int parallel = ImageMemory.PlanParallelism(images, Environment.ProcessorCount);
            progress?.Report(new(14, $"准备图片压缩档位（{parallel} 路并行）…"));
            var (Downs, photoOnlyFrom) = DisplayLadder(opt.MinDisplayPct);
            var slots = SlotLayout.Build(Downs, Qualities,
                opt.AllowDownscale, opt.AllowWebP && WebPAvailable.IsSupported,
                photoOnlyFrom,
                skipWebPVariant: q => q % 2 == 1); // 大文档下 WebP 变体只在半数质量档参编，档位规模减半
            var plan = new LadderPlan
            {
                AllowLossyTiers = true,
                AllowDownscale = opt.AllowDownscale,
                AllowWebP = opt.AllowWebP && WebPAvailable.IsSupported,
                AllowWebPAlphaLossy = opt.AllowWebP && WebPAvailable.IsSupported,
                DownFactors = Downs,
                Qualities = Qualities,
                MinDisplayPct = opt.MinDisplayPct,
                Slots = slots
            };
            foreach (var im in images) im.InitLadder(slots, plan);

            int done = 0, total = images.Count;
            int failed = MediaImage.PrepAll(images, parallel, _ =>
            {
                int d = Interlocked.Increment(ref done);
                if (d % Math.Max(1, total / 40) == 0 || d == total)
                    progress?.Report(new(14 + (int)(60.0 * d / total), $"编码图片 {d}/{total}…"));
            }, cancel);
            if (failed > 0)
                report.Warnings.Add($"{failed} 张图片无法解析，已原样保留");
            progress?.Report(new(75, "搜索最优压缩档位…"));
            cancel.ThrowIfCancellationRequested();

            // 停靠点按体积降序排好后，"最小档"逐图不同（各图编码结果的大小关系不一致），
            // 不能再用统一的下标末尾表示
            var deepest = new int[images.Count];

            // 非媒体部件的体积与档位无关，先算一次作为基线；媒体部件按各图选定的档位增量计
            long BaseBytes()
            {
                long sum = 34 + 46L * (baseEntries.Count + origMedia.Count);
                foreach (var (name, data) in baseEntries)
                    sum += PartSize(name, data, originals, cache) + NameOverhead(name);
                return sum;
            }

            var mediaSizeMemo = new Dictionary<(int, int), long>();
            long MediaSize(int i, int slotIdx)
            {
                if (mediaSizeMemo.TryGetValue((i, slotIdx), out var hit)) return hit;
                var im = images[i];
                var bytes = im.TierBytes(slotIdx);
                long v = im.PrepFailed || im.IsUnsupported || ReferenceEquals(bytes, im.Original)
                    ? PartSize(im.PartName, im.Original, originals, cache) + NameOverhead(im.PartName)
                    : DeflatedSize(bytes, cache) + NameOverhead(RenameBase(im.PartName) + DetectExt(bytes));
                mediaSizeMemo[(i, slotIdx)] = v;
                return v;
            }

            // 分配器会逐步算档位体积，真到不了目标时等于把每档都算一遍。先用"最深档"这一档
            // 的 zip 口径体积算出真实下界（不是原始字节数，否则高估几倍会误判成不可达），
            // 明显达不到就直接走极限档，省掉整轮无谓计算
            long floorBytes = BaseBytes();
            for (int i = 0; i < images.Count; i++)
            {
                var im = images[i];
                deepest[i] = im.StopSlot(im.StopCount - 1);
                floorBytes += MediaSize(i, deepest[i]);
            }

            byte[] candidate;
            if (floorBytes > target)
            {
                candidate = BuildAt(baseEntries, origMedia, images, originals, cache, deepest,
                    RenamesFor(images, deepest), report, cancel);
                report.MinimalReachableBytes = candidate.Length;
                report.Warnings.Add(FloorBlockedMessage(candidate.LongLength));
                NoteTiers(images, deepest, report);
                foreach (var im in images) im.Dispose();
                WriteOut(dstPath ?? DefaultDst(srcPath), candidate, report, fingerprintBefore, progress);
                return Finish(report, candidate, target, deepest.Max());
            }

            progress?.Report(new(76, "按每张图的画质收益分配档位…"));
            var alloc = TierAllocator.Run(images, MediaSize, BaseBytes(), target, cancel,
                _ => progress?.Report(new(78, "按每张图的画质收益分配档位…")));
            if (!alloc.Reached)
            {
                candidate = BuildAt(baseEntries, origMedia, images, originals, cache, deepest,
                    RenamesFor(images, deepest), report, cancel);
                report.MinimalReachableBytes = candidate.Length;
                report.Warnings.Add(FloorBlockedMessage(candidate.LongLength));
                NoteTiers(images, deepest, report);
                foreach (var im in images) im.Dispose();
                WriteOut(dstPath ?? DefaultDst(srcPath), candidate, report, fingerprintBefore, progress);
                return Finish(report, candidate, target, deepest.Max());
            }

            progress?.Report(new(82, "构建输出文件…"));
            int[] chosen = alloc.Slots;
            candidate = BuildAt(baseEntries, origMedia, images, originals, cache, chosen,
                RenamesFor(images, chosen), report, cancel);
            int guard = 0;
            // 估算与真实包体差在 zip 头尾、rels 改写和 [Content_Types] 增量上；超了就按同一优先级推进，
            // 并把真实包体回灌给估算器，避免"以为已达标"而停在超标的档位上
            while (candidate.Length > target && guard++ < 24)
            {
                alloc.Calibrate(candidate.Length);
                if (!alloc.Advance()) break;
                chosen = alloc.Slots;
                candidate = BuildAt(baseEntries, origMedia, images, originals, cache, chosen,
                    RenamesFor(images, chosen), report, cancel);
            }

            if (candidate.Length > target)
            {
                report.MinimalReachableBytes = candidate.Length;
                report.Warnings.Add(FloorBlockedMessage(candidate.LongLength));
            }
            NoteTiers(images, chosen, report);
            int deepestUsed = chosen.Length == 0 ? 0 : chosen.Max();
            foreach (var im in images) im.Dispose();
            WriteOut(dstPath ?? DefaultDst(srcPath), candidate, report, fingerprintBefore, progress);
            return Finish(report, candidate, target, deepestUsed);
        }

        foreach (var im in images) im.Dispose();
        WriteOut(dstPath ?? DefaultDst(srcPath), best, report, fingerprintBefore, progress);
        return Finish(report, best, target, 0);
    }

    private static int NameOverhead(string name) => 30 + Encoding.UTF8.GetByteCount(name);

    private static long DeflatedSize(byte[] data, ZipUtil.CompressCache cache) =>
        ZipUtil.DeflateLength(data, cache);

    /// <summary>Build 口径的条目压缩大小：未改动条目复用原始存储字节，其余为 deflate 结果。</summary>
    private static long PartSize(string name, byte[] data,
        IReadOnlyDictionary<string, ZipUtil.Raw>? originals, ZipUtil.CompressCache cache)
    {
        if (name.EndsWith('/')) return 0;
        if (originals != null && originals.TryGetValue(name, out var raw) && ReferenceEquals(raw.Decoded, data))
            return raw.StoredBytes.Length;
        return DeflatedSize(data, cache);
    }

    private static Dictionary<string, string> RenamesFor(List<MediaImage> images, int[] alloc)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < images.Count; i++)
        {
            var im = images[i];
            if (im.PrepFailed || im.IsUnsupported) continue;
            var bytes = im.TierBytes(alloc[i]);
            if (ReferenceEquals(bytes, im.Original)) continue; // 原样保留，不改名
            string newName = RenameBase(im.PartName) + DetectExt(bytes);
            if (newName != im.PartName) map[im.PartName] = newName;
        }
        return map;
    }

    private static string RenameBase(string partName)
    {
        int dot = partName.LastIndexOf('.');
        return dot > partName.LastIndexOf('/') ? partName.Substring(0, dot) : partName;
    }

    /// <summary>档位分布写进报告，便于看出"逐图分配"确实把小图/截图留在了浅档。</summary>
    private static void NoteTiers(List<MediaImage> images, int[] alloc, CompressReport report)
    {
        int kept = 0, light = 0, medium = 0, heavy = 0;
        for (int i = 0; i < images.Count; i++)
        {
            var im = images[i];
            if (im.PrepFailed || im.IsUnsupported || ReferenceEquals(im.TierBytes(alloc[i]), im.Original)) { kept++; continue; }
            double cost = im.TierCost(alloc[i]);
            if (cost <= 0.5) light++; else if (cost <= 1.2) medium++; else heavy++;
        }
        report.Actions.Add($"图片档位：原样保留 {kept}、轻度 {light}、中度 {medium}、较深 {heavy}（逐图按画质收益分配）");
    }

    private static byte[] BuildAt(List<KeyValuePair<string, byte[]>> baseEntries,
        List<KeyValuePair<string, byte[]>> origMedia, List<MediaImage> images,
        Dictionary<string, ZipUtil.Raw> originals, ZipUtil.CompressCache cache, int[] alloc,
        Dictionary<string, string> rename, CompressReport report,
        CancellationToken cancel)
    {
        var chosenBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (int i = 0; i < images.Count; i++)
        {
            var im = images[i];
            if (!im.PrepFailed && !im.IsUnsupported) chosenBytes[im.PartName] = im.TierBytes(alloc[i]);
        }
        var overrides = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var extras = new List<KeyValuePair<string, byte[]>>();
        var mediaFinal = new List<KeyValuePair<string, byte[]>>(origMedia.Count);

        foreach (var (name, data) in origMedia)
        {
            cancel.ThrowIfCancellationRequested();
            var content = chosenBytes.TryGetValue(name, out var cb) ? cb : data;
            if (rename.TryGetValue(name, out var newName))
                extras.Add(new(newName, content));
            else
                mediaFinal.Add(new(name, content));
        }

        if (rename.Count > 0)
        {
            foreach (var (name, data) in baseEntries)
            {
                if (name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                {
                    var rew = RewriteRels(name, data, rename);
                    if (rew != null) overrides[name] = rew;
                }
                else if (name == "[Content_Types].xml")
                {
                    var rew = EnsureDefaults(data, rename);
                    if (rew != null) overrides[name] = rew;
                }
            }
            int webpCount = 0, jpegCount = 0;
            foreach (var (newName, _) in extras)
            {
                string ext = Path.GetExtension(newName).ToLowerInvariant();
                if (ext == ".webp") webpCount++;
                else if (ext == ".jpeg") jpegCount++;
            }
            // 达标后仍可能因实际体积回构建，同类结论保留最后一次计数即可
            void Note(string tail, int count)
            {
                for (int i = 0; i < report.Actions.Count; i++)
                    if (report.Actions[i].EndsWith(tail, StringComparison.Ordinal))
                    {
                        report.Actions[i] = $"{count} {tail}";
                        return;
                    }
                report.Actions.Add($"{count} {tail}");
            }
            if (webpCount > 0) Note("张图片使用 WebP 格式（需 Word 2016+ 查看）", webpCount);
            if (jpegCount > 0) Note("张图片转为 JPEG 格式", jpegCount);
        }

        // 媒体条目完全由 mediaFinal + extras 提供（baseEntries 不含媒体），改名即自然剔除原名
        return ZipUtil.Build(baseEntries, overrides, mediaFinal.Concat(extras).ToList(), originals, cache);
    }

    /// <summary>把某个 .rels（部件名 name）中指向被改名媒体的 Target 换成新相对路径；无变化返回 null。
    /// Target 值的引号可能是单引号（部分工具生成的 rels），按原引号写回。</summary>
    internal static byte[]? RewriteRels(string relsName, byte[] data, Dictionary<string, string> renameMap)
    {
        string owner = ReferenceGraph.OwnerPartOfRels(relsName);
        string ownerDir = ReferenceGraph.DirOf(owner);
        var xml = Encoding.UTF8.GetString(data);
        bool changed = false;
        foreach (var (oldPart, newPart) in renameMap)
        {
            string oldRel = EscapeAttr(MakeRelative(ownerDir, oldPart));
            string newRel = EscapeAttr(MakeRelative(ownerDir, newPart));
            var rx = new System.Text.RegularExpressions.Regex(
                "Target=([\"'])" + System.Text.RegularExpressions.Regex.Escape(oldRel) + "\\1");
            var m = rx.Matches(xml);
            if (m.Count == 0) continue;
            xml = rx.Replace(xml, mm => "Target=" + mm.Groups[1].Value + newRel + mm.Groups[1].Value);
            changed = true;
        }
        return changed ? Encoding.UTF8.GetBytes(xml) : null;
    }

    private static string MakeRelative(string ownerDir, string absPart)
    {
        if (ownerDir.Length == 0) return absPart;
        if (absPart.StartsWith(ownerDir + "/", StringComparison.Ordinal))
            return absPart.Substring(ownerDir.Length + 1);
        return "../" + absPart;
    }

    /// <summary>在 [Content_Types].xml 中补齐新扩展名的 Default 映射；无变化返回 null。</summary>
    internal static byte[]? EnsureDefaults(byte[] ctBytes, Dictionary<string, string> renameMap)
    {
        var ct = Encoding.UTF8.GetString(ctBytes);
        var needed = new HashSet<string>();
        foreach (var newPart in renameMap.Values)
        {
            string ext = Path.GetExtension(newPart).TrimStart('.').ToLowerInvariant();
            if (ext.Length > 0) needed.Add(ext);
        }
        bool changed = false;
        var sb = new StringBuilder(ct);
        foreach (var ext in needed)
        {
            string probe = "Extension=[\"']" + ext + "[\"']";
            if (!System.Text.RegularExpressions.Regex.IsMatch(ct, probe))
            {
                string mime = ext switch
                {
                    "png" => "image/png",
                    "jpeg" or "jpg" => "image/jpeg",
                    "webp" => "image/webp",
                    _ => "application/octet-stream"
                };
                int idx = sb.ToString().IndexOf("</Types>", StringComparison.Ordinal);
                if (idx > 0)
                {
                    sb.Insert(idx, $"<Default Extension=\"{ext}\" ContentType=\"{mime}\"/>");
                    ct = sb.ToString();
                    changed = true;
                }
            }
        }
        return changed ? Encoding.UTF8.GetBytes(ct) : null;
    }

    private static string EscapeAttr(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string DetectExt(byte[] b)
    {
        if (b.Length > 12 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G') return ".png";
        if (b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8) return ".jpeg";
        // RIFF <4字节长度> WEBP <VP8 |VP8L|VP8X>
        if (b.Length > 15 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
            && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P'
            && b[12] == 'V' && b[13] == 'P' && b[14] == '8') return ".webp";
        return ".png";
    }

    private static string DefaultDst(string src)
    {
        string dir = Path.GetDirectoryName(src) ?? "";
        string name = Path.GetFileNameWithoutExtension(src);
        return Path.Combine(dir, name + "_compressed" + Path.GetExtension(src));
    }

    private void WriteOut(string path, byte[] data, CompressReport report,
        Validator.DocFingerprint before, IProgress<CompressProgress>? progress = null)
    {
        progress?.Report(new(92, "校验输出完整性…"));
        if (!Validator.ZipIntegrity(data))
            throw new InvalidDataException("输出文件 zip 校验失败，已中止写出");
        var afterArc = DocxArchive.Load(new MemoryStream(data));
        var issues = Validator.Compare(before, Validator.Fingerprint(afterArc));
        if (issues.Count > 0)
            throw new InvalidDataException("内容一致性校验失败：" + string.Join("；", issues));
        report.Actions.Add("内容一致性校验通过（文本/段落/表格/图片引用数全一致）");
        File.WriteAllBytes(path, data);
        report.FinalBytes = data.Length;
        progress?.Report(new(100, "完成"));
    }

    private static CompressReport Finish(CompressReport report, byte[] data, long target, double knob)
    {
        report.KnobUsed = knob;
        report.TargetMet = target <= 0 || data.Length <= target;
        return report;
    }
}

/// <summary>媒体部件改名后，同步更新所有引用它的 .rels（对已载入 DocxArchive 就地修改，供外部复用）。</summary>
public static class RelRewriter
{
    public static void RenameMedia(DocxArchive arc, Dictionary<string, string> renameMap)
    {
        foreach (var (name, data) in arc.Entries.ToList())
        {
            if (!name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            var xml = Compressor.RewriteRels(name, data, renameMap);
            if (xml != null) arc.Set(name, xml);
        }
        if (arc.TryGet("[Content_Types].xml", out var ct))
        {
            var xml = Compressor.EnsureDefaults(ct, renameMap);
            if (xml != null) arc.Set("[Content_Types].xml", xml);
        }
    }
}
