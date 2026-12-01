using MuPDF.NET;

namespace WordCompress.Core;

public sealed partial class Compressor
{
    private sealed class PdfImage
    {
        public required int Xref { get; init; }
        public required int Page { get; init; }
        public required MediaImage Ladder { get; init; }
    }

    private CompressReport CompressPdf(string srcPath, string? dstPath, CompressOptions opt,
        IProgress<CompressProgress>? progress, CancellationToken cancel)
    {
        var report = new CompressReport { OriginalBytes = new System.IO.FileInfo(srcPath).Length };
        optProtected = opt.AllowDownscale ? opt.MinDisplayPct : 0;
        string output = dstPath ?? DefaultDst(srcPath);
        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!,
            $".{Path.GetFileNameWithoutExtension(output)}.{Guid.NewGuid():N}.tmp.pdf");
        Document? doc = null;
        var imagesForCleanup = new List<MediaImage>();
        try
        {
            progress?.Report(new(1, "读取 PDF…"));
            cancel.ThrowIfCancellationRequested();
            doc = new Document(srcPath);
            if (doc.GetSigFlags() > 0)
                report.Warnings.Add("PDF 含数字签名字段；保存修改后的副本会使原签名失效");
            var textBefore = Enumerable.Range(0, doc.PageCount).Select(i => doc[i].GetText("text")).ToArray();

            // PDF image xrefs may be painted many times and at different scales. Use the largest observed
            // display width so the downscale floor protects every occurrence of the shared image.
            var candidates = new Dictionary<int, (int page, int displayWidth)>();
            for (int p = 0; p < doc.PageCount; p++)
            {
                cancel.ThrowIfCancellationRequested();
                foreach (var info in doc[p].GetImageInfo(xrefs: true))
                {
                    if (info.Xref <= 0) continue; // inline images cannot be replaced by xref
                    int display = (int)Math.Ceiling(Math.Max(0, info.Bbox.Width) * opt.RenderDpi / 72.0);
                    if (!candidates.TryGetValue(info.Xref, out var old) || display > old.displayWidth)
                        candidates[info.Xref] = (p, display);
                }
            }

            var images = new List<PdfImage>();
            foreach (var (xref, use) in candidates)
            {
                cancel.ThrowIfCancellationRequested();
                var extracted = doc.ExtractImage(xref);
                if (extracted == null || extracted.Image == null || extracted.Image.Length == 0) continue;
                if (extracted.Smask != 0)
                {
                    report.Warnings.Add($"PDF 图片对象 {xref} 使用独立透明蒙版，已原样保留");
                    continue;
                }

                string ext = extracted.Ext.TrimStart('.').ToLowerInvariant();
                ImgKind kind = ext switch
                {
                    "png" => ImgKind.Png,
                    "jpg" or "jpeg" or "jpe" => ImgKind.Jpeg,
                    "bmp" => ImgKind.Bitmap,
                    "tif" or "tiff" => ImgKind.Tiff,
                    _ => ImgKind.Unsupported
                };
                if (kind == ImgKind.Unsupported) continue;
                var ladder = new MediaImage($"pdf-xref-{xref}.{ext}", kind, extracted.Image)
                {
                    DisplayWPx = use.displayWidth,
                    Pixels = Math.Max(0, (long)extracted.Width * (long)extracted.Height)
                };
                imagesForCleanup.Add(ladder);
                images.Add(new PdfImage { Xref = xref, Page = use.page, Ladder = ladder });
            }

            // Save a cleaned baseline. Candidate xrefs are always applied to a fresh source document below,
            // because garbage collection compacts xref numbers.
            doc.Save(temp, garbage: 3, deflate: 1, deflateImages: 1, deflateFonts: 1, useObjstms: 1);
            long baseline = new System.IO.FileInfo(temp).Length;
            progress?.Report(new(12, "无损优化完成…"));

            if (opt.TargetBytes > 0 && baseline > opt.TargetBytes && images.Count > 0)
            {
                int parallel = ImageMemory.PlanParallelism(images.Select(i => i.Ladder).ToList(), Environment.ProcessorCount);
                var (downs, photoOnlyFrom) = DisplayLadder(opt.MinDisplayPct);
                // PDF image XObjects do not support WebP. Preserve transparency by using PNG tiers only.
                var slots = SlotLayout.Build(downs, Qualities, opt.AllowDownscale, false, photoOnlyFrom);
                var plan = new LadderPlan
                {
                    AllowLossyTiers = opt.AllowOpaqueLossy,
                    AllowDownscale = opt.AllowDownscale,
                    AllowWebP = false,
                    AllowWebPAlphaLossy = false,
                    DownFactors = downs,
                    Qualities = Qualities,
                    MinDisplayPct = opt.MinDisplayPct,
                    Slots = slots
                };
                foreach (var image in images) image.Ladder.InitLadder(slots, plan);
                int done = 0;
                int failed = MediaImage.PrepAll(images.Select(i => i.Ladder).ToList(), parallel, _ =>
                {
                    int n = Interlocked.Increment(ref done);
                    progress?.Report(new(14 + (int)(55.0 * n / images.Count), $"编码 PDF 图片 {n}/{images.Count}…"));
                }, cancel);
                if (failed > 0) report.Warnings.Add($"{failed} 张 PDF 图片无法解析，已原样保留");

                long imageBase = baseline - images.Sum(i => (long)i.Ladder.Original.Length);
                var allocator = TierAllocator.Run(images.Select(i => i.Ladder).ToList(),
                    (i, slot) => images[i].Ladder.TierSize(slot), imageBase, opt.TargetBytes, cancel);
                int[] chosen = allocator.Slots;
                int deepest = chosen.Length == 0 ? 0 : chosen.Max();

                void ApplyAndSave()
                {
                    using var candidate = new Document(srcPath);
                    for (int i = 0; i < images.Count; i++)
                    {
                        var image = images[i];
                        if (!image.Ladder.PrepFailed && !image.Ladder.IsUnsupported)
                            candidate[image.Page].ReplaceImage(image.Xref, stream: image.Ladder.TierBytes(chosen[i]));
                    }
                    candidate.Save(temp, garbage: 3, deflate: 1, deflateImages: 1, deflateFonts: 1, useObjstms: 1);
                }

                ApplyAndSave();
                long actual = new System.IO.FileInfo(temp).Length;
                while (actual > opt.TargetBytes)
                {
                    cancel.ThrowIfCancellationRequested();
                    allocator.Calibrate(actual);
                    bool advanced = false;
                    while (allocator.Estimate > opt.TargetBytes && allocator.Advance()) advanced = true;
                    if (!advanced) break;
                    chosen = allocator.Slots;
                    deepest = chosen.Length == 0 ? deepest : chosen.Max();
                    ApplyAndSave();
                    actual = new System.IO.FileInfo(temp).Length;
                }
                if (deepest > 0) report.Actions.Add($"PDF 图片档位：已按页面显示尺寸与质量收益分配（最深档 {deepest}）");
            }

            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(92, "校验 PDF 文本与页数…"));
            using (var verify = new Document(temp))
            {
                if (verify.PageCount != textBefore.Length)
                    throw new InvalidDataException($"PDF 页数发生变化：{textBefore.Length} -> {verify.PageCount}");
                for (int i = 0; i < textBefore.Length; i++)
                    if (!StringComparer.Ordinal.Equals(textBefore[i], verify[i].GetText("text")))
                        throw new InvalidDataException($"PDF 第 {i + 1} 页文本校验失败，已中止写出");
            }

            File.Move(temp, output, overwrite: true);
            report.FinalBytes = new System.IO.FileInfo(output).Length;
            report.Actions.Add("PDF 页数和逐页文本校验通过；文字/矢量内容由 PDF 对象流保留");
            report.TargetMet = opt.TargetBytes <= 0 || report.FinalBytes <= opt.TargetBytes;
            report.MinimalReachableBytes = report.TargetMet ? 0 : report.FinalBytes;
            if (!report.TargetMet)
                report.Warnings.Add($"在可压缩 PDF 图片档位下仍未达到目标，当前为 {report.FinalBytes / 1048576.0:0.00}MB");
            progress?.Report(new(100, "完成"));
            return report;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException($"PDF 无法压缩：{ex.Message}", ex);
        }
        finally
        {
            doc?.Close();
            foreach (var image in imagesForCleanup) image.Dispose();
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { /* Preserve the original compression error if MuPDF still owns the temp handle. */ }
            }
        }
    }
}
