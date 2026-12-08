using System;
using System.Numerics;

namespace SlicerNet.Core.Mesh;

/// <summary>
/// binary64 元素的 3×3 行列式的精确符号：每个元素是精确有理数 ±m·2^e，
/// 统一乘以 2^(−e_min) 化为整数后用 BigInteger 计算。低频（每个不同矩阵一次），故允许用 BigInteger。
/// </summary>
internal static class ExactDeterminant
{
    public static int Sign3x3(Affine34 a)
    {
        // 快速路径：左上 3×3 为对角阵（含单位阵与纯平移，最常见）时，行列式符号即三个对角元符号之积（精确）。
        if (a.A01 == 0 && a.A02 == 0 && a.A10 == 0 && a.A12 == 0 && a.A20 == 0 && a.A21 == 0
            && double.IsFinite(a.A00) && double.IsFinite(a.A11) && double.IsFinite(a.A22))
        {
            return Math.Sign(a.A00) * Math.Sign(a.A11) * Math.Sign(a.A22);
        }

        Span<double> v = [a.A00, a.A01, a.A02, a.A10, a.A11, a.A12, a.A20, a.A21, a.A22];
        int minExp = int.MaxValue;
        Span<long> mant = stackalloc long[9];
        Span<int> exps = stackalloc int[9];
        Span<bool> neg = stackalloc bool[9];
        for (int i = 0; i < 9; i++)
        {
            if (!double.IsFinite(v[i]))
            {
                throw new ArgumentException("matrix element must be finite");
            }

            Numerics.LengthConversion.Decompose(v[i], out neg[i], out mant[i], out exps[i]);
            if (mant[i] != 0)
            {
                minExp = Math.Min(minExp, exps[i]);
            }
        }

        if (minExp == int.MaxValue)
        {
            return 0;
        }

        var n = new BigInteger[9];
        for (int i = 0; i < 9; i++)
        {
            BigInteger x = mant[i] == 0 ? BigInteger.Zero : (BigInteger)mant[i] << (exps[i] - minExp);
            n[i] = neg[i] ? -x : x;
        }

        BigInteger det =
            (n[0] * ((n[4] * n[8]) - (n[5] * n[7])))
            - (n[1] * ((n[3] * n[8]) - (n[5] * n[6])))
            + (n[2] * ((n[3] * n[7]) - (n[4] * n[6])));
        return det.Sign;
    }
}
