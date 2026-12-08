using System;

namespace SlicerNet.Core.Geo.Scan;

/// <summary>点对边的符号：orient(low(e), up(e), p) 的符号。</summary>
internal interface IEdgeSign
{
    public int Sign(int edge);
}

/// <summary>状态结构的抽象契约：按扫描线自西向东排列的边序列，按位置插入、删除，按单调三值谓词求"经过 p 的段"。两种实现对相同的操作序列必须给出相同的序列。</summary>
internal interface IStatusSequence
{
    public void Init(ScanBuffers ws);

    public void Reset(int capacity);

    public int First();

    public int Next(int node);

    public int Prev(int node);

    /// <summary>插在 after 之后；after = −1 表示插在最西端。</summary>
    public void InsertAfter(int after, int node);

    public void Remove(int node);

    /// <summary>树序中最东的 sgn &lt; 0 的节点，没有时为 −1。</summary>
    public int LastNegative<TSign>(ref TSign sign)
        where TSign : struct, IEdgeSign;

    /// <summary>树序中最西的 sgn &gt; 0 的节点，没有时为 −1。</summary>
    public int FirstPositive<TSign>(ref TSign sign)
        where TSign : struct, IEdgeSign;

    public void Locate<TSign>(ref TSign sign, out int lastNegative, out int firstPositive)
        where TSign : struct, IEdgeSign;
}

/// <summary>节点池 AVL 树，节点号即边号，隐式键。最坏每次操作 O(log n)。</summary>
internal struct AvlStatus : IStatusSequence
{
    private int[] _left;
    private int[] _right;
    private int[] _parent;
    private int[] _height;
    private ScanBuffers _ws;

    public void Init(ScanBuffers ws)
    {
        _left = ws.TreeLeft;
        _right = ws.TreeRight;
        _parent = ws.TreeParent;
        _height = ws.TreeHeight;
        _ws = ws;
        _ws.StatusRoot = -1;
    }

    internal readonly int Root => _ws.StatusRoot;

    internal readonly int LeftOf(int x) => _left[x];

    internal readonly int RightOf(int x) => _right[x];

    internal readonly int ParentOf(int x) => _parent[x];

    internal readonly int HeightOf(int x) => H(x);

    public readonly void Reset(int capacity)
    {
        _ws.StatusRoot = -1;
    }

    public readonly int First() => _ws.StatusRoot < 0 ? -1 : Leftmost(_ws.StatusRoot);

    public readonly int Next(int node)
    {
        if (_right[node] >= 0)
        {
            return Leftmost(_right[node]);
        }

        int x = node;
        int p = _parent[x];
        while (p >= 0 && _right[p] == x)
        {
            x = p;
            p = _parent[x];
        }

        return p;
    }

    public readonly int Prev(int node)
    {
        if (_left[node] >= 0)
        {
            int x = _left[node];
            while (_right[x] >= 0)
            {
                x = _right[x];
            }

            return x;
        }

        int y = node;
        int p = _parent[y];
        while (p >= 0 && _left[p] == y)
        {
            y = p;
            p = _parent[y];
        }

        return p;
    }

    public readonly void InsertAfter(int after, int node)
    {
        _left[node] = -1;
        _right[node] = -1;
        _height[node] = 1;
        if (_ws.StatusRoot < 0)
        {
            _parent[node] = -1;
            _ws.StatusRoot = node;
            return;
        }

        int attach;
        bool asLeft;
        if (after < 0)
        {
            attach = Leftmost(_ws.StatusRoot);
            asLeft = true;
        }
        else if (_right[after] < 0)
        {
            attach = after;
            asLeft = false;
        }
        else
        {
            attach = Leftmost(_right[after]);
            asLeft = true;
        }

        _parent[node] = attach;
        if (asLeft)
        {
            _left[attach] = node;
        }
        else
        {
            _right[attach] = node;
        }

        RebalanceFrom(attach);
    }

    public readonly void Remove(int z)
    {
        if (_left[z] < 0 || _right[z] < 0)
        {
            int child = _left[z] >= 0 ? _left[z] : _right[z];
            int p = _parent[z];
            ReplaceChild(p, z, child);
            if (child >= 0)
            {
                _parent[child] = p;
            }

            RebalanceFrom(p);
            return;
        }

        int y = Leftmost(_right[z]);
        int start;
        if (_parent[y] != z)
        {
            int yp = _parent[y];
            ReplaceChild(yp, y, _right[y]);
            if (_right[y] >= 0)
            {
                _parent[_right[y]] = yp;
            }

            _right[y] = _right[z];
            _parent[_right[y]] = y;
            start = yp;
        }
        else
        {
            start = y;
        }

        ReplaceChild(_parent[z], z, y);
        _parent[y] = _parent[z];
        _left[y] = _left[z];
        _parent[_left[y]] = y;
        RebalanceFrom(start);
    }

    public readonly int LastNegative<TSign>(ref TSign sign)
        where TSign : struct, IEdgeSign
    {
        int node = _ws.StatusRoot;
        int result = -1;
        while (node >= 0)
        {
            if (sign.Sign(node) < 0)
            {
                result = node;
                node = _right[node];
            }
            else
            {
                node = _left[node];
            }
        }

        return result;
    }

    public readonly int FirstPositive<TSign>(ref TSign sign)
        where TSign : struct, IEdgeSign
    {
        int node = _ws.StatusRoot;
        int result = -1;
        while (node >= 0)
        {
            if (sign.Sign(node) > 0)
            {
                result = node;
                node = _left[node];
            }
            else
            {
                node = _right[node];
            }
        }

        return result;
    }

    public readonly void Locate<TSign>(ref TSign sign, out int lastNegative, out int firstPositive)
        where TSign : struct, IEdgeSign
    {
        int node = _ws.StatusRoot;
        int ln = -1, fp = -1;
        while (node >= 0)
        {
            int s = sign.Sign(node);
            if (s < 0)
            {
                ln = node;
                node = _right[node];
            }
            else if (s > 0)
            {
                fp = node;
                node = _left[node];
            }
            else
            {
                for (int x = _left[node]; x >= 0;)
                {
                    if (sign.Sign(x) < 0)
                    {
                        ln = x;
                        x = _right[x];
                    }
                    else
                    {
                        x = _left[x];
                    }
                }

                for (int x = _right[node]; x >= 0;)
                {
                    if (sign.Sign(x) > 0)
                    {
                        fp = x;
                        x = _left[x];
                    }
                    else
                    {
                        x = _right[x];
                    }
                }

                break;
            }
        }

        lastNegative = ln;
        firstPositive = fp;
    }

    private readonly int Leftmost(int x)
    {
        while (_left[x] >= 0)
        {
            x = _left[x];
        }

        return x;
    }

    private readonly int H(int x) => x < 0 ? 0 : _height[x];

    private readonly void Update(int x) => _height[x] = 1 + Math.Max(H(_left[x]), H(_right[x]));

    private readonly void ReplaceChild(int parent, int oldChild, int newChild)
    {
        if (parent < 0)
        {
            _ws.StatusRoot = newChild;
        }
        else if (_left[parent] == oldChild)
        {
            _left[parent] = newChild;
        }
        else
        {
            _right[parent] = newChild;
        }
    }

    private readonly int RotateLeft(int x)
    {
        int y = _right[x];
        _right[x] = _left[y];
        if (_left[y] >= 0)
        {
            _parent[_left[y]] = x;
        }

        _parent[y] = _parent[x];
        ReplaceChild(_parent[x], x, y);
        _left[y] = x;
        _parent[x] = y;
        Update(x);
        Update(y);
        return y;
    }

    private readonly int RotateRight(int x)
    {
        int y = _left[x];
        _left[x] = _right[y];
        if (_right[y] >= 0)
        {
            _parent[_right[y]] = x;
        }

        _parent[y] = _parent[x];
        ReplaceChild(_parent[x], x, y);
        _right[y] = x;
        _parent[x] = y;
        Update(x);
        Update(y);
        return y;
    }

    private readonly void RebalanceFrom(int x)
    {
        while (x >= 0)
        {
            Update(x);
            int bf = H(_left[x]) - H(_right[x]);
            if (bf > 1)
            {
                if (H(_left[_left[x]]) < H(_right[_left[x]]))
                {
                    RotateLeft(_left[x]);
                }

                x = RotateRight(x);
            }
            else if (bf < -1)
            {
                if (H(_right[_right[x]]) < H(_left[_right[x]]))
                {
                    RotateRight(_right[x]);
                }

                x = RotateLeft(x);
            }

            x = _parent[x];
        }
    }
}

/// <summary>快速路径用的线性数组状态结构（≤ 16 项）。</summary>
internal struct LinearStatus : IStatusSequence
{
    private int[] _seq;
    private int[] _pos;
    private ScanBuffers _ws;

    public void Init(ScanBuffers ws)
    {
        _seq = ws.TreeLeft;
        _pos = ws.TreeRight;
        _ws = ws;
        _ws.StatusCount = 0;
    }

    public readonly void Reset(int capacity)
    {
        _ws.StatusCount = 0;
    }

    public readonly int First() => _ws.StatusCount == 0 ? -1 : _seq[0];

    public readonly int Next(int node)
    {
        int i = _pos[node] + 1;
        return i < _ws.StatusCount ? _seq[i] : -1;
    }

    public readonly int Prev(int node)
    {
        int i = _pos[node] - 1;
        return i >= 0 ? _seq[i] : -1;
    }

    public readonly void InsertAfter(int after, int node)
    {
        int at = after < 0 ? 0 : _pos[after] + 1;
        for (int i = _ws.StatusCount; i > at; i--)
        {
            _seq[i] = _seq[i - 1];
            _pos[_seq[i]] = i;
        }

        _seq[at] = node;
        _pos[node] = at;
        _ws.StatusCount++;
    }

    public readonly void Remove(int node)
    {
        int at = _pos[node];
        for (int i = at; i < _ws.StatusCount - 1; i++)
        {
            _seq[i] = _seq[i + 1];
            _pos[_seq[i]] = i;
        }

        _ws.StatusCount--;
    }

    public readonly int LastNegative<TSign>(ref TSign sign)
        where TSign : struct, IEdgeSign
    {
        int result = -1;
        for (int i = 0; i < _ws.StatusCount; i++)
        {
            if (sign.Sign(_seq[i]) < 0)
            {
                result = _seq[i];
            }
            else
            {
                break;
            }
        }

        return result;
    }

    public readonly int FirstPositive<TSign>(ref TSign sign)
        where TSign : struct, IEdgeSign
    {
        for (int i = _ws.StatusCount - 1; i >= 0; i--)
        {
            if (sign.Sign(_seq[i]) <= 0)
            {
                return i + 1 < _ws.StatusCount ? _seq[i + 1] : -1;
            }
        }

        return _ws.StatusCount > 0 ? _seq[0] : -1;
    }

    public readonly void Locate<TSign>(ref TSign sign, out int lastNegative, out int firstPositive)
        where TSign : struct, IEdgeSign
    {
        lastNegative = LastNegative(ref sign);
        firstPositive = FirstPositive(ref sign);
    }
}
