using System.IO.Compression;
using System.Text;

namespace WordCompress.Core;

/// <summary>docx = zip。整包载入内存，允许删除部件、替换部件内容，按指定压缩级别重建。</summary>
public sealed class DocxArchive
{
    // 有序字典：保持原始条目顺序（[Content_Types].xml 通常在最前）
    private readonly List<KeyValuePair<string, byte[]>> _entries = new();
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);

    public IReadOnlyList<KeyValuePair<string, byte[]>> Entries => _entries;

    public static DocxArchive Load(string path)
    {
        using var fs = File.OpenRead(path);
        return Load(fs);
    }

    public static DocxArchive Load(Stream stream)
    {
        var arc = new DocxArchive();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var e in zip.Entries)
        {
            using var es = e.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            arc.AddInternal(e.FullName, ms.ToArray());
        }
        return arc;
    }

    private void AddInternal(string name, byte[] data)
    {
        name = name.Replace('\\', '/');
        if (_index.ContainsKey(name)) return; // 同名条目只保留第一个
        _index[name] = _entries.Count;
        _entries.Add(new KeyValuePair<string, byte[]>(name, data));
    }

    public bool TryGet(string name, out byte[] data)
    {
        if (_index.TryGetValue(name, out var i))
        {
            data = _entries[i].Value;
            return true;
        }
        data = Array.Empty<byte>();
        return false;
    }

    public bool Contains(string name) => _index.ContainsKey(name);

    public void Set(string name, byte[] data)
    {
        name = name.Replace('\\', '/');
        if (_index.TryGetValue(name, out var i))
        {
            _entries[i] = new KeyValuePair<string, byte[]>(name, data);
        }
        else
        {
            _index[name] = _entries.Count;
            _entries.Add(new KeyValuePair<string, byte[]>(name, data));
        }
    }

    public bool Remove(string name)
    {
        name = name.Replace('\\', '/');
        if (!_index.TryGetValue(name, out var i)) return false;
        _entries.RemoveAt(i);
        _index.Remove(name);
        for (int j = i; j < _entries.Count; j++)
            _index[_entries[j].Key] = j;
        return true;
    }

    public string? GetText(string name, Encoding? enc = null)
        => TryGet(name, out var d) ? (enc ?? Encoding.UTF8).GetString(d) : null;

    public byte[] Rebuild(long? earlyAbortLimit = null)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in _entries)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.SmallestSize);
                using var es = entry.Open();
                es.Write(data, 0, data.Length);
                if (earlyAbortLimit.HasValue && ms.Length > earlyAbortLimit.Value)
                    return new byte[0]; // 提前放弃：已经超预算
            }
        }
        return ms.ToArray();
    }

    public void Save(string path) => File.WriteAllBytes(path, Rebuild());
}
