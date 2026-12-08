namespace SlicerNet.Core.Walls.Seams;

/// <summary>64 位梅森旋转（MT19937-64，C++ 标准 <c>std::mt19937_64</c> 的参数与种子初始化，输出逐位确定），用于接缝可见度取样，使样本序列与参照实现相同。</summary>
internal sealed class MersenneTwister64
{
    private const int N = 312;
    private const int M = 156;
    private const ulong MatrixA = 0xB5026F5AA96619E9UL;
    private const ulong UpperMask = 0xFFFFFFFF80000000UL;
    private const ulong LowerMask = 0x7FFFFFFFUL;

    private readonly ulong[] _mt = new ulong[N];
    private int _index;

    public MersenneTwister64(ulong seed)
    {
        _mt[0] = seed;
        for (int i = 1; i < N; i++)
        {
            _mt[i] = (6364136223846793005UL * (_mt[i - 1] ^ (_mt[i - 1] >> 62))) + (ulong)i;
        }

        _index = N;
    }

    /// <summary>下一个 64 位输出。</summary>
    public ulong Next()
    {
        if (_index >= N)
        {
            Twist();
        }

        ulong x = _mt[_index++];
        x ^= (x >> 29) & 0x5555555555555555UL;
        x ^= (x << 17) & 0x71D67FFFEDA60000UL;
        x ^= (x << 37) & 0xFFF7EEE000000000UL;
        x ^= x >> 43;
        return x;
    }

    /// <summary>
    /// <c>std::uniform_real_distribution&lt;double&gt;</c>(0, 1) 配 64 位引擎，照比对基准官方 2.4.1 的 Windows 构建（MSVC STL <c>generate_canonical</c>，P0952R2 写法）：
    /// 一次输出的高 53 位 × 2⁻⁵³，值域 [0, 1)。原照 libc++ 的 double(x) / 2⁶⁴（舍入、可得 1.0），末位可能不同。
    /// </summary>
    public double NextDouble() => SlicerNet.Core.Numerics.MsvcStl.Canonical53(Next());

    private void Twist()
    {
        for (int i = 0; i < N; i++)
        {
            ulong x = (_mt[i] & UpperMask) | (_mt[(i + 1) % N] & LowerMask);
            ulong xa = x >> 1;
            if ((x & 1UL) != 0)
            {
                xa ^= MatrixA;
            }

            _mt[i] = _mt[(i + M) % N] ^ xa;
        }

        _index = 0;
    }
}
