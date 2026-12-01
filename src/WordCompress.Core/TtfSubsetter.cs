namespace WordCompress.Core;

/// <summary>保守的 TrueType 子集化：把文档未使用字形的 glyf 轮廓数据清零（glyph id 编号体系、cmap、
/// GSUB/GPOS/hmtx 等全部原样保留），已用字形的轮廓与度量逐字节不变，因此渲染视觉不可能变化。
/// 仅处理 glyf/loca 字体（CFF 跳过）。</summary>
public static class TtfSubsetter
{
    public static string? LastFailure { get; private set; }

    public static byte[]? Subset(byte[] font, IReadOnlyCollection<uint> usedCodepoints)
    {
        try { return SubsetInternal(font, usedCodepoints); }
        catch (Exception ex) { return Fail($"exception {ex.Message}"); }
    }

    private static byte[]? Fail(string why)
    {
        LastFailure = why;
        return null;
    }

    private static byte[]? SubsetInternal(byte[] font, IReadOnlyCollection<uint> usedCodepoints)
    {
        if (font.Length < 12) return Fail("too short");
        uint flavor = ReadU32(font, 0);
        if (flavor == 0x74746366)
        {
            int numFonts = (int)ReadU32(font, 8);
            if (numFonts != 1) return Fail("ttc multi-font");
            if ((int)ReadU32(font, 12) != 0) return Fail("ttc offset");
        }

        ushort numTables = ReadU16(font, 4);
        if (12 + numTables * 16 > font.Length) return Fail("bad numTables");
        var tables = new Dictionary<string, (uint tag, uint chksum, uint offset, uint length)>(StringComparer.Ordinal);
        for (int i = 0; i < numTables; i++)
        {
            int p = 12 + i * 16;
            string tag = ReadTag(font, p);
            tables[tag] = (ReadU32(font, p), ReadU32(font, p + 4), ReadU32(font, p + 8), ReadU32(font, p + 12));
        }
        if (!tables.TryGetValue("glyf", out var glyf) || !tables.TryGetValue("loca", out var loca) ||
            !tables.TryGetValue("head", out var head) || !tables.TryGetValue("maxp", out var maxp) ||
            !tables.TryGetValue("cmap", out var cmap))
            return Fail("missing tables (CFF?)");

        int numGlyphs = ReadU16(font, (int)maxp.offset + 4);
        if (numGlyphs <= 0 || numGlyphs > 65535) return Fail("bad numGlyphs");
        if ((int)head.offset + 54 > font.Length) return Fail("head too small");
        short indexToLocFormat = (short)ReadU16(font, (int)head.offset + 50);

        // 1) 用码点 -> glyph id
        var usedGlyphs = new bool[numGlyphs];
        usedGlyphs[0] = true; // .notdef
        var codepointMap = ReadCmap(font, cmap);
        if (codepointMap == null || codepointMap.Count == 0) return Fail("cmap unreadable");
        bool anyMapped = false;
        foreach (uint cp in usedCodepoints)
        {
            if (codepointMap.TryGetValue(cp, out int gid) && gid >= 0 && gid < numGlyphs)
            {
                usedGlyphs[gid] = true;
                if (gid != 0) anyMapped = true;
            }
        }
        if (!anyMapped) return Fail("no codepoint mapped");

        // 2) 读取 loca
        var offsets = new int[numGlyphs + 1];
        int locaNeed = indexToLocFormat == 0 ? (numGlyphs + 1) * 2 : (numGlyphs + 1) * 4;
        if ((int)loca.offset + locaNeed > font.Length) return Fail("loca out of range");
        for (int i = 0; i <= numGlyphs; i++)
        {
            int v = indexToLocFormat == 0
                ? ReadU16(font, (int)loca.offset + i * 2) * 2
                : (int)ReadU32(font, (int)loca.offset + i * 4);
            if (v > (int)glyf.length) v = (int)glyf.length;
            offsets[i] = v;
        }

        // 3) 复合字形的依赖字形必须保留（闭包）
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int g = 0; g < numGlyphs; g++)
            {
                if (!usedGlyphs[g]) continue;
                int s = offsets[g], e = offsets[g + 1];
                if (e - s < 10) continue;
                short numberOfContours = (short)ReadS16(font, (int)glyf.offset + s);
                if (numberOfContours >= 0) continue; // 简单字形
                int p = (int)glyf.offset + s + 10;
                int gEnd = (int)glyf.offset + e;
                while (true)
                {
                    if (p + 4 > gEnd || p + 4 > font.Length) return Fail("composite overrun");
                    ushort cf = ReadU16(font, p);
                    int glyphIndex = ReadU16(font, p + 2);
                    p += 4;
                    bool words = (cf & 0x0001) != 0;
                    bool xyArgs = (cf & 0x0008) != 0;
                    int transformBits = (cf >> 6) & 3;
                    int argSize = words ? 2 : 1;
                    p += xyArgs ? argSize * 2 : (words ? 4 : 2);
                    if (transformBits == 1) p += argSize;
                    else if (transformBits == 2) p += argSize * 2;
                    else if (transformBits == 3) p += argSize * 4;
                    if (glyphIndex >= 0 && glyphIndex < numGlyphs && !usedGlyphs[glyphIndex])
                    {
                        usedGlyphs[glyphIndex] = true;
                        changed = true;
                    }
                    if ((cf & 0x0020) == 0) break;
                }
            }
        }

        // 4) 重建 glyf（丢弃未使用字形）与 loca
        int glyfLen = (int)glyf.length;
        var newGlyf = new byte[glyfLen];
        bool useLong = glyfLen > 65534; // 原为 short 且结果可能超限时直接升级为 long，简单可靠
        var newOffsets = new int[numGlyphs + 1];
        int cur = 0;
        for (int g = 0; g < numGlyphs; g++)
        {
            int s = offsets[g], e = offsets[g + 1];
            if (e < s || e > glyfLen) return Fail("loca non-monotonic");
            newOffsets[g] = cur;
            int len = e - s;
            if (len == 0) continue;
            if (usedGlyphs[g])
            {
                int aligned = useLong ? (len + 3) & ~3 : (len + 1) & ~1;
                if (cur + aligned > glyfLen) return Fail("glyf overflow");
                Array.Copy(font, (int)glyf.offset + s, newGlyf, cur, len);
                cur += aligned;
            }
        }
        newOffsets[numGlyphs] = cur;
        if (!useLong && cur > 65534) return Fail("short overflow after rebuild");
        var trimmedGlyf = new byte[cur];
        Array.Copy(newGlyf, trimmedGlyf, cur);

        var newLoca = new byte[(numGlyphs + 1) * (useLong ? 4 : 2)];
        for (int i = 0; i <= numGlyphs; i++)
        {
            if (useLong) WriteU32(newLoca, i * 4, (uint)newOffsets[i]);
            else WriteU16(newLoca, i * 2, (ushort)(newOffsets[i] / 2));
        }

        // 5) 输出：表数据替换，目录重建，校验和重算
        var tableData = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (tag, (_, _, off, len)) in tables)
        {
            if ((int)(off + len) > font.Length) return Fail("table out of range");
            var d = new byte[len];
            Array.Copy(font, (int)off, d, 0, (int)len);
            tableData[tag] = d;
        }
        tableData["glyf"] = trimmedGlyf;
        tableData["loca"] = newLoca;
        var newHead = (byte[])tableData["head"].Clone();
        WriteU16(newHead, 50, (ushort)(useLong ? 1 : 0));
        WriteU32(newHead, 8, 0);
        tableData["head"] = newHead;

        int total = 12 + tables.Count * 16;
        foreach (var d in tableData.Values) total += (d.Length + 3) & ~3;
        var outBuf = new byte[total];
        WriteU32(outBuf, 0, flavor);
        WriteU16(outBuf, 4, (ushort)tables.Count);
        int sr = 16, lg = 0;
        while (sr * 2 <= tables.Count * 16) { sr *= 2; lg++; }
        WriteU16(outBuf, 6, (ushort)sr);
        WriteU16(outBuf, 8, (ushort)lg);
        WriteU16(outBuf, 10, (ushort)(tables.Count * 16 - sr));

        int dirPos = 12, dataPos = 12 + tables.Count * 16;
        uint headOutOffset = 0;
        foreach (var tag in tables.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var d = tableData[tag];
            uint origTag = tables[tag].tag;
            outBuf[dirPos] = (byte)(origTag >> 24);
            outBuf[dirPos + 1] = (byte)(origTag >> 16);
            outBuf[dirPos + 2] = (byte)(origTag >> 8);
            outBuf[dirPos + 3] = (byte)origTag;
            WriteU32(outBuf, dirPos + 4, CalcChecksum(d));
            WriteU32(outBuf, dirPos + 8, (uint)dataPos);
            WriteU32(outBuf, dirPos + 12, (uint)d.Length);
            Array.Copy(d, 0, outBuf, dataPos, d.Length);
            if (tag == "head") headOutOffset = (uint)dataPos;
            dataPos += (d.Length + 3) & ~3;
            dirPos += 16;
        }
        WriteU32(outBuf, (int)headOutOffset + 8, 0);
        uint adjust = 0xB1B0AFBA - CalcChecksum(outBuf);
        WriteU32(outBuf, (int)headOutOffset + 8, adjust);

        if (total >= font.Length) return Fail("no savings");
        return outBuf;
    }

    private static Dictionary<uint, int>? ReadCmap(byte[] font, (uint tag, uint chksum, uint offset, uint length) cmap)
    {
        int p = (int)cmap.offset;
        if (p + 4 > font.Length) return null;
        int numSub = ReadU16(font, p + 2);
        int bestScore = 0, bestOff = -1;
        for (int i = 0; i < numSub; i++)
        {
            int sp = p + 4 + i * 8;
            if (sp + 8 > font.Length) break;
            int platform = ReadU16(font, sp);
            int encoding = ReadU16(font, sp + 2);
            int subOff = (int)ReadU32(font, sp + 4);
            int score = (platform, encoding) switch
            {
                (3, 10) => 4,
                (0, _) => 3,
                (3, 1) => 2,
                _ => 1
            };
            if (score > bestScore) { bestScore = score; bestOff = subOff; }
        }
        if (bestOff < 0) return null;
        int subP = p + bestOff;
        int cmapEnd = (int)cmap.offset + (int)cmap.length;
        if (subP + 2 > cmapEnd || subP + 2 > font.Length) return null;
        var map = new Dictionary<uint, int>();
        int fmt = ReadU16(font, subP);
        if (fmt == 4)
        {
            if (subP + 14 > cmapEnd) return null;
            int segX2 = ReadU16(font, subP + 6);
            int segc = segX2 / 2;
            int ends = subP + 14, starts = ends + segX2 + 2, deltas = starts + segX2, ranges = deltas + segX2;
            if (ranges + segX2 > cmapEnd) return null;
            for (int s = 0; s < segc; s++)
            {
                int end = ReadU16(font, ends + s * 2);
                int start = ReadU16(font, starts + s * 2);
                if (start == 0xFFFF) continue;
                short delta = (short)ReadU16(font, deltas + s * 2);
                int rangeOff = ranges + s * 2;
                for (int c = start; c <= end; c++)
                {
                    int gid;
                    if (ReadU16(font, rangeOff) == 0)
                        gid = (c + delta) & 0xFFFF;
                    else
                    {
                        int gi = rangeOff + ReadU16(font, rangeOff) + (c - start) * 2;
                        if (gi + 2 > font.Length) continue;
                        gid = ReadU16(font, gi);
                        if (gid != 0) gid = (gid + delta) & 0xFFFF;
                    }
                    if (gid != 0) map[(uint)c] = gid;
                }
            }
        }
        else if (fmt == 12)
        {
            if (subP + 16 > cmapEnd) return null;
            int nGroups = (int)ReadU32(font, subP + 12);
            for (int i = 0; i < nGroups; i++)
            {
                int gp = subP + 16 + i * 12;
                if (gp + 12 > cmapEnd) break;
                uint startC = ReadU32(font, gp), endC = ReadU32(font, gp + 4);
                int startG = (int)ReadU32(font, gp + 8);
                if (endC - startC > 0x20000) continue;
                for (uint c = startC; c <= endC && c <= 0x10FFFF; c++)
                {
                    int gid = startG + (int)(c - startC);
                    if (gid != 0) map[c] = gid;
                }
            }
        }
        else return null;
        return map;
    }

    private static uint CalcChecksum(byte[] data)
    {
        uint sum = 0;
        int n = data.Length & ~3;
        for (int i = 0; i < n; i += 4)
            sum += ((uint)data[i] << 24) | ((uint)data[i + 1] << 16) | ((uint)data[i + 2] << 8) | data[i + 3];
        if ((data.Length & 3) != 0)
        {
            uint tail = 0;
            for (int i = n; i < data.Length; i++)
                tail |= (uint)data[i] << ((3 - (i - n)) * 8);
            sum += tail;
        }
        return sum;
    }

    private static uint ReadU32(byte[] b, int p) =>
        p + 4 <= b.Length ? ((uint)b[p] << 24) | ((uint)b[p + 1] << 16) | ((uint)b[p + 2] << 8) | b[p + 3] : 0u;
    private static ushort ReadU16(byte[] b, int p) => p + 2 <= b.Length ? (ushort)((b[p] << 8) | b[p + 1]) : (ushort)0;
    private static short ReadS16(byte[] b, int p) => (short)ReadU16(b, p);
    private static string ReadTag(byte[] b, int p) =>
        p + 4 <= b.Length ? System.Text.Encoding.ASCII.GetString(b, p, 4) : "";
    private static void WriteU32(byte[] b, int p, uint v)
    {
        b[p] = (byte)(v >> 24); b[p + 1] = (byte)(v >> 16); b[p + 2] = (byte)(v >> 8); b[p + 3] = (byte)v;
    }
    private static void WriteU16(byte[] b, int p, ushort v) { b[p] = (byte)(v >> 8); b[p + 1] = (byte)v; }
}
