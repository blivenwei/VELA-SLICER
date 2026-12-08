namespace SlicerNet.Core.Walls.Fuzzy;

/// <summary>
/// 绒毛皮的随机源：原版 <c>random_value()</c> 的 <c>std::mt19937</c> 加 <c>std::uniform_real_distribution&lt;double&gt;(0, 1)</c>，
/// 照比对基准官方 2.4.1 的 Windows 构建（MSVC STL）逐位移植：32 位 MT19937；<c>generate_canonical&lt;double, 53&gt;</c>（P0952R2 写法）取两个输出，
/// S = (g₁ ≫ 11) + (g₂ ≪ 21)，返回 S·2⁻⁵³，值域 [0, 1)。原照 macOS libc++ 的 (g₁ + g₂·2³²)·2⁻⁶⁴（舍入、可得 1.0）。
/// <para>
/// 原版的种子来自 <c>std::random_device</c>（每线程一个 <c>thread_local</c> 引擎，跨调用连续取数），每次运行都不同，因此原版本身不可复现。
/// 本移植不自取熵：由调用方给定 32 位种子并持有实例（同一实例跨调用连续取数，等同原版的一个线程）。
/// </para>
/// </summary>
internal sealed class FuzzyRandom
{
    private const int N = 624;
    private const int M = 397;
    private const uint MatrixA = 0x9908B0DFu;
    private const uint UpperMask = 0x80000000u;
    private const uint LowerMask = 0x7FFFFFFFu;

    private readonly uint[] _mt = new uint[N];
    private int _index;

    public FuzzyRandom(uint seed)
    {
        _mt[0] = seed;
        for (int i = 1; i < N; i++)
        {
            _mt[i] = unchecked((1812433253u * (_mt[i - 1] ^ (_mt[i - 1] >> 30))) + (uint)i);
        }

        _index = N;
    }

    /// <summary>下一个 32 位输出（标准 MT19937 的旋转与回火）。</summary>
    public uint NextUInt32()
    {
        if (_index >= N)
        {
            Twist();
        }

        uint y = _mt[_index++];
        y ^= y >> 11;
        y ^= (y << 7) & 0x9D2C5680u;
        y ^= (y << 15) & 0xEFC60000u;
        y ^= y >> 18;
        return y;
    }

    /// <summary>[0, 1)（MSVC generate_canonical，见类注释）。</summary>
    public double NextDouble()
    {
        uint g1 = NextUInt32();
        uint g2 = NextUInt32();
        return SlicerNet.Core.Numerics.MsvcStl.Canonical53(g1, g2);
    }

    private void Twist()
    {
        for (int i = 0; i < N; i++)
        {
            uint x = (_mt[i] & UpperMask) | (_mt[(i + 1) % N] & LowerMask);
            uint xa = x >> 1;
            if ((x & 1u) != 0)
            {
                xa ^= MatrixA;
            }

            _mt[i] = _mt[(i + M) % N] ^ xa;
        }

        _index = 0;
    }
}
