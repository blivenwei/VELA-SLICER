using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.GCode;

namespace SlicerNet.Core.Estimate;

/// <summary>P9 第一遍的物理行序（宿主行之后接其附属行）在定稿写出流上的只读视图：不复制行、不先解码，文本按需以 UTF-8 解码。</summary>
internal sealed class FinalLines
{
    private readonly GcStream _stream;
    private readonly int[] _host;     // k → 宿主行下标
    private readonly HashSet<byte[]>? _markers;

    public FinalLines(GcStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _markers = stream.MarkerLines;
        GcStream.LineList lines = stream.Lines;
        FirstK = new int[lines.Count];
        int count = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            FirstK[i] = count;
            count += 1 + lines[i].After.Count;
        }

        Count = count;
        _host = new int[count];
        for (int i = 0; i < lines.Count; i++)
        {
            int next = i + 1 < lines.Count ? FirstK[i + 1] : count;
            for (int k = FirstK[i]; k < next; k++)
            {
                _host[k] = i;
            }
        }

        Text = new Decoded(this, mask: false);
        TimingText = _markers is null ? Text : new Decoded(this, mask: true);
    }

    /// <summary>所视的写出流。</summary>
    public GcStream Stream => _stream;

    /// <summary>行数（宿主行加附属行）。</summary>
    public int Count { get; }

    /// <summary>宿主行 i 在第一遍行序中的下标。</summary>
    public int[] FirstK { get; }

    /// <summary>原文视图（逐行按需解码）。</summary>
    public IReadOnlyList<string> Text { get; }

    /// <summary>计时视图：不计时的标记行返回同一个 <see cref="TimeEstimator.Transparent"/> 引用，其余同原文；没有标记表时即原文视图。</summary>
    public IReadOnlyList<string> TimingText { get; }

    /// <summary>第 k 行的字节。</summary>
    public ReadOnlySpan<byte> Bytes(int k)
    {
        int i = _host[k];
        int a = k - FirstK[i] - 1;
        GcStreamLine l = _stream.Lines[i];
        return a < 0 ? l.Text : l.After[a];
    }

    /// <summary>第 k 行的身份（宿主行文本位置或附属行数组引用）。</summary>
    public GcLineRef Ref(int k)
    {
        int i = _host[k];
        int a = k - FirstK[i] - 1;
        GcStreamLine l = _stream.Lines[i];
        return a < 0 ? l.Ref : GcLineRef.OfAfter(l.After[a]);
    }

    /// <summary>第 k 行是否为不计时的标记行（宿主行看标记位，附属行看 <see cref="GcStream.MarkerLines"/>）。</summary>
    public bool IsMarker(int k)
    {
        if (_markers is null)
        {
            return false;
        }

        int i = _host[k];
        int a = k - FirstK[i] - 1;
        GcStreamLine l = _stream.Lines[i];
        return a < 0 ? l.IsMarker : _markers.Contains(l.After[a]);
    }

    /// <summary>第 k 行的文本（UTF-8 解码）。</summary>
    public string Decode(int k) => Encoding.UTF8.GetString(Bytes(k));

    private sealed class Decoded(FinalLines owner, bool mask) : IReadOnlyList<string>
    {
        public int Count => owner.Count;

        public string this[int index]
        {
            get
            {
                if ((uint)index >= (uint)owner.Count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                return mask && owner.IsMarker(index) ? TimeEstimator.Transparent : owner.Decode(index);
            }
        }

        public IEnumerator<string> GetEnumerator()
        {
            for (int k = 0; k < owner.Count; k++)
            {
                yield return this[k];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
