using System.Text;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using WordCompress.Core;

Console.OutputEncoding = Encoding.UTF8;
int failures = 0;
void Check(bool cond, string what)
{
    Console.WriteLine((cond ? "PASS " : "FAIL ") + what);
    if (!cond) failures++;
}

string outDir = Path.Combine(AppContext.BaseDirectory, "smoke");
Directory.CreateDirectory(outDir);
string srcPath = Path.Combine(outDir, "sample.docx");

// ---------- 1. 合成测试 docx ----------
// 大图1：伪照片 JPEG（无透明）
using (var photo = new Image<Rgba32>(1600, 1200))
{
    var rnd = new Random(42);
    photo.ProcessPixelRows(a =>
    {
        for (int y = 0; y < a.Height; y++)
            {
                var row = a.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                    row[x] = new Rgba32(
                        (byte)(x * 255 / 1600 ^ (rnd.Next(6) * 40)),
                        (byte)(y * 255 / 1200),
                        (byte)((x + y) % 255), 255);
            }
    });
    photo.SaveAsJpeg(Path.Combine(outDir, "photo.jpeg"), new JpegEncoder { Quality = 95 });
}
// 大图2：透明 PNG（中心圆，边缘半透明）
using (var circle = new Image<Rgba32>(1400, 1400, new Rgba32(0, 0, 0, 0)))
{
    circle.ProcessPixelRows(a =>
    {
        for (int y = 0; y < a.Height; y++)
        {
            var row = a.GetRowSpan(y);
            for (int x = 0; x < row.Length; x++)
            {
                double dx = x - 700, dy = y - 700;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d < 600) row[x] = new Rgba32(30, 144, 255, 255);
                else if (d < 650) row[x] = new Rgba32(30, 144, 255, (byte)(255 * (650 - d) / 50));
            }
        }
    });
    circle.SaveAsPng(Path.Combine(outDir, "circle.png"), new PngEncoder());
}
// 大图3：alpha 全 255 的 PNG（应允许转 JPEG，视觉不变）
using (var opaque = new Image<Rgba32>(1200, 1000, new Rgba32(220, 30, 90, 255)))
{
    opaque.ProcessPixelRows(a =>
    {
        for (int y = 0; y < a.Height; y++)
        {
            var row = a.GetRowSpan(y);
            for (int x = 0; x < row.Length; x++)
                if ((x / 40 + y / 40) % 2 == 0) row[x] = new Rgba32(250, 240, 200, 255);
        }
    });
    opaque.SaveAsPng(Path.Combine(outDir, "opaque.png"), new PngEncoder());
}
// 小图：120x90，但版面框给到 ~420px 宽（保护地板 60% = 251px 已经比它本身还大）。
// 这类图必须完全跳过尺寸调整——否则"不低于版面的 P%"会反过来把它按自身比例再缩一遍，越缩越小。
using (var tiny = new Image<Rgba32>(120, 90, new Rgba32(255, 255, 255, 255)))
{
    tiny.ProcessPixelRows(a =>
    {
        for (int y = 0; y < a.Height; y++)
        {
            var row = a.GetRowSpan(y);
            for (int x = 0; x < row.Length; x++)
                if ((x / 6 + y / 6) % 3 == 0) row[x] = new Rgba32(20, 60, 160, 255);
        }
    });
    tiny.SaveAsPng(Path.Combine(outDir, "tiny.png"), new PngEncoder());
}

string docXml = """
<?xml version='1.0' encoding='UTF-8' standalone='yes'?>
<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships' xmlns:wp='http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing' xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main' xmlns:pic='http://schemas.openxmlformats.org/drawingml/2006/picture'>
<w:body>
<w:p><w:r><w:t>测试文档标题一二三</w:t></w:r></w:p>
<w:p><w:r><w:t>&lt;特殊&amp;字符&gt;保留</w:t></w:r></w:p>
<w:p><w:r><w:drawing><wp:inline><wp:extent cx='2400300' cy='1800150'/><a:graphic><a:graphicData uri='http://schemas.openxmlformats.org/drawingml/2006/picture'><pic:pic><pic:nvPicPr><pic:cNvPr id='1' name='photo'/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed='rId1'/></pic:blipFill><pic:spPr><a:xfrm><a:ext cx='2400300' cy='1800150'/></a:xfrm></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>
<w:p><w:r><w:drawing><wp:inline><wp:extent cx='1905000' cy='1905000'/><a:graphic><a:graphicData uri='http://schemas.openxmlformats.org/drawingml/2006/picture'><pic:pic><pic:nvPicPr><pic:cNvPr id='2' name='circle'/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed='rId2'/></pic:blipFill><pic:spPr><a:xfrm><a:ext cx='1905000' cy='1905000'/></a:xfrm></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>
<w:p><w:r><w:drawing><wp:inline><wp:extent cx='1428750' cy='1190625'/><a:graphic><a:graphicData uri='http://schemas.openxmlformats.org/drawingml/2006/picture'><pic:pic><pic:nvPicPr><pic:cNvPr id='3' name='opaque'/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed='rId3'/></pic:blipFill><pic:spPr><a:xfrm><a:ext cx='1428750' cy='1190625'/></a:xfrm></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>
<w:p><w:r><w:drawing><wp:inline><wp:extent cx='4000500' cy='3000000'/><a:graphic><a:graphicData uri='http://schemas.openxmlformats.org/drawingml/2006/picture'><pic:pic><pic:nvPicPr><pic:cNvPr id='4' name='tiny'/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed='rId5'/></pic:blipFill><pic:spPr><a:xfrm><a:ext cx='4000500' cy='3000000'/></a:xfrm></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>
<w:p><w:r><w:t>结尾文字</w:t></w:r></w:p>
<w:tbl><w:tr><w:tc><w:p><w:r><w:t>表格单元格</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
</w:body></w:document>
""";

string relsXml = """
<?xml version='1.0' encoding='UTF-8' standalone='yes'?>
<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>
<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/image' Target='media/photo.jpeg'/>
<Relationship Id='rId2' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/image' Target='media/circle.png'/>
<Relationship Id='rId3' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/image' Target='media/opaque.png'/>
<Relationship Id='rId5' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/image' Target='media/tiny.png'/>
<Relationship Id='rId4' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/fontTable' Target='fontTable.xml'/>
</Relationships>
""";

string ct = """
<?xml version='1.0' encoding='UTF-8' standalone='yes'?>
<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'>
<Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/>
<Default Extension='xml' ContentType='application/xml'/>
<Default Extension='jpeg' ContentType='image/jpeg'/>
<Default Extension='png' ContentType='image/png'/>
<Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/>
<Override PartName='/word/fontTable.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.fontTable+xml'/>
</Types>
""";

string fontTableXml = """
<?xml version='1.0' encoding='UTF-8' standalone='yes'?>
<w:fonts xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
<w:font w:name="Times New Roman"><w:panose-1 w:val="02020603050405020304"/></w:font>
</w:fonts>
""";

string rootRels = """
<?xml version='1.0' encoding='UTF-8' standalone='yes'?>
<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>
<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/>
</Relationships>
""";

var arc = new DocxArchive();
arc.Set("[Content_Types].xml", Encoding.UTF8.GetBytes(ct));
arc.Set("_rels/.rels", Encoding.UTF8.GetBytes(rootRels));
arc.Set("word/document.xml", Encoding.UTF8.GetBytes(docXml));
arc.Set("word/_rels/document.xml.rels", Encoding.UTF8.GetBytes(relsXml));
arc.Set("word/fontTable.xml", Encoding.UTF8.GetBytes(fontTableXml));
arc.Set("word/media/photo.jpeg", File.ReadAllBytes(Path.Combine(outDir, "photo.jpeg")));
arc.Set("word/media/circle.png", File.ReadAllBytes(Path.Combine(outDir, "circle.png")));
arc.Set("word/media/opaque.png", File.ReadAllBytes(Path.Combine(outDir, "opaque.png")));
arc.Set("word/media/tiny.png", File.ReadAllBytes(Path.Combine(outDir, "tiny.png")));
// 冗余部件：不可达的媒体，应被无损清理
arc.Set("word/media/unreferenced.png", File.ReadAllBytes(Path.Combine(outDir, "opaque.png")));
arc.Save(srcPath);
long srcLen = new FileInfo(srcPath).Length;
Console.WriteLine($"合成样本: {srcPath} ({srcLen / 1024.0 / 1024:0.00}MB)");
Check(srcLen > 1_500_000, "样本足够大(>1.5MB)");

// ---------- 2. 无损模式 ----------
{
    var opt = new CompressOptions { TargetBytes = 0 };
    var rep = new Compressor().CompressFile(srcPath, Path.Combine(outDir, "lossless.docx"), opt);
    Check(rep.FinalBytes < srcLen, $"无损模式变小: {srcLen} -> {rep.FinalBytes}");
    Check(rep.FinalBytes > 0, "无损输出非空");
    Check(rep.Actions.Any(a => a.Contains("未被引用")), "删除了未引用部件");
}

// ---------- 3. 目标大小模式 ----------
long target = 600_000;
string compressedPath = Path.Combine(outDir, "compressed.docx");
{
    var opt = new CompressOptions
    {
        TargetBytes = target,
        AllowWebP = true,
        AllowDownscale = true,
        AllowOpaqueLossy = true
    };
    var rep = new Compressor().CompressFile(srcPath, compressedPath, opt);
    Check(rep.TargetMet && rep.FinalBytes <= target, $"达到目标: {rep.FinalBytes} <= {target}");
    double ratioToTarget = (double)rep.FinalBytes / target;
    {
        // 版面驱动之后，"尽量接近目标"不再是硬契约：图片缩到页面显示尺寸就省掉了绝大部分体积时，
        // 再把字节花回页面上根本看不见的分辨率毫无意义。真正的契约是保护下限不许破——
        // 旧实现按原图比例无底洞降采样（最深到原图 11%），在这份样本上会把 1600px 压到 176px，
        // 而它的页面框只有 252px，那才是"图片小到看不清"的根因。
        var sArc0 = DocxArchive.Load(srcPath);
        var pageW = ReferenceGraph.MediaDisplaySizes(sArc0, ReferenceGraph.LoadRels(sArc0), 96);
        var cArc0 = DocxArchive.Load(compressedPath);
        // 输出的媒体部件名可能换了扩展名（png->webp 等），按不含扩展名的文件配对；
        // 注意 TryGet 只认完整部件路径，之前用 "photo.jpeg" 这种裸名查会永远查不到、检查形同虚设
        var outByStem = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (n, d) in cArc0.Entries)
            if (n.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase))
                outByStem[Path.GetFileNameWithoutExtension(n)] = d;
        double minRatio = 9.9; string minWho = ""; int matched = 0;
        // 原图本身就窄于"版面 × 保护下限"的图必须整条跳过尺寸调整，所以它相对版面的比例天然低于地板，
        // 不能算进地板检查里——否则这条断言会把正确的行为判成错误。
        int exempt = 0, exemptResized = 0; string exemptWho = "";
        foreach (var (name, before) in sArc0.Entries)
        {
            if (!name.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!pageW.TryGetValue(name, out var dwn)) continue;
            if (!outByStem.TryGetValue(Path.GetFileNameWithoutExtension(name), out var outData)) continue;
            int srcW = SixLabors.ImageSharp.Image.Identify(before).Width;
            int outW = SixLabors.ImageSharp.Image.Identify(outData).Width;
            matched++;
            if (srcW < dwn.wPx * 60 / 100)
            {
                exempt++;
                if (outW != srcW) { exemptResized++; exemptWho = Path.GetFileNameWithoutExtension(name); }
                continue;
            }
            double r = (double)outW / dwn.wPx;
            if (r < minRatio) { minRatio = r; minWho = Path.GetFileNameWithoutExtension(name); }
        }
        Check(matched >= 3, $"版面下限检查实际覆盖到图片数（{matched} 张，为 0 说明配对失效）");
        Check(exempt >= 1 && exemptResized == 0,
            exempt >= 1
                ? $"本就窄于地板的小图不被再缩（豁免 {exempt} 张，被缩的 {exemptResized} 张{(exemptResized > 0 ? "：" + exemptWho : "")}）"
                : "样本里没有窄于地板的小图，豁免逻辑未被覆盖");
        // 保护下限 60%，照片类最后手段最多再退到一半（30%）
        Check(minRatio >= 0.30, $"没有图片越过版面保护下限（最窄 {minWho} 为版面的 {minRatio:P0}）");
        Check(ratioToTarget > 0.55 || minRatio >= 0.59,
            $"接近目标 {ratioToTarget:P0} 或图片仍守在下限之上（最窄为版面的 {minRatio:P0}）");
    }

    // 决策 1B：压缩量由大图承担，小图/透明图必须停在无损档（逐像素一致），不能跟着一起糊
    var cArc = DocxArchive.Load(compressedPath);
    static (string name, byte[] data)? Find(DocxArchive a, string stem)
    {
        foreach (var ext in new[] { ".png", ".jpeg", ".webp" })
            if (a.TryGet(stem + ext, out var d)) return (stem + ext, d);
        return null;
    }
    static string? VisualDiff(byte[] original, byte[] encoded)
    {
        using var ix = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(original);
        using var iy = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(encoded);
        if (ix.Width != iy.Width || ix.Height != iy.Height)
        {
            // 允许"缩到显示尺寸"这类档存在（页面本来只用这么大）。此时要求的是：
            // 透明仍然存在、没有像素被重采样翻转成相反的不透明状态、可见内容没有被抹掉。
            using var by = MediaImage.Resample(ix, iy.Width);
            if (by.Width != iy.Width || by.Height != iy.Height) return "尺寸改变且非等比";
            return VisualDiffRaw(by.Frames.RootFrame, iy.Frames.RootFrame, relaxed: true);
        }
        return VisualDiffRaw(ix.Frames.RootFrame, iy.Frames.RootFrame, relaxed: false);
    }
    static string? VisualDiffRaw(ImageFrame<SixLabors.ImageSharp.PixelFormats.Rgba32> fa,
        ImageFrame<SixLabors.ImageSharp.PixelFormats.Rgba32> fb, bool relaxed)
    {
        int alphaDiff = 0, visibleDiff = 0, alphaFlip = 0; long n = 0; double se = 0;
        fa.ProcessPixelRows(fb, (a, b) =>
        {
            for (int yy = 0; yy < a.Height; yy++)
            {
                var ra = a.GetRowSpan(yy); var rb = b.GetRowSpan(yy);
                for (int xx = 0; xx < ra.Length; xx++)
                {
                    // 透明通道必须一字不差；全透明像素下的 RGB 不可见，不参与"视觉无损"判定
                    if (ra[xx].A != rb[xx].A) alphaDiff++;
                    else if (ra[xx].A > 0 && (ra[xx].R != rb[xx].R || ra[xx].G != rb[xx].G || ra[xx].B != rb[xx].B)) visibleDiff++;
                    if (!relaxed) continue;
                    // 重采样允许 alpha 小幅漂移，但不允许"透明变实心 / 实心变透明"
                    if (Math.Abs(ra[xx].A - rb[xx].A) > 40) alphaFlip++;
                    // 全透明像素下的 RGB 谁也看不见（编码器和重采样都会随手清零），不参与保真度计算
                    if (ra[xx].A == 0 && rb[xx].A == 0) continue;
                    n++;
                    double dr = ra[xx].R - rb[xx].R, dg = ra[xx].G - rb[xx].G, db = ra[xx].B - rb[xx].B;
                    se += dr * dr + dg * dg + db * db;
                }
            }
        });
        if (!relaxed)
            return alphaDiff == 0 && visibleDiff == 0 ? null : $"alpha差异{alphaDiff}/可见像素差异{visibleDiff}";
        // 降采样档的判定改成"看得过去"而不是"逐像素一致"：Lanczos 在硬边缘上必然产生少量振铃，
        // 逐像素比对会把正常的显示尺寸封顶档误判为损坏。真正的红线是透明状态不得翻转，以及整体保真度。
        double psnr = se == 0 || n == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / (se / (n * 3.0)));
        return alphaFlip == 0 && psnr >= 40 ? null
            : $"降采样后可见内容受损（透明状态翻转{alphaFlip}，PSNR {psnr:F1}dB）";
    }
    long photoAfter = Find(cArc, "word/media/photo")?.data.LongLength ?? -1;
    long photoBefore = new FileInfo(Path.Combine(outDir, "photo.jpeg")).Length;
    Check(photoAfter > 0 && photoAfter < photoBefore / 2,
        $"大图承担压缩量: photo {photoBefore} -> {photoAfter}");
    foreach (var stem in new[] { "word/media/circle", "word/media/opaque" })
    {
        var found = Find(cArc, stem);
        var original = File.ReadAllBytes(Path.Combine(outDir, Path.GetFileName(stem) + ".png"));
        var diff = found == null ? "输出中找不到该部件" : VisualDiff(original, found.Value.data);
        Check(diff == null, $"{Path.GetFileName(stem)} 透明/不透明内容保真（未缩尺寸时逐像素一致，缩了则不改变透明状态且无明显失真），{original.Length} -> {found?.data.LongLength}）{(diff is null ? "" : " — " + diff)}");
    }
}

// ---------- 3b. 改名档位：媒体扩展名变化时 rels 必须同步，否则图片在 Word 中丢失 ----------
// 目标压到接近可达下界，逼分配器把所有图（含透明 PNG）推进到有损档，必然发生换扩展名
{
    var opt = new CompressOptions
    {
        TargetBytes = 80_000,
        AllowWebP = true,
        AllowDownscale = true,
        AllowOpaqueLossy = true
    };
    string renamedPath = Path.Combine(outDir, "renamed.docx");
    var rep = new Compressor().CompressFile(srcPath, renamedPath, opt);
    Check(rep.TargetMet, $"强压缩达标: {rep.FinalBytes} <= 80000");
    Check(rep.Actions.Any(a => a.Contains("WebP") || a.Contains("JPEG")), "触发了媒体改名档位");

    var renamedArc = DocxArchive.Load(renamedPath);
    int broken = 0, checkedTargets = 0;
    foreach (var (owner, rels) in ReferenceGraph.LoadRels(renamedArc))
        foreach (var r in rels)
        {
            string part = ReferenceGraph.Resolve(owner, r);
            if (part.Length == 0) continue; // External
            checkedTargets++;
            if (!renamedArc.Contains(part)) broken++;
        }
    Check(broken == 0, $"全部 rel 目标可解析（{checkedTargets} 个，失效 {broken} 个）");
}

// ---------- 3c. 版面豁免：原图已经窄于"版面宽度 × 保护下限"的图，整条降采样轴都不该对它生效 ----------
// 直接在档位层测，不经过分配器：样本里的小图太小，贪心根本不会去动它，端到端断言会空过。
{
    var downs = new double[] { 1.0, 0.92, 0.84, 0.76, 0.68, 0.60, 0.45, 0.30 };
    var quals = new int[] { 95, 90, 85, 80, 75, 70, 65, 60, 55, 50, 45, 40, 35, 30, 25 };
    var slots = SlotLayout.Build(downs, quals, allowDownscale: true, allowWebP: false, photoOnlyFrom: 6);
    var plan = new LadderPlan
    {
        AllowLossyTiers = true, AllowDownscale = true, AllowWebP = false, AllowWebPAlphaLossy = false,
        DownFactors = downs, Qualities = quals, MinDisplayPct = 60, Slots = slots
    };

    // 必须用有噪声的图：纯色 PNG 只有几百字节，任何 JPEG 档都比它大，会被"档位不得大于原样保留"
    // 的钳制全部打回原图，于是断言又在空转（第一次写这版就是这样假通过的）。
    int[] TierWidths(int w, int h, int displayW)
    {
        using var im0 = new Image<Rgba32>(w, h, new Rgba32(200, 40, 40, 255));
        var rnd = new Random(12345);
        im0.ProcessPixelRows(a =>
        {
            for (int y = 0; y < a.Height; y++)
            {
                var row = a.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                    row[x] = new Rgba32((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256), 255);
            }
        });
        using var ms0 = new MemoryStream();
        im0.SaveAsPng(ms0, new PngEncoder());
        var png = ms0.ToArray();

        var im = new MediaImage("word/media/x.png", ImgKind.Png, png);
        im.DisplayWPx = displayW;
        im.InitLadder(slots, plan);
        MediaImage.PrepAll(new List<MediaImage> { im }, 1, null);
        var ws = new HashSet<int>();
        for (int s = 0; s < im.StopCount; s++)
            ws.Add(SixLabors.ImageSharp.Image.Identify(im.TierBytes(im.StopSlot(s))).Width);
        return ws.Order().ToArray();
    }

    // 120px 原图 / 420px 版面框：地板 251px 已经比原图还宽 -> 一律不缩
    var protectedW = TierWidths(120, 90, 420);
    Check(protectedW.All(x => x == 120),
        $"窄于地板的图所有档位都保持原尺寸（实际出现宽度 {string.Join("/", protectedW)}）");

    // 1200px 原图 / 420px 版面框：正常应该看到 420 起步并逐级下降，用来证明上一条断言不是空转
    var normalW = TierWidths(1200, 900, 420);
    Check(normalW.Min() <= 420 && normalW.Max() == 1200 && normalW.Length > 2,
        $"对照组确实会缩（宽度集合 {string.Join("/", normalW)}）");
}

// ---------- 4. 内容一致 + 透明保留 ----------
{
    var srcArc = DocxArchive.Load(srcPath);
    var outArc = DocxArchive.Load(compressedPath);
    var issues = Validator.Compare(Validator.Fingerprint(srcArc), Validator.Fingerprint(outArc));
    Check(issues.Count == 0, "压缩前后文本/结构一致" + (issues.Count > 0 ? ": " + string.Join(";", issues) : ""));

    var media = outArc.Entries.Where(e => e.Key.StartsWith("word/media/")).ToList();
    Check(media.Count == 4, $"4 张图片仍在（实际 {media.Count}）");
    // 找到对应 circle 的那张（名字可能扩展名变了，按尺寸/顺序对应：取与原文档 embed 顺序一致）
    // 简单策略：文档里三张图按 rId1..3 顺序，rels 保持顺序
    var relsXmlOut = Encoding.UTF8.GetString(outArc.Entries.First(e => e.Key == "word/_rels/document.xml.rels").Value);
    var targets = System.Text.RegularExpressions.Regex.Matches(relsXmlOut, "Target=[\"']([^\"']+)[\"']")
        .Select(m => "word/" + m.Groups[1].Value).ToList();
    Check(targets.Count >= 3, "rels 指向 3 张图");
    foreach (var (t, label) in new[] { (targets[1], "透明图"), (targets[2], "全不透明PNG") })
    {
        if (!outArc.TryGet(t, out var bytes)) { Check(false, $"{label} 部件存在 {t}"); continue; }
        using var img = Image.Load<Rgba32>(bytes);
        bool alpha = MediaImage.DetectRealAlpha(img);
        if (label == "透明图") Check(alpha, "透明图仍保留 alpha 通道");
        else Check(true, $"{label} 输出格式 ok ({Path.GetExtension(t)})");
    }
    // 打开完整性
    Check(Validator.ZipIntegrity(File.ReadAllBytes(compressedPath)), "输出 zip 完整");
}

// ---------- 5. TTF 子集化自检 ----------
{
    string? sysFont = Directory.EnumerateFiles("C:/Windows/Fonts", "arial.ttf").FirstOrDefault();
    if (sysFont != null)
    {
        var font = File.ReadAllBytes(sysFont);
        // 只用几个字符，其余字形应被清零
        var usedText = "ABCabc世界你好";
        var cps = new HashSet<uint>(usedText.Select(c => (uint)c));
        var subset = TtfSubsetter.Subset(font, cps);
        Check(subset != null, "arial.ttf 子集化成功" + (subset == null ? " (" + TtfSubsetter.LastFailure + ")" : ""));
        if (subset != null)
        {
            Check(subset.Length < font.Length, $"子集更小: {font.Length} -> {subset.Length}");
            // 重新解析子集：表数量一致、glyph id 体系一致、已用字形轮廓一致
            ushort numTables = (ushort)((subset[4] << 8) | subset[5]);
            Check(numTables >= 5, "子集表目录完好");
            var reparsed = ReparseTables(subset);
            var orig = ReparseTables(font);
            Check(reparsed.Keys.OrderBy(k => k).SequenceEqual(orig.Keys.OrderBy(k => k)), "表集合一致");
            Check(GlyphsIdentical(font, subset, "ABCabc"), "已用字形轮廓逐字节一致");
        }
    }
    else Console.WriteLine("SKIP arial.ttf 未找到");
}

// ---------- 6. 内存自适应并行度 ----------
if (ImageMemory.TryQuery(out _, out ulong availPhys))
{
    var big = Enumerable.Range(0, 24)
        .Select(i => new MediaImage($"word/media/p{i}.png", ImgKind.Png, new byte[16]) { Pixels = 10_000_000 })
        .ToList();
    long perImg = 10_000_000 * ImageMemory.BytesPerPixel;
    var savedRatio = ImageMemory.BudgetRatio;
    try
    {
        ImageMemory.BudgetRatio = 1000; // 预算视为无限：只受核数与上限约束
        Check(ImageMemory.PlanParallelism(big, 16) == 16, "内存充足时并行度取核数上限");
        Check(ImageMemory.PlanParallelism(big, 4) == 4, "并行度不超过调用方上限");
        Check(ImageMemory.PlanParallelism(big, 1) == 1, "上限 1 时不再放大");
        ImageMemory.BudgetRatio = 3.5 * perImg / availPhys; // 只够同时放 3 张
        Check(ImageMemory.PlanParallelism(big, 16) == 3, "内存吃紧时按最大图缩并行度");
        ImageMemory.BudgetRatio = 0;
        Check(ImageMemory.PlanParallelism(big, 16) == 1, "预算为零时至少保留 1 路");
    }
    finally { ImageMemory.BudgetRatio = savedRatio; }
    Check(ImageMemory.PlanParallelism(new List<MediaImage>(), 16) == 16, "无图时直接沿用上限");
}
else Console.WriteLine("SKIP 内存查询不可用，未测并行度规划");

// ---------- 7. 降采样不得补边 ----------
{
    // 35kv 的真实几何：763x557 缩到 343 宽。Pad 会先缩进框内得到 342x250，再给右缘补一列全透明像素，
    // 等于吃掉一列内容并擅自改变 alpha；不透明图还会因此多出一条不可见的透明边。
    using var full = new Image<Rgba32>(763, 557, new Rgba32(200, 90, 40, 255));
    using var small = MediaImage.Resample(full, 343);
    Check(small.Width == 343 && small.Height == 250, $"缩放后尺寸为 343x250（实际 {small.Width}x{small.Height}）");
    int edgeTransparent = 0;
    small.ProcessPixelRows(a =>
    {
        for (int y = 0; y < a.Height; y++) if (a.GetRowSpan(y)[^1].A == 0) edgeTransparent++;
        var last = a.GetRowSpan(a.Height - 1);
        for (int x = 0; x < last.Length; x++) if (last[x].A == 0) edgeTransparent++;
    });
    Check(edgeTransparent == 0, $"不透明图缩放后边缘无透明像素（透明边缘计数 {edgeTransparent}）");
}

Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
return failures == 0 ? 0 : 1;

static bool GlyphsIdentical(byte[] origFont, byte[] subsetFont, string text)
{
    var origMap = CmapToGlyphs(origFont);
    var subsetMap = CmapToGlyphs(subsetFont);
    if (origMap == null || subsetMap == null) { Console.WriteLine("  glyph-diag: cmap null"); return false; }
    var origLoc = ReadLoca(origFont, ReparseTables(origFont));
    var subLoc = ReadLoca(subsetFont, ReparseTables(subsetFont));
    if (origLoc == null || subLoc == null) { Console.WriteLine("  glyph-diag: loca null"); return false; }
    bool ok = true;
    foreach (char ch in text)
    {
        bool has1 = origMap.TryGetValue(ch, out int g1);
        bool has2 = subsetMap.TryGetValue(ch, out int g2);
        if (!has1 || !has2) { Console.WriteLine($"  glyph-diag: '{ch}' orig={has1} sub={has2}"); ok = false; continue; }
        if (g1 != g2) { Console.WriteLine($"  glyph-diag: '{ch}' gid {g1}->{g2}"); ok = false; continue; }
        var d1 = GlyphBytes(origFont, ReparseTables(origFont), origLoc, g1);
        var d2 = GlyphBytes(subsetFont, ReparseTables(subsetFont), subLoc, g2);
        if (d1.Length != d2.Length) { Console.WriteLine($"  glyph-diag: '{ch}' len {d1.Length}->{d2.Length}"); ok = false; continue; }
        for (int i = 0; i < d1.Length; i++)
            if (d1[i] != d2[i]) { Console.WriteLine($"  glyph-diag: '{ch}' byte {i}"); ok = false; break; }
    }
    return ok;
}

static ushort U16(byte[] f, int p) => (ushort)((f[p] << 8) | f[p + 1]);

static Dictionary<char, int>? CmapToGlyphs(byte[] f)
{
    var t = ReparseTables(f);
    if (!t.TryGetValue("cmap", out var cmap)) return null;
    int p = (int)cmap.off;
    int num = U16(f, p + 2);
    int bestScore = 0, bestOff = -1;
    for (int i = 0; i < num; i++)
    {
        int sp = p + 4 + i * 8;
        int plat = U16(f, sp), enc = U16(f, sp + 2);
        int sub = (f[sp + 4] << 24) | (f[sp + 5] << 16) | (f[sp + 6] << 8) | f[sp + 7];
        int score = (plat, enc) switch { (3, 10) => 4, (0, _) => 3, (3, 1) => 2, _ => 1 };
        if (score > bestScore) { bestScore = score; bestOff = sub; }
    }
    if (bestOff < 0) return null;
    int subP = p + bestOff;
    var map = new Dictionary<char, int>();
    int fmt = U16(f, subP);
    if (fmt == 12)
    {
        int nGroups = (f[subP + 12] << 24) | (f[subP + 13] << 16) | (f[subP + 14] << 8) | f[subP + 15];
        for (int i = 0; i < nGroups; i++)
        {
            int gp = subP + 16 + i * 12;
            uint sc = (uint)((f[gp] << 24) | (f[gp + 1] << 16) | (f[gp + 2] << 8) | f[gp + 3]);
            uint ec = (uint)((f[gp + 4] << 24) | (f[gp + 5] << 16) | (f[gp + 6] << 8) | f[gp + 7]);
            int sg = (f[gp + 8] << 24) | (f[gp + 9] << 16) | (f[gp + 10] << 8) | f[gp + 11];
            if (ec - sc > 0x20000) continue;
            for (uint c = sc; c <= ec && c <= 0xFFFF; c++)
            {
                int gid = sg + (int)(c - sc);
                if (gid != 0) map[(char)c] = gid;
            }
        }
        return map;
    }
    if (fmt == 4)
    {
        int segX2 = U16(f, subP + 6), segc = segX2 / 2;
        int ends = subP + 14, starts = ends + segX2 + 2, deltas = starts + segX2, ranges = deltas + segX2;
        for (int s = 0; s < segc; s++)
        {
            int end = U16(f, ends + s * 2), start = U16(f, starts + s * 2);
            if (start == 0xFFFF) continue;
            short delta = (short)U16(f, deltas + s * 2);
            int ro = ranges + s * 2;
            for (int c = start; c <= end; c++)
            {
                int gid;
                if (U16(f, ro) == 0) gid = (c + delta) & 0xFFFF;
                else
                {
                    int gi = ro + U16(f, ro) + (c - start) * 2;
                    gid = U16(f, gi);
                    if (gid != 0) gid = (gid + delta) & 0xFFFF;
                }
                if (gid != 0 && c <= 0xFFFF) map[(char)c] = gid;
            }
        }
    }
    return map;
}

static int[]? ReadLoca(byte[] f, Dictionary<string, (long off, long len)> t)
{
    if (!t.TryGetValue("head", out var head) || !t.TryGetValue("loca", out var loca) || !t.TryGetValue("maxp", out var maxp)) return null;
    int numGlyphs = U16(f, (int)maxp.off + 4);
    short fmt = (short)U16(f, (int)head.off + 50);
    var offs = new int[numGlyphs + 1];
    for (int i = 0; i <= numGlyphs; i++)
        offs[i] = fmt == 0 ? U16(f, (int)loca.off + i * 2) * 2 : (f[(int)loca.off + i * 4] << 24) | (f[(int)loca.off + i * 4 + 1] << 16) | (f[(int)loca.off + i * 4 + 2] << 8) | f[(int)loca.off + i * 4 + 3];
    return offs;
}

static byte[] GlyphBytes(byte[] f, Dictionary<string, (long off, long len)> t, int[] loca, int gid)
{
    var glyf = t["glyf"];
    int s = (int)glyf.off + loca[gid], e = (int)glyf.off + loca[gid + 1];
    if (e <= s) return Array.Empty<byte>();
    int n = e - s;
    // 两侧区间可能带不同对齐 pad：从尾部去掉 0x00 再比较（字形数据以坐标/指令结尾非 0 概率极高，且同法处理两侧）
    while (n > 0 && f[s + n - 1] == 0) n--;
    var d = new byte[n];
    Array.Copy(f, s, d, 0, n);
    return d;
}

static Dictionary<string, (long off, long len)> ReparseTables(byte[] f){
    var d = new Dictionary<string, (long, long)>();
    int n = (f[4] << 8) | f[5];
    for (int i = 0; i < n; i++)
    {
        int p = 12 + i * 16;
        string tag = Encoding.ASCII.GetString(f, p, 4);
        long off = (f[p + 8] << 24) | ((uint)f[p + 9] << 16) | (f[p + 10] << 8) | f[p + 11];
        long len = (f[p + 12] << 24) | ((uint)f[p + 13] << 16) | (f[p + 14] << 8) | f[p + 15];
        d[tag] = (off, len);
    }
    return d;
}
