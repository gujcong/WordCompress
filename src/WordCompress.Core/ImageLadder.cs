using System.Runtime.InteropServices;
using System.Threading;
using MozJpegSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace WordCompress.Core;

public enum ImgKind { Png, Jpeg, Gif, Bitmap, Tiff, Emf, Wmf, Svg, Unsupported }

/// <summary>内容类别：截图/示意图/图表类在低质量有损下文字边缘最先糊，需要区别对待。</summary>
public enum ImgClass { Photo, Graphic }

/// <summary>从 docx 存档收集媒体图片；不动 EMF/WMF/SVG（保真优先）。</summary>
public static class ImageMagician
{
    public static List<MediaImage> Collect(DocxArchive arc, CompressOptions opt)
    {
        var list = new List<MediaImage>();
        foreach (var (name, data) in arc.Entries)
        {
            if (!name.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase)) continue;
            string ext = Path.GetExtension(name).ToLowerInvariant();
            ImgKind kind = ext switch
            {
                ".png" => ImgKind.Png,
                ".jpg" or ".jpeg" or ".jfif" => ImgKind.Jpeg,
                ".gif" => ImgKind.Gif,
                ".bmp" => ImgKind.Bitmap,
                ".tiff" or ".tif" => ImgKind.Tiff,
                ".emf" => ImgKind.Emf,
                ".wmf" => ImgKind.Wmf,
                ".svg" => ImgKind.Svg,
                _ => ImgKind.Unsupported
            };
            if (kind is ImgKind.Emf or ImgKind.Wmf or ImgKind.Svg or ImgKind.Unsupported)
            {
                list.Add(new MediaImage(name, kind, data)); // 原样保留
                continue;
            }
            list.Add(new MediaImage(name, kind, data) { Pixels = ProbePixels(data) });
        }
        return list;
    }

    /// <summary>只读文件头拿像素数（用于估算编码期的位图驻留），不做整帧解码。</summary>
    private static long ProbePixels(byte[] data)
    {
        try
        {
            var info = Image.Identify(data);
            return (long)info.Width * info.Height;
        }
        catch { return 0; }
    }
}

/// <summary>档位编码的性能旋钮。外层已按图片并行，单图内部再并行只会造成线程争用。</summary>
public static class ImagePerf
{
    /// <summary>单张图片解码/缩放/编码可用的内部线程数。</summary>
    public static int InnerParallelism { get; set; } = 1;

    /// <summary>WebP 有损编码的搜索强度：越大文件越小但明显更慢。
    /// 68MB 实测 Level4→Level2 编码耗时 273s→105s，同档位体积仅 +3%，故取 Level2。</summary>
    public static WebpEncodingMethod WebPMethod { get; set; } = WebpEncodingMethod.Level2;

    /// <summary>WebP 无损档的搜索强度，与有损档分开取：无损就是无损，档位选择只影响体积与耗时。
    /// 真实语料实测 Level0 相对 PNG 为 0.30x 耗时 / 0.73x 体积，Level2 为 0.77x 耗时 / 0.69x 体积——
    /// 多花 2.5 倍时间只换来 4% 体积，且无损档只是"不更差"的兜底，不必为它拖慢整个编码阶段。</summary>
    public static WebpEncodingMethod WebPLosslessMethod { get; set; } = (WebpEncodingMethod)0;

    /// <summary>图形类（截图/示意图/图表）的不透明 JPEG 是否用 4:4:4（关闭色度抽样）。
    /// 实测（真实语料 14 张最大图，等体积对比）：4:4:4 相对"体积对齐的 4:2:0 高质量档"
    /// 色度 SSIM 0.9814 vs 0.9653（+0.016），亮度 SSIM 0.9496 vs 0.9588（-0.009）——
    /// 即同预算下把比特从亮度细节挪到色度边缘。彩色文字的糊边是色度渗色，亮度不敏感，
    /// 所以这一档只对图形类开；照片类亮度更值钱，保持默认 4:2:0。</summary>
    public static bool GraphicJpeg444 { get; set; } = true;

    /// <summary>是否用 MozJPEG（原生 turbojpeg）编 JPEG。默认关：
    /// 单图微基准里 MozJPEG 同体积下亮度与色度 SSIM 都更好（小 27-39%），
    /// 但整包 68MB→10MB 实测下来它并不划算——色度确实更好（均值 0.9961 vs 0.9949，最低 0.9714 vs 0.9566），
    /// 亮度却更差（0.9883/0.8058 vs 0.9902/0.8766），PSNR 38.0 vs 38.8，而耗时 178s vs 30s、峰值内存 2.7GB vs 1.5GB。
    /// 共享同一条质量梯时它的 trellis 编码只是把字节从亮度挪到色度，并不 Overall 更好，所以不默认开启。
    /// 想要更好的彩色边缘可以再打开。</summary>
    public static bool UseMozJpeg { get; set; } = false;
}

/// <summary>MozJPEG 封装：TJCompressor 每次编码都要新建实例，代价很小但线程内复用更省。
/// 原生库缺失或抛错时记为不可用并永久退回 ImageSharp，不让一张图搞垮整批压缩。</summary>
internal static class MozJpeg
{
    [ThreadStatic] private static TJCompressor? _cmp;

    public static bool Available { get; internal set; } = Probe();

    private static bool Probe()
    {
        try
        {
            var px = new byte[8 * 8 * 3];
            for (int i = 0; i < px.Length; i++) px[i] = (byte)(i * 7);
            return Encode(px, 8, 8, 8, 75, false).Length > 0;
        }
        catch { return false; }
    }

    public static byte[] Encode(byte[] rgbRows, int stride, int w, int h, int quality, bool chroma444)
    {
        var c = _cmp ??= new TJCompressor();
        var dest = new byte[rgbRows.Length + 4096]; // 4:4:4 高质量时 turbojpeg 的自分配缓冲会不够
        int len = c.Compress(rgbRows.AsSpan(), dest.AsSpan(), stride, w, h, TJPixelFormat.RGB,
            chroma444 ? TJSubsamplingOption.Chrominance444 : TJSubsamplingOption.Chrominance420,
            quality, TJFlags.None).Length;
        return dest[..len];
    }
}

/// <summary>图间并行度的内存自适应。一张图在解码/缩放/编码期间会同时驻留原图 RGBA、
/// 当前降采样档位 RGBA、不透明化 Rgb24 与编码器临时缓冲，峰值内存与并行度近似线性，
/// 所以并行度取"可用物理内存装得下几份最大的图"。编码产物本身占的内存与并行度无关，
/// 不在这份预算内。</summary>
public static class ImageMemory
{
    /// <summary>每像素的峰值驻留字节：真实文档最大图 3.1MP，4 路并行实测位图驻留约 76MB/路（≈24 字节/像素），
    /// 取 32 留余量。</summary>
    public static long BytesPerPixel { get; set; } = 32;

    /// <summary>允许位图占用的可用物理内存比例，其余留给系统与其他进程。</summary>
    public static double BudgetRatio { get; set; } = 0.5;

    /// <summary>头部解析失败拿不到像素数时的保守估算。</summary>
    public static long UnknownPixels { get; set; } = 2_000_000;

    /// <summary>最坏情况是几张最大的图同时在编，按峰值驻留降序累加，装不下就少开一路。</summary>
    public static int PlanParallelism(IReadOnlyList<MediaImage> images, int maxParallel)
    {
        int cores = Math.Clamp(maxParallel, 1, 16);
        if (cores <= 1 || images.Count <= 1) return cores;
        if (!TryQuery(out _, out ulong avail)) return cores;
        long budget = (long)(avail * BudgetRatio);
        long used = 0;
        int p = 0;
        foreach (long cost in images.Select(PeakBytes).OrderDescending())
        {
            if (p >= cores) break;
            if (p > 0 && used + cost > budget) break;
            used += cost;
            p++;
        }
        return Math.Max(1, p);
    }

    public static long PeakBytes(MediaImage im) => im.IsUnsupported ? 0 :
        (im.Pixels > 0 ? im.Pixels : UnknownPixels) * BytesPerPixel;

    /// <summary>物理内存总量与当前可用量（字节）。</summary>
    public static bool TryQuery(out ulong total, out ulong avail)
    {
        total = avail = 0;
        try
        {
            var st = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref st)) return false;
            total = st.ullTotalPhys;
            avail = st.ullAvailPhys;
            return total > 0 && avail > 0;
        }
        catch (DllNotFoundException) { return false; } // 非 Windows：按核数上限走
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
}

public record struct Slot
{
    public int DownIdx { get; init; }
    public int QIdx { get; init; }
    public bool UseWebPVariant { get; init; }
    /// <summary>该档只允许照片类使用（版面保护地板以下的最后手段），图形类一律不产出此档。</summary>
    public bool PhotoOnly { get; init; }
    public static readonly Slot Lossless = new() { DownIdx = -1, QIdx = -1 };
    public Slot(int downIdx, int qIdx, bool webpVariant = false)
    {
        DownIdx = downIdx; QIdx = qIdx; UseWebPVariant = webpVariant;
    }
}

/// <summary>一张媒体图片在统一槽位序列上的档位。Prep 阶段一次性并行编码全部槽位，
/// 编码完成后立即释放位图内存（大文档数百张图时内存封顶在并发 worker 数份位图）；
/// 每档钳制为不超过前一档，保证全局单调不增。</summary>
public sealed class MediaImage
{
    public string PartName { get; }
    public ImgKind Kind { get; internal set; }
    public byte[] Original { get; }
    public bool HasRealAlpha { get; private set; }
    public ImgClass ImgClass { get; private set; } = ImgClass.Photo;
    public int Width { get; private set; }
    public int Height { get; private set; }
    /// <summary>该图在页面上的显示宽度（像素，按 CompressOptions.RenderDpi 折算）。0 = 版面里没有框到它。
    /// 这是档位几何的基准：整条档位的起点就是它，而不是原图宽度。</summary>
    public int DisplayWPx { get; set; }
    public long Pixels { get; init; }
    public bool IsUnsupported => Kind is ImgKind.Unsupported or ImgKind.Emf
        or ImgKind.Wmf or ImgKind.Svg;

    private byte[][]? _slotsArr;
    private int[]? _stops;
    private LadderPlan? _plan;
    private Image<Rgba32>? _img;
    private int _lvlKey = int.MinValue;
    private Image<Rgba32>? _lvlImg;
    private Image<Rgb24>? _lvlFlat;
    private Dictionary<int, byte[]>? _levelLossless;
    public bool PrepFailed { get; private set; }
    public MediaImage(string part, ImgKind kind, byte[] original)
    {
        PartName = part; Kind = kind; Original = original;
    }

    public void InitLadder(List<Slot> slots, LadderPlan plan)
    {
        _plan = plan;
        _slotsArr = new byte[slots.Count][];
        if (IsUnsupported) for (int i = 0; i < slots.Count; i++) _slotsArr[i] = Original;
    }

    public int TierCount => _slotsArr?.Length ?? 1;

    public byte[] TierBytes(int index)
    {
        if (_slotsArr == null) return Original;
        return _slotsArr[Math.Min(index, _slotsArr.Length - 1)] ?? Original;
    }

    public long TierSize(int index) => TierBytes(index).Length;

    /// <summary>字节数确有减少的档位下标（钳制后连续多档常相同），分配器只在它们之间跳。
    /// 未预编码的图只有"原样保留"这一个有效档。</summary>
    public IReadOnlyList<int> Stops => _stops ??= new[] { 0 };
    public int StopSlot(int pos) => Stops[pos];
    public int StopCount => Stops.Count;

    /// <summary>某档相对无损档的感知劣化分值（随档位加深单调不减），供分配器比较"省下多少字节 /
    /// 变糊多少"。分值是相对量纲，只需保证跨图可比的次序合理，不必对应绝对 PSNR。</summary>
    public double TierCost(int slotIdx)
    {
        var s = _plan!.Slots[slotIdx];
        double cost;
        // 代价以"页面显示宽度"为原点：缩到版面尺寸在页面上看不出任何差别，几乎不计代价；
        // 越过版面往下缩才是真的在丢看得见的细节。保留原尺寸（超出版面那部分用于缩放/打印）
        // 给一个很小的负代价，使它在档位支配关系里严格优于"缩到版面"，宽松目标时才花得掉预算。
        double dr = DisplayRatio(s.DownIdx);
        if (s.QIdx < 0 && s.DownIdx < 0) cost = 0; // 无损档：最好的那一档
        else
        {
            double resPart = dr > 1.0 ? -0.06 : (1.0 - dr) * 1.5;
            cost = 0.5 + (95 - _plan.Qualities[s.QIdx]) / 45.0 * (dr < 1 ? 1.2 : 1.0) + resPart;
        }
        // 权重经实测对比确定：把降采样的单位代价从 1.5 提到 4.0（即远贵于降质量）后，
        // 68MB→10MB 这份语料的平均 PSNR 反而从 40.8dB 掉到 33.2dB、逐像素一致的图从 54 张变 0 张。
        // 约束是总字节而不是"选哪根杠杆"：改权重只决定谁被牺牲，不会凭空腾出体积，
        // 真要更清晰得换更好的编码器（同画质更小体积），而不是重新分配牺牲对象。
        if (ImgClass == ImgClass.Graphic) cost *= 1.6; // 同样的数值损失在截图文字边缘更刺眼
        if (HasRealAlpha) cost *= 1.1;
        return cost;
    }

    /// <summary>并行预编码所有图片的全部档位；完成后位图即时释放。失败的图片原样保留。</summary>
    public static int PrepAll(List<MediaImage> images, int maxParallel, Action<int>? onImageDone,
        CancellationToken cancel = default)
    {
        int failed = 0;
        var po = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, maxParallel),
            CancellationToken = cancel
        };
        try
        {
            Parallel.ForEach(images, po, im =>
            {
                cancel.ThrowIfCancellationRequested();
                try { im.Prep(cancel); }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    im.PrepFailed = true;
                    Interlocked.Increment(ref failed);
                    im.ReleaseBitmaps();
                }
                finally { onImageDone?.Invoke(1); }
            });
        }
        catch (AggregateException agg)
            when (agg.Flatten().InnerExceptions.All(e => e is OperationCanceledException))
        {
            // 并行体抛出的取消会被打包，调用方只应看到 OperationCanceledException
            throw new OperationCanceledException("压缩已取消", agg);
        }
        return failed;
    }

    private void Prep(CancellationToken cancel)
    {
        if (_slotsArr == null) return;
        if (IsUnsupported)
        {
            for (int i = 0; i < _slotsArr.Length; i++) _slotsArr[i] = Original;
            return;
        }
        EnsureDecoded();
        ImgClass = Classify(_img!);
        var slots = _plan!.Slots;
        int n = slots.Count;
        var raw = new byte[n][];
        try
        {
            // 不必逐档编码：相邻档的体积差对整包只算 KB 级，跳档探测后未编的档复用上一档缓冲，
            // 编码耗时与驻留的档位字节同比例下降（钳制后仍单调不增）。首尾必探（无损档、可达下界）。
            // 步长按槽位总数反算，使每张图的探测次数恒定（约 30 / 小图 16）：
            // 档位表加深到极限时不会连带拖慢编码，而 30 个停靠点摊在 335 张图上仍足以贴近目标体积。
            int stride = Math.Max(2, (int)Math.Round(n / (Original.LongLength <= SmallImageBytes ? 16.0 : 30.0)));
            byte[]? cur = null;
            for (int i = 0; i < n; i++)
            {
                cancel.ThrowIfCancellationRequested(); // 单张图的全部档位可达分钟级，取消要在档间生效
                // 版面保护地板以下的档只给照片类兜底用。图形类（截图/示意图/带文字）跳过编码并复用上一档，
                // 等于这类图根本不存在越地板的停靠点——保护是结构性的，不靠分配器自觉。
                // 原图已经比地板还窄的图，整条降采样轴同样跳过（只保留 DownIdx=-1 的原尺寸列）。
                bool usable = (slots[i].DownIdx < 0 || (!SizeProtected && (ImgClass == ImgClass.Photo || !slots[i].PhotoOnly)))
                    && (i < 2 || i == n - 1 || i % stride == 0);
                if (usable) cur = EncodeSlot(slots[i]);
                raw[i] = cur!; // 被排除的档直接沿用上一档字节，BuildStops 会把重复档并掉
            }
        }
        finally { ReleaseLevelCache(); _levelLossless = null; }
        ReleaseBitmaps();
        // 任何一档都不许比"原样保留"更大（更大的直接复用原始字节），档位之间的单调性交给 BuildStops 排序保证
        for (int i = 0; i < raw.Length; i++)
            _slotsArr[i] = raw[i].Length <= Original.LongLength ? raw[i] : Original;
        _stops = BuildStops();
    }

    /// <summary>可选档 = 实际编出来的档位，剔除被支配的之后按体积降序排列。
    /// 不再要求"槽位下标越大体积越小"：钳制去凑单调会把不相干档吃掉（曾表现为分配器只剩几档、
    /// 宽松目标也只压到 25%）。分配器只需要"停靠点序列体积严格递减、首档质量最好"。</summary>
    private int[] BuildStops()
    {
        var cand = new List<int>();
        for (int i = 0; i < _slotsArr!.Length; i++)
            if (cand.Count == 0 || !ReferenceEquals(_slotsArr[i], _slotsArr[cand[^1]])) cand.Add(i);
        var bySize = cand
            .Select(i => (slot: i, len: (long)_slotsArr[i].Length, cost: TierCost(i)))
            .OrderBy(x => x.len).ToList();
        // 从小到大扫一遍，丢掉"被支配"的档：已经存在一个更小且代价不更高的选择时，本档毫无价值。
        // 这一步不能省：无损 WebP 经常比高分 JPEG 更小，只按体积排序会让图一上来就停在有损档，
        // 而分配器只会往后退，永远回不到那个更小也更好的无损档。
        var kept = new List<(int slot, long len, double cost)>();
        double best = double.MaxValue;
        foreach (var x in bySize)
        {
            if (kept.Count > 0 && x.len == kept[^1].len)
            {
                if (x.cost < kept[^1].cost) kept[^1] = x;
                if (kept[^1].cost < best) best = kept[^1].cost;
                continue;
            }
            if (x.cost >= best) continue;
            best = x.cost;
            kept.Add(x);
        }
        kept.Reverse(); // 体积降序：越往后越小、越差，第 0 档是画质最好且不被支配的那一档
        return kept.Select(x => x.slot).ToArray();
    }

    /// <summary>抽样 64×64 判断内容类型：截图/图表的量化色数少、有大片纯色，低质量有损会让文字边缘
    /// 出现可见糊边与振铃；照片色数多，走常规有损梯更划算。</summary>
    private static ImgClass Classify(Image<Rgba32> img)
    {
        int sx = Math.Max(1, img.Width / 64), sy = Math.Max(1, img.Height / 64);
        var boxes = new HashSet<int>();
        int total = 0, mostFrequent = 0;
        var freq = new Dictionary<int, int>();
        img.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y += sy)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x += sx)
                {
                    Rgba32 p = row[x];
                    if (p.A < 128) continue;
                    // 5bit/通道量化，抗噪点又能把渐变分成少数桶
                    int key = (p.R >> 3 << 10) | (p.G >> 3 << 5) | (p.B >> 3);
                    boxes.Add(key);
                    int c = freq.TryGetValue(key, out var old) ? old + 1 : 1;
                    freq[key] = c;
                    if (c > mostFrequent) mostFrequent = c;
                    total++;
                }
            }
        });
        if (total == 0) return ImgClass.Photo;
        double share = (double)mostFrequent / total;
        int distinct = boxes.Count;
        return distinct <= 700 || (distinct <= 1500 && share >= 0.12) ? ImgClass.Graphic : ImgClass.Photo;
    }

    private const long SmallImageBytes = 48 * 1024;
    private const long JpegLosslessSkipBytes = 8 * 1024;

    private byte[] EncodeSlot(Slot slot)
    {
        switch (slot.QIdx)
        {
            case -1 when slot.DownIdx == -1: // 无损
                // JPEG 重编码成 PNG 只会在极小的图上更小，大图纯属浪费编码时间
                if (Kind == ImgKind.Jpeg && Original.LongLength > JpegLosslessSkipBytes) return Original;
                return LosslessOrKeepOriginalRaw();
            default:
            {
                int q = _plan!.Qualities[slot.QIdx];
                var img = LevelImage(slot.DownIdx);
                if (HasRealAlpha)
                    // 透明图有损档：允许有损 WebP 就用，否则退回"无损档"（钳制兜底，透明绝不改）。
                    // 退回无损时按降采样档缓存：同一 downIdx 的重编码结果必然相同，
                    // 但不同 downIdx 体积差很多，一律当成同一档会让透明图失去降采样轴。
                    return _plan.AllowWebPAlphaLossy ? EncodeWebP(img, false, q)
                                                    : LosslessAtLevel(slot.DownIdx, img);
                if (ImgClass == ImgClass.Graphic)
                    // 截图/示意图：JPEG 会把文字边缘抹糊，有 WebP 时优先 WebP。关掉 WebP 后只能退回 JPEG，
                    // 但绝不能给它设质量下限——那等于把最深层钉死，实测无 WebP 的 68MB 标书因此卡在 17.8MB
                    // 无论如何也到不了 10MB 目标。"图形类更怕糊"由 TierCost 的加权来表达，不靠禁止编码。
                    // 图形类的 JPEG 走 4:4:4：同体积下色度边缘明显更好，而彩色文字正是靠色度边缘辨认。
                    return _plan.AllowWebP ? EncodeWebP(img, false, q)
                        : EncodeJpeg(Flat(), q, ImagePerf.GraphicJpeg444);
                var jpeg = EncodeJpeg(Flat(), q);
                if (_plan.AllowWebP && slot.UseWebPVariant)
                {
                    var webp = EncodeWebP(img, false, q);
                    return webp.Length < jpeg.Length ? webp : jpeg;
                }
                return jpeg;
            }
        }
    }

    /// <summary>同一降采样档的位图在整条质量梯上被反复使用，按档缓存一次即可。</summary>
    private Image<Rgba32> LevelImage(int downIdx)
    {
        if (_lvlKey != downIdx)
        {
            ReleaseLevelCache();
            _lvlKey = downIdx;
            _lvlImg = Resized(DownscaleTargetW(downIdx));
        }
        return _lvlImg!;
    }

    /// <summary>不透明图的 JPEG 输入：按档转一次 Rgb24，等价于原先每档的白底合成（需先取好当前档）。</summary>
    private Image<Rgb24> Flat() => _lvlFlat ??= _lvlImg!.CloneAs<Rgb24>();

    private void ReleaseLevelCache()
    {
        if (_lvlImg != null && !ReferenceEquals(_lvlImg, _img)) _lvlImg.Dispose();
        _lvlImg = null;
        _lvlFlat?.Dispose();
        _lvlFlat = null;
        _lvlKey = int.MinValue;
    }

    public void EnsureDecoded()
    {
        if (_img != null || IsUnsupported) return;
        _img = Image.Load<Rgba32>(new DecoderOptions { Configuration = DecodeCfg() }, Original);
        Width = _img.Width;
        Height = _img.Height;
        HasRealAlpha = DetectAlphaFromHeader() ?? DetectRealAlpha(_img);
    }

    private static Configuration? _cfg;
    private static int _cfgParallelism = -1;

    private static Configuration DecodeCfg()
    {
        // 0 = 沿用全局默认配置（含默认内存分配器），仅用于对照测试
        if (ImagePerf.InnerParallelism <= 0) return Configuration.Default;
        if (_cfg == null || _cfgParallelism != ImagePerf.InnerParallelism)
        {
            _cfg = Configuration.Default.Clone();
            _cfg.MemoryAllocator = Configuration.Default.MemoryAllocator;
            _cfg.MaxDegreeOfParallelism = ImagePerf.InnerParallelism;
            _cfgParallelism = ImagePerf.InnerParallelism;
        }
        return _cfg;
    }

    /// <summary>JPEG 恒不透明；PNG 灰度/真彩色无 alpha 通道位，必不透明。索引色可能带 tRNS，仍需扫描。</summary>
    private bool? DetectAlphaFromHeader()
    {
        if (Kind is ImgKind.Jpeg) return false;
        if (Kind == ImgKind.Png && Original.Length > 26 &&
            Original[0] == 0x89 && Original[1] == 'P' && Original[2] == 'N' && Original[3] == 'G')
        {
            int ct = Original[25];
            return ct is 0 or 2 ? false : null;
        }
        return null;
    }

    /// <summary>释放解码位图（档位字节仍保留）。</summary>
    public void ReleaseBitmaps()
    {
        ReleaseLevelCache();
        _img?.Dispose(); _img = null;
    }

    public void Dispose()
    {
        ReleaseBitmaps();
    }

    /// <summary>透明图在"只能无损"时的降采样档缓存，键为 downIdx。</summary>
    private byte[] LosslessAtLevel(int downIdx, Image<Rgba32> img)
    {
        _levelLossless ??= new Dictionary<int, byte[]>();
        if (_levelLossless.TryGetValue(downIdx, out var hit)) return hit;
        var made = EncodeLosslessBest(img);
        _levelLossless[downIdx] = made;
        return made;
    }

    /// <summary>逐像素无损里取最小：PNG 与 WebP 无损都不改变任何像素，WebP 无损通常再小 25-50%。</summary>
    private byte[] EncodeLosslessBest(Image<Rgba32> img)    {
        var png = EncodePng(img);
        if (!_plan!.AllowWebP) return png;
        var webp = EncodeWebP(img, true, 100);
        return webp.Length < png.Length ? webp : png;
    }

    private byte[] LosslessOrKeepOriginalRaw()
    {
        var png = EncodeLosslessBest(_img!);
        return Kind == ImgKind.Png && png.Length >= Original.Length ? Original : png;
    }

    private double Factor(int downIdx) => downIdx < 0 ? 1.0 : _plan!.DownFactors[downIdx];

    /// <summary>档位几何的宽度基准：允许降采样时用该图在页面上的显示宽度，否则用原图宽度。
    /// 原图本就比版面框窄时取原图宽——绝不放大。</summary>
    private int BaseWidth() => !_plan!.AllowDownscale || DisplayWPx <= 0
        ? Width
        : Math.Min(Width, DisplayWPx);

    /// <summary>原图已经比版面保护地板还窄的图，整条降采样轴对它都不该存在：
    /// 地板是"不低于版面尺寸的 P%"，一张本来就只有版面 40% 的小图再按自身比例缩，
    /// 只会让它比地板更小、更看不清。这类图只走原尺寸的质量档。</summary>
    private bool SizeProtected => _plan != null && _plan.AllowDownscale && DisplayWPx > 0
        && Width > 0 && Width < DisplayWPx * _plan.MinDisplayPct / 100;

    /// <summary>某档的输出宽度：版面基准宽 × 该档比例。保护地板由比例梯本身保证
    /// （梯子的末端就是 显示宽度 × MinDisplayPct%），这里只兜住"不放大"和极小框的绝对下限。</summary>
    private int DownscaleTargetW(int downIdx)
    {
        if (downIdx < 0 || SizeProtected) return Width;
        int w = (int)Math.Round(BaseWidth() * Factor(downIdx));
        return Math.Min(Math.Max(w, Math.Min(64, Width)), Width);
    }

    /// <summary>该档输出宽度相对版面基准（页面显示宽度）的比例。1.0 = 正好版面尺寸，
    /// 大于 1 = 保留了页面上用不到的额外分辨率，小于 1 = 已缩到版面以下。</summary>
    private double DisplayRatio(int downIdx)
    {
        int baseW = Math.Max(1, BaseWidth());
        return (double)DownscaleTargetW(downIdx) / baseW;
    }

    private Image<Rgba32> Resized(int targetW)
    {
        targetW = Math.Clamp(targetW, 16, Width);
        // 不需要缩放时直接复用原图（调用方只读），省掉一次整帧拷贝
        if (targetW >= Width) return _img!;
        return Resample(_img!, targetW);
    }

    /// <summary>按目标宽度等比缩放。高度由宽高比取整得出，再精确缩放到该尺寸。
    /// 不可用 ResizeMode.Pad：它先把图缩进目标框、再补边填满，取整差 1 列时右缘会多出一条全透明带，
    /// 相当于吃掉一列内容（35kv 实测 image4 763x557→343 宽落在 342x250，多出 250 个 alpha 255→0 的像素）。</summary>
    public static Image<Rgba32> Resample(Image<Rgba32> img, int targetW)
    {
        int h = Math.Max(1, (int)Math.Round((double)img.Height * targetW / img.Width));
        return img.Clone(ctx => ctx.Resize(new ResizeOptions
        {
            Size = new Size(targetW, h),
            // Stretch 才是"精确缩到 targetW x h"：Pad 会先缩进框内再补边，Max 会整边少 1 像素。
            // h 由宽高比算出，所以拉伸量不超过半个像素取整。
            Mode = ResizeMode.Stretch,
            Sampler = KnownResamplers.Lanczos3
        }));
    }

    private static byte[] EncodePng(Image<Rgba32> img)
    {
        using var ms = new MemoryStream();
        img.SaveAsPng(ms, new PngEncoder { CompressionLevel = PngCompressionLevel.BestCompression });
        return ms.ToArray();
    }

    private static byte[] EncodeJpeg(Image<Rgb24> img, int quality, bool chroma444 = false)
    {
        if (ImagePerf.UseMozJpeg && MozJpeg.Available)
        {
            try
            {
                int w = img.Width, h = img.Height, stride = w * 3;
                var px = new byte[stride * h];
                img.ProcessPixelRows(ac =>
                {
                    for (int y = 0; y < ac.Height; y++)
                        MemoryMarshal.AsBytes(ac.GetRowSpan(y)).CopyTo(px.AsSpan(y * stride));
                });
                return MozJpeg.Encode(px, stride, w, h, quality, chroma444);
            }
            catch
            {
                MozJpeg.Available = false; // 原生库中途出问题：剩下的图全部退回 ImageSharp，不中断压缩
            }
        }
        using var ms = new MemoryStream();
        img.SaveAsJpeg(ms, new JpegEncoder
        {
            Quality = quality,
            // ImageSharp 的色度抽样开关就在 ColorType 上，444 即 SOF 里的 1x1 1x1 1x1
            ColorType = chroma444 ? JpegEncodingColor.YCbCrRatio444 : JpegEncodingColor.YCbCrRatio420
        });
        return ms.ToArray();
    }

    private static byte[] EncodeWebP(Image<Rgba32> img, bool lossless, int quality)
    {
        using var ms = new MemoryStream();
        var encoder = new WebpEncoder
        {
            FileFormat = lossless ? WebpFileFormatType.Lossless : WebpFileFormatType.Lossy,
            Quality = lossless ? 100 : quality,
            Method = lossless ? ImagePerf.WebPLosslessMethod : ImagePerf.WebPMethod
        };
        img.SaveAsWebp(ms, encoder);
        return ms.ToArray();
    }

    public static bool DetectRealAlpha(Image<Rgba32> img)
    {
        bool found = false;
        img.Frames.RootFrame.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height && !found; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                    if (row[x].A != 255) { found = true; break; }
            }
        });
        return found;
    }
}

public sealed class LadderPlan
{
    public required bool AllowLossyTiers { get; init; }
    public required bool AllowDownscale { get; init; }
    public required bool AllowWebP { get; init; }
    public required bool AllowWebPAlphaLossy { get; init; }
    public required double[] DownFactors { get; init; }
    public required int[] Qualities { get; init; }
    /// <summary>版面保护下限百分比，用于识别"原图本来比地板还窄、不该再缩"的图。</summary>
    public required int MinDisplayPct { get; init; }
    public bool PreferLosslessJpegFallback { get; init; } = true;
    public required List<Slot> Slots { get; init; }
}

public static class SlotLayout
{
    /// <summary>槽位序列全局一致（所有图共享同一索引），构建输出时按索引取字节。
    /// 降采样列 = "原尺寸"（DownIdx=-1，超出页面框的分辨率留给缩放和打印）+ 版面比例梯。
    /// allowDownscale=false 时只保留"原尺寸"这一列，质量档照常存在。
    /// photoOnlyFrom 是 DownFactors 里保护地板之后的下标，那些档只有照片类会真编（图形类在 Prep 里跳过）；
    /// 传 downs.Length 表示没有这类档。
    /// skipWebPVariant 用于再砍一半 WebP 变体档（大文档的编码耗时与驻留内存主要来源）。</summary>
    public static List<Slot> Build(double[] downs, int[] quals, bool allowDownscale, bool allowWebP,
        int photoOnlyFrom, Func<int, bool>? skipWebPVariant = null)
    {
        var slots = new List<Slot> { Slot.Lossless };
        var downCols = new List<int> { -1 }; // 原尺寸列恒在：宽松目标时它是唯一能把字节预算花在可见增益上的档
        if (allowDownscale) for (int d = 0; d < downs.Length; d++) downCols.Add(d);
        foreach (int d in downCols)
            for (int q = 0; q < quals.Length; q++)
            {
                bool photoOnly = d >= 0 && d >= photoOnlyFrom;
                slots.Add(new Slot(d, q) { UseWebPVariant = false, PhotoOnly = photoOnly });
                if (allowWebP && (skipWebPVariant == null || !skipWebPVariant(q)))
                    slots.Add(new Slot(d, q) { UseWebPVariant = true, PhotoOnly = photoOnly });
            }
        return slots;
    }
}

public static class WebPAvailable
{
    public static bool IsSupported { get; } = ProbeWebP();

    private static bool ProbeWebP()
    {
        try
        {
            using var img = new Image<Rgba32>(2, 2);
            using var ms = new MemoryStream();
            img.SaveAsWebp(ms, new WebpEncoder());
            return ms.Length > 0;
        }
        catch { return false; }
    }
}
