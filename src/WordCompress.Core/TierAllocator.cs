using System.Threading;

namespace WordCompress.Core;

/// <summary>逐图档位分配。不再让所有图片停在同一个档位序号上，而是每一步都挑
/// "每单位感知劣化省下最多字节"的那张图推进：省字节多、变糊少的先动，
/// 小图和截图因此自然停在浅档，压缩量由还有油水的大图承担。目标越紧推进越深，
/// 画质底线随目标大小浮动而不是写死；需要时一路走到最深档（底线让位于达标）。</summary>
public sealed class TierAllocator
{
    private readonly List<MediaImage> _images;
    private readonly Func<int, int, long> _sizeOf; // (图序号, 档位下标) -> 该条目在 zip 里占的字节
    private readonly int[] _pos;                   // 每图当前停在 Stops 的第几个停靠点
    private readonly long[] _curSize;
    private readonly List<(int Img, long Saved, int FromPos)> _taken = new();
    private readonly PriorityQueue<(int Img, int Pos), double> _heap = new();
    private readonly long _target;
    private readonly CancellationToken _cancel;
    private readonly Action<int>? _onProgress;
    private int _movesSinceReport;

    private TierAllocator(List<MediaImage> images, Func<int, int, long> sizeOf,
        long baseBytes, long target, CancellationToken cancel, Action<int>? onProgress)
    {
        _images = images;
        _sizeOf = sizeOf;
        _pos = new int[images.Count];
        _curSize = new long[images.Count];
        _target = target;
        _cancel = cancel;
        _onProgress = onProgress;
        Estimate = baseBytes;
        for (int i = 0; i < images.Count; i++)
        {
            _curSize[i] = sizeOf(i, images[i].StopSlot(0));
            Estimate += _curSize[i];
            PushNext(i);
        }
    }

    /// <summary>从最浅档出发推进到估算总量不超过 target；无法达标时停在最深档并令 Reached=false。</summary>
    public static TierAllocator Run(List<MediaImage> images, Func<int, int, long> sizeOf,
        long baseBytes, long target, CancellationToken cancel, Action<int>? onProgress = null)
    {
        var al = new TierAllocator(images, sizeOf, baseBytes, target, cancel, onProgress);
        while (al.Estimate > al._target && al.Advance()) { }
        al.Trim();
        return al;
    }

    /// <summary>估算的整包字节数（与实际构建同一口径，误差仅 zip 头尾与 rels 改写的几十字节）。</summary>
    public long Estimate { get; private set; }

    public bool Reached => Estimate <= _target;

    /// <summary>每张图最终选定的档位下标。</summary>
    public int[] Slots
    {
        get
        {
            var slots = new int[_images.Count];
            for (int i = 0; i < slots.Length; i++) slots[i] = _images[i].StopSlot(_pos[i]);
            return slots;
        }
    }

    /// <summary>用真实包体校准估算：估算漏掉的 rels 改写、[Content_Types] 增量等按整体偏差补上，
    /// 后续推进决策才对着真实差距算，而不是差几 KB 却以为已达标。</summary>
    public void Calibrate(long actualTotal) => Estimate += actualTotal - Estimate;

    /// <summary>推进一步。实际构建后若仍略超目标，可按同一优先级继续推进；已无步可走返回 false。</summary>
    public bool Advance()
    {
        while (_heap.Count > 0)
        {
            _cancel.ThrowIfCancellationRequested();
            var (i, toPos) = _heap.Dequeue();
            // 堆里存的是"推进到"的停靠点，只有正好是当前停靠点的下一档才有效；
            // 回退或重复入队留下的其它位置一律丢弃
            if (toPos != _pos[i] + 1) continue;
            var im = _images[i];
            if (toPos >= im.StopCount) continue;
            long after = _sizeOf(i, im.StopSlot(toPos));
            long saved = _curSize[i] - after;
            _pos[i] = toPos;
            _curSize[i] = after;
            Estimate -= saved;
            if (saved > 0) _taken.Add((i, saved, toPos - 1));
            PushNext(i);
            if (_onProgress != null && ++_movesSinceReport >= 256)
            {
                _movesSinceReport = 0;
                _onProgress(_taken.Count);
            }
            return true;
        }
        return false;
    }

    /// <summary>逆序撤销其实并不需要的推进：撤销后仍不超目标的步一律回退，让输出尽量接近目标。</summary>
    private void Trim()
    {
        for (int t = _taken.Count - 1; t >= 0; t--)
        {
            _cancel.ThrowIfCancellationRequested();
            var (img, saved, fromPos) = _taken[t];
            // 该图若还停在更深的档上（后面那一步没被撤销），这一步就不能单独回退
            if (_pos[img] != fromPos + 1) continue;
            if (Estimate + saved > _target) continue;
            _pos[img] = fromPos;
            _curSize[img] = _sizeOf(img, _images[img].StopSlot(fromPos));
            Estimate += saved;
            _taken.RemoveAt(t);
            PushNext(img); // 回退出来的这一步重新可用，过期项靠位置校验丢弃
        }
    }

    /// <summary>优先级 = 感知劣化增量 / 省下字节，越小越优先；省不到字节的步排到最后。</summary>
    private void PushNext(int i)
    {
        var im = _images[i];
        int toPos = _pos[i] + 1;
        if (toPos >= im.StopCount) return;
        double cost = im.TierCost(im.StopSlot(toPos)) - im.TierCost(im.StopSlot(_pos[i]));
        long saved = _curSize[i] - _sizeOf(i, im.StopSlot(toPos));
        _heap.Enqueue((i, toPos), saved > 0 ? cost / saved : 1.0 + cost);
    }
}
