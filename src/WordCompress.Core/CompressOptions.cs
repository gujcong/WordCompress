namespace WordCompress.Core;

/// <summary>压缩参数（用户确认：允许有损兜底/降采样/WebP/字体子集化，但视觉不能变化，带 alpha 的透明必须保留）。</summary>
public sealed class CompressOptions
{
    /// <summary>目标字节数；0 = 不限（仅做无损优化）。</summary>
    public long TargetBytes { get; set; } = 0;

    /// <summary>允许对无透明图片使用高质量 JPEG/WebP（默认开，作为逼近目标的手段）。</summary>
    public bool AllowOpaqueLossy { get; set; } = true;

    /// <summary>允许降采样（默认开）。开启时第一步是按版面尺寸归一，见 <see cref="MinDisplayPct"/>。</summary>
    public bool AllowDownscale { get; set; } = true;

    /// <summary>版面保护下限：图片缩到页面上显示宽度后，最多还能再缩到该显示宽度的百分之多少。
    /// 这是"图片不会被缩到看不清"的硬约束——档位表只铺到这条线，图形类（截图/示意图/带文字）绝不越过。
    /// 页面上显示 553px、取 60 时最低只到 332px。</summary>
    public int MinDisplayPct { get; set; } = 60;

    /// <summary>页面尺寸换算基准 DPI。Word 的 100% 缩放约等于 96 DPI，版心宽度即按此折算成像素。</summary>
    public int RenderDpi { get; set; } = 96;

    /// <summary>允许带透明图片使用 WebP（含最终有损档）。</summary>
    public bool AllowWebP { get; set; } = true;

    /// <summary>允许删除未被引用的嵌入字体。</summary>
    public bool AllowRemoveUnusedFonts { get; set; } = true;

    /// <summary>允许对嵌入字体做子集化（只保留文档用到的字形，视觉不变）。</summary>
    public bool AllowFontSubsetting { get; set; } = true;

    /// <summary>透明图片允许"视觉无损"有损 WebP 的最后下限质量。</summary>
    public int AlphaLossyFloorQuality { get; set; } = 60;

    /// <summary>不透明图片有损下限质量。</summary>
    public int OpaqueLossyFloorQuality { get; set; } = 45;
}

public sealed class CompressReport
{
    public long OriginalBytes { get; set; }
    public long FinalBytes { get; set; }
    public double KnobUsed { get; set; } = -1;
    public bool TargetMet { get; set; }
    public long MinimalReachableBytes { get; set; }
    public List<string> Actions { get; } = new();
    public List<string> Warnings { get; } = new();
}
