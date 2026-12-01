using System.IO.Compression;
using System.Text;

namespace WordCompress.Core;

/// <summary>手写 zip 写出器。原始 zip 中每个条目的实际存储字节与 DocxArchive 解码数组建立引用关系：
/// 内容未被 Set/Remove/改名替换时直接复用原压缩字节（stored 媒体不再二次 deflate，避免膨胀与耗时）；
/// 替换/新增条目压缩一次，按数组引用缓存，供多轮档位重建复用，尺寸估算与实际构建严格一致。</summary>
public static class ZipUtil
{
    /// <summary>StoredBytes = zip 中实际存放的字节（method 0 原文 / method 8 deflate 流）；
    /// Decoded = DocxArchive 中对应的解压数组引用，用于判断"未改动"。</summary>
    public sealed record Raw(byte[] StoredBytes, byte[] Decoded, uint Crc, uint CSize, ushort Method);

    /// <summary>跨多次 Build 复用的压缩结果缓存。先按数组引用命中，未命中再按内容哈希去重
    /// （改名条目与基线条目常为同一字节数组的不同键，避免整包重复压缩）。</summary>
    public sealed class CompressCache
    {
        internal readonly Dictionary<byte[], byte[]> Deflated = new(ReferenceEqualityComparer.Instance);
        internal readonly Dictionary<byte[], int> Lens = new(ReferenceEqualityComparer.Instance);
        internal readonly Dictionary<byte[], uint> Crcs = new(ReferenceEqualityComparer.Instance);
        internal readonly Dictionary<string, byte[]> ByContentHash = new();
        internal readonly Dictionary<string, uint> CrcByHash = new();
    }

    public static CompressCache NewCache() => new();

    /// <param name="entries">archive 中保留的条目（被替换的传 overrides）。</param>
    /// <param name="overrides">条目名 -> 替换后的新字节。</param>
    /// <param name="extras">archive 之外追加的条目（如改名后的媒体部件）。</param>
    /// <param name="originals">原始 zip 存储信息；未改动条目按引用复用。</param>
    public static byte[] Build(IReadOnlyList<KeyValuePair<string, byte[]>> entries,
        Dictionary<string, byte[]> overrides,
        IReadOnlyList<KeyValuePair<string, byte[]>>? extras,
        IReadOnlyDictionary<string, Raw>? originals,
        CompressCache cache, long? earlyAbortLimit = null)
    {
        var ms = new MemoryStream();
        var dir = new List<DirEntry>();
        uint dosTime = ToDosTime(DateTime.Now);

        void AddEntry(string name, byte[] data)
        {
            if (overrides.TryGetValue(name, out var replacement)) data = replacement;
            bool isDir = name.EndsWith('/');
            ushort method = 8;
            uint crc;
            byte[] payload;

            if (isDir)
            {
                crc = 0; payload = Array.Empty<byte>(); method = 0;
            }
            else if (originals != null && !overrides.ContainsKey(name) &&
                     originals.TryGetValue(name, out var raw) && ReferenceEquals(raw.Decoded, data))
            {
                method = raw.Method;
                crc = raw.Crc;
                payload = raw.StoredBytes;
            }
            else
            {
                payload = DeflateCached(data, cache);
                crc = Crc32Cached(data, cache);
            }

            uint localPos = (uint)ms.Length;
            WriteLocalHeader(ms, name, crc, (uint)payload.Length, (uint)data.Length, method, dosTime);
            ms.Write(payload);
            dir.Add(new DirEntry(name, crc, (uint)payload.Length, (uint)data.Length, method, localPos));
            if (earlyAbortLimit.HasValue && ms.Length > earlyAbortLimit.Value)
                throw new AbortZipBuild();
        }

        try
        {
            foreach (var (name, data) in entries) AddEntry(name, data);
            if (extras != null)
                foreach (var (name, data) in extras) AddEntry(name, data);

            long cdStart = ms.Length;
            foreach (var e in dir)
                WriteCentralDir(ms, e, dosTime);
            long cdSize = ms.Length - cdStart;
            WriteEOCD(ms, (ushort)dir.Count, (uint)cdSize, (uint)cdStart);
            return ms.ToArray();
        }
        catch (AbortZipBuild)
        {
            return Array.Empty<byte>();
        }
    }

    /// <summary>与 Build 一致的口径，估算指定替换集的输出体积（不真正拼接文件尾时可用作快速预算）。
    /// 未缓存的条目会先压缩（结果进入 cache，后续 Build 免费复用）。</summary>
    public static long EstimateSize(IReadOnlyList<KeyValuePair<string, byte[]>> entries,
        Dictionary<string, byte[]> overrides,
        IReadOnlyList<KeyValuePair<string, byte[]>>? extras,
        IReadOnlyDictionary<string, Raw>? originals, CompressCache cache)
    {
        long sum = 0;
        foreach (var (name, data) in entries)
            sum += CompressedSizeOf(name, data, overrides, originals, cache) + 30 + Encoding.UTF8.GetByteCount(name);
        if (extras != null)
            foreach (var (name, data) in extras)
                sum += CompressedSizeOf(name, data, overrides, originals, cache) + 30 + Encoding.UTF8.GetByteCount(name);
        int count = entries.Count + (extras?.Count ?? 0);
        sum += 46L * count + 22;
        return sum;
    }

    private static long CompressedSizeOf(string name, byte[] data,
        Dictionary<string, byte[]> overrides,
        IReadOnlyDictionary<string, Raw>? originals, CompressCache cache)
    {
        if (name.EndsWith('/')) return 0;
        if (overrides.TryGetValue(name, out var replacement)) data = replacement;
        if (originals != null && !overrides.ContainsKey(name) &&
            originals.TryGetValue(name, out var raw) && ReferenceEquals(raw.Decoded, data))
            return raw.StoredBytes.Length; // 与 Build 复用分支严格一致
        return DeflateLength(data, cache);
    }

    /// <summary>只要压缩后长度时用这个：档位搜索阶段会对同一批图片反复询问上百个档位的体积，
    /// 走 DeflateCached 等于把每档编码结果再复制一份 deflate 副本常驻，是峰值内存的主要来源。
    /// 已缓存的 payload（Build 阶段真正需要的）仍复用，不重复压缩。</summary>
    internal static int DeflateLength(byte[] data, CompressCache cache)
    {
        if (cache.Lens.TryGetValue(data, out int known)) return known;
        int len;
        if (cache.Deflated.TryGetValue(data, out var payload)) len = payload.Length;
        else
        {
            using var ms = new MemoryStream(Math.Max(64, data.Length / 2));
            using (var d = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                d.Write(data, 0, data.Length);
            len = (int)ms.Length;
        }
        cache.Lens[data] = len;
        return len;
    }

    internal static byte[] DeflateCached(byte[] data, CompressCache cache)    {
        if (cache.Deflated.TryGetValue(data, out var hit)) return hit;
        string hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(data));
        if (cache.ByContentHash.TryGetValue(hash, out var byContent))
        {
            cache.Deflated[data] = byContent;
            return byContent;
        }
        using var ms = new MemoryStream(Math.Max(64, data.Length / 2));
        using (var d = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            d.Write(data, 0, data.Length);
        var result = ms.ToArray();
        cache.Deflated[data] = result;
        cache.ByContentHash[hash] = result;
        return result;
    }

    private static uint Crc32Cached(byte[] data, CompressCache cache)
    {
        if (cache.Crcs.TryGetValue(data, out var c)) return c;
        string hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(data));
        if (cache.CrcByHash.TryGetValue(hash, out var byContent))
        {
            cache.Crcs[data] = byContent;
            return byContent;
        }
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        crc ^= 0xFFFFFFFF;
        cache.Crcs[data] = crc;
        cache.CrcByHash[hash] = crc;
        return crc;
    }

    private sealed class AbortZipBuild : Exception { }

    /// <summary>扫描原始 zip 的本地头链，记录每个条目的实际压缩字节。
    /// （.NET 8 的 ZipArchiveEntry 不暴露原始压缩流，需自行解析。）</summary>
    public static void CaptureOriginals(Stream stream, DocxArchive arc, Dictionary<string, Raw> into)
    {
        stream.Position = 0;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var b = ms.ToArray();
        for (int p = 0; p + 30 <= b.Length; )
        {
            uint sig = (uint)(b[p] | b[p + 1] << 8 | b[p + 2] << 16 | b[p + 3] << 24);
            if (sig != 0x04034b50) break;
            ushort method = (ushort)(b[p + 8] | b[p + 9] << 8);
            uint crc = Read32(b, p + 14), csize = Read32(b, p + 18), usize = Read32(b, p + 22);
            int nl = b[p + 26] | b[p + 27] << 8, el = b[p + 28] | b[p + 29] << 8;
            string name = Encoding.UTF8.GetString(b, p + 30, nl).Replace('\\', '/');
            int dataStart = p + 30 + nl + el;
            if ((b[p + 6] & 0x08) != 0)
            {
                p = dataStart; // 带数据描述符的条目不复用（docx 极少见）
                continue;
            }
            if (csize > 0 && dataStart + csize <= b.Length && !name.EndsWith("/"))
            {
                var stored = new byte[csize];
                Array.Copy(b, dataStart, stored, 0, (int)csize);
                ushort m = method == 0 ? (ushort)0 : (method == 8 ? (ushort)8 : (ushort)0xFFFF);
                if (m != 0xFFFF && arc.TryGet(name, out var decoded) && decoded.LongLength == usize)
                    into[name] = new Raw(stored, decoded, crc, csize, m);
                p = dataStart + (int)csize;
            }
            else p = dataStart + (int)csize;
        }
    }

    private static uint Read32(byte[] b, int o) =>
        (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24);

    private sealed record DirEntry(string Name, uint Crc, uint CSize, uint USize,
        ushort Method, uint LocalHeaderPos);

    private static ReadOnlySpan<byte> LocalSig => new byte[] { 0x50, 0x4B, 0x03, 0x04 };
    private static ReadOnlySpan<byte> CentralSig => new byte[] { 0x50, 0x4B, 0x01, 0x02 };
    private static ReadOnlySpan<byte> EocdSig => new byte[] { 0x50, 0x4B, 0x05, 0x06 };

    private static uint ToDosTime(DateTime t)
    {
        int y = Math.Max(1980, t.Year);
        return (uint)((y - 1980) << 25 | t.Month << 21 | t.Day << 16 |
                      t.Hour << 11 | t.Minute << 5 | t.Second / 2);
    }

    private static void WriteLocalHeader(MemoryStream ms, string name, uint crc, uint cSize,
        uint uSize, ushort method, uint dosTime)
    {
        var nb = Encoding.UTF8.GetBytes(name);
        Span<byte> h = stackalloc byte[30];
        LocalSig.CopyTo(h);
        W16(h.Slice(4, 2), 20);
        W16(h.Slice(6, 2), 0x0800);
        W16(h.Slice(8, 2), method);
        W32(h.Slice(10, 4), dosTime);
        W32(h.Slice(14, 4), crc);
        W32(h.Slice(18, 4), cSize);
        W32(h.Slice(22, 4), uSize);
        W16(h.Slice(26, 2), (ushort)nb.Length);
        W16(h.Slice(28, 2), 0);
        ms.Write(h);
        ms.Write(nb);
    }

    private static void WriteCentralDir(MemoryStream ms, DirEntry e, uint dosTime)
    {
        var nb = Encoding.UTF8.GetBytes(e.Name);
        Span<byte> h = stackalloc byte[46];
        CentralSig.CopyTo(h);
        W16(h.Slice(4, 2), 20);
        W16(h.Slice(6, 2), 20);
        W16(h.Slice(8, 2), 0x0800);
        W16(h.Slice(10, 2), e.Method);
        W32(h.Slice(12, 4), dosTime);
        W32(h.Slice(16, 4), e.Crc);
        W32(h.Slice(20, 4), e.CSize);
        W32(h.Slice(24, 4), e.USize);
        W16(h.Slice(28, 2), (ushort)nb.Length);
        W32(h.Slice(42, 4), e.LocalHeaderPos);
        ms.Write(h);
        ms.Write(nb);
    }

    private static void WriteEOCD(MemoryStream ms, ushort count, uint cdSize, uint cdOffset)
    {
        Span<byte> e = stackalloc byte[22];
        EocdSig.CopyTo(e);
        W16(e.Slice(8, 2), count);
        W16(e.Slice(10, 2), count);
        W32(e.Slice(12, 4), cdSize);
        W32(e.Slice(16, 4), cdOffset);
        ms.Write(e);
    }

    private static void W16(Span<byte> b, ushort v) { b[0] = (byte)v; b[1] = (byte)(v >> 8); }
    private static void W32(Span<byte> b, uint v)
    {
        b[0] = (byte)v; b[1] = (byte)(v >> 8); b[2] = (byte)(v >> 16); b[3] = (byte)(v >> 24);
    }
}
