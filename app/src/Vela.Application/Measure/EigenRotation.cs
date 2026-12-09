// This file is derived from Eigen 3.3.7 (https://eigen.tuxfamily.org, as vendored in Bambu Studio 2.9.2.62 src/eigen)
// and is therefore distributed under the Mozilla Public License, v. 2.0. Ported operation by operation from:
//   Eigen/src/Geometry/Quaternion.h          (QuaternionBase::setFromTwoVectors, toRotationMatrix)
//     Copyright (C) 2008-2010 Gael Guennebaud <gael.guennebaud@inria.fr>
//     Copyright (C) 2009 Mathieu Gautier <mathieu.gautier@cea.fr>
//   Eigen/src/SVD/JacobiSVD.h                (JacobiSVD scaling and QR preconditioner, matrixV)
//     Copyright (C) 2009-2010 Benoit Jacob <jacob.benoit.1@gmail.com>
//     Copyright (C) 2013-2014 Gael Guennebaud <gael.guennebaud@inria.fr>
//   Eigen/src/QR/ColPivHouseholderQR.h       (ColPivHouseholderQR::computeInPlace)
//     Copyright (C) 2008-2009 Gael Guennebaud <gael.guennebaud@inria.fr>
//     Copyright (C) 2009 Benoit Jacob <jacob.benoit.1@gmail.com>
//   Eigen/src/Householder/Householder.h      (makeHouseholder, applyHouseholderOnTheLeft)
//     Copyright (C) 2010 Benoit Jacob <jacob.benoit.1@gmail.com>
//     Copyright (C) 2009 Gael Guennebaud <gael.guennebaud@inria.fr>
//   Eigen/src/Householder/HouseholderSequence.h (HouseholderSequence::evalTo)
//     Copyright (C) 2009 Gael Guennebaud <gael.guennebaud@inria.fr>
//     Copyright (C) 2010 Benoit Jacob <jacob.benoit.1@gmail.com>
//
// This Source Code Form is subject to the terms of the Mozilla
// Public License v. 2.0. If a copy of the MPL was not distributed
// with this file, You can obtain one at http://mozilla.org/MPL/2.0/.

namespace Vela.Application.Measure;

/// <summary>Eigen's <c>Quaterniond().setFromTwoVectors(from, to).toRotationMatrix()</c>, which Bambu's Geometry::rotation_from_two_vectors
/// calls. Ported operation by operation: for (nearly) opposite vectors the axis is the third right singular vector of the 2x3
/// matrix [v0; v1] (JacobiSVD with its ColPivHouseholderQR preconditioner), so the turn it picks is the original's.</summary>
public static class EigenRotation
{
    private const double DummyPrecision = 1e-12;

    public static double[] FromTwoVectors(Vec3d from, Vec3d to)
    {
        var v0 = Normalized(from);
        var v1 = Normalized(to);
        var c = v1.Dot(v0);
        double w, x, y, z;
        if (c < -1 + DummyPrecision)
        {
            c = Math.Max(c, -1);
            var axis = NullAxis(v0, v1);
            var w2 = (1 + c) * 0.5;
            w = Math.Sqrt(w2);
            var s = Math.Sqrt(1 - w2);
            (x, y, z) = (axis.X * s, axis.Y * s, axis.Z * s);
        }
        else
        {
            var axis = v0.Cross(v1);
            var s = Math.Sqrt((1 + c) * 2);
            var invs = 1 / s;
            (x, y, z) = (axis.X * invs, axis.Y * invs, axis.Z * invs);
            w = s * 0.5;
        }
        return ToRotationMatrix(w, x, y, z);
    }

    public static double[] FromTwoVectors4(Vec3d from, Vec3d to)
    {
        var r = FromTwoVectors(from, to);
        return [r[0], r[1], r[2], 0, r[3], r[4], r[5], 0, r[6], r[7], r[8], 0, 0, 0, 0, 1];
    }

    private static Vec3d Normalized(Vec3d v)
    {
        var n = v.X * v.X + v.Y * v.Y + v.Z * v.Z;
        return n > 0 ? new Vec3d(v.X / Math.Sqrt(n), v.Y / Math.Sqrt(n), v.Z / Math.Sqrt(n)) : v;
    }

    private static double[] ToRotationMatrix(double w, double x, double y, double z)
    {
        double tx = 2 * x, ty = 2 * y, tz = 2 * z;
        double twx = tx * w, twy = ty * w, twz = tz * w;
        double txx = tx * x, txy = ty * x, txz = tz * x;
        double tyy = ty * y, tyz = tz * y, tzz = tz * z;
        return [1 - (tyy + tzz), txy - twz, txz + twy,
                txy + twz, 1 - (txx + tzz), tyz - twx,
                txz - twy, tyz + twx, 1 - (txx + tyy)];
    }

    /// <summary>Third column of the Householder Q of the column-pivoted QR of [v0; v1]ᵀ, i.e. JacobiSVD's matrixV().col(2) (the 2x2 SVD
    /// that follows only turns and swaps the first two columns).</summary>
    internal static Vec3d NullAxis(Vec3d v0, Vec3d v1)
    {
        // a = m.adjoint(): 3 rows, 2 columns (v0 and v1); the matrix is first divided by its largest absolute coefficient (as JacobiSVD)
        var scale = new[] { v0.X, v0.Y, v0.Z, v1.X, v1.Y, v1.Z }.Max(Math.Abs);
        if (scale == 0) scale = 1;
        var a = new double[3, 2] { { v0.X / scale, v1.X / scale }, { v0.Y / scale, v1.Y / scale }, { v0.Z / scale, v1.Z / scale } };
        const int rows = 3, cols = 2, size = 2;
        double Norm(int col, int from) { double s = 0; for (var r = from; r < rows; r++) s += a[r, col] * a[r, col]; return Math.Sqrt(s); }
        var colNormsDirect = new double[cols];
        var colNormsUpdated = new double[cols];
        for (var k = 0; k < cols; k++) colNormsUpdated[k] = colNormsDirect[k] = Norm(k, 0);
        var normDowndateThreshold = Math.Sqrt(2.220446049250313e-16);   // sqrt(NumTraits<double>::epsilon())
        var hCoeffs = new double[size];
        for (var k = 0; k < size; k++)
        {
            // the biggest remaining column (maxCoeff keeps the first of equal ones)
            var biggest = k;
            for (var j = k + 1; j < cols; j++) if (colNormsUpdated[j] > colNormsUpdated[biggest]) biggest = j;
            if (biggest != k)
            {
                for (var r = 0; r < rows; r++) (a[r, k], a[r, biggest]) = (a[r, biggest], a[r, k]);
                (colNormsUpdated[k], colNormsUpdated[biggest]) = (colNormsUpdated[biggest], colNormsUpdated[k]);
                (colNormsDirect[k], colNormsDirect[biggest]) = (colNormsDirect[biggest], colNormsDirect[k]);
            }
            var n = rows - k;
            double tailSqNorm = 0;
            for (var r = k + 1; r < rows; r++) tailSqNorm += a[r, k] * a[r, k];
            var c0 = a[k, k];
            double tau, beta;
            if (n == 1 || tailSqNorm <= 2.2250738585072014e-308)   // numeric_limits<double>::min()
            {
                tau = 0; beta = c0;
                for (var r = k + 1; r < rows; r++) a[r, k] = 0;
            }
            else
            {
                beta = Math.Sqrt(c0 * c0 + tailSqNorm);
                if (c0 >= 0) beta = -beta;
                for (var r = k + 1; r < rows; r++) a[r, k] /= (c0 - beta);
                tau = (beta - c0) / beta;
            }
            hCoeffs[k] = tau;
            a[k, k] = beta;
            for (var j = k + 1; j < cols; j++)
            {
                if (n == 1) { a[k, j] *= 1 - tau; continue; }
                if (tau == 0) continue;
                double tmp = 0;
                for (var r = k + 1; r < rows; r++) tmp += a[r, k] * a[r, j];
                tmp += a[k, j];
                a[k, j] -= tau * tmp;
                for (var r = k + 1; r < rows; r++) a[r, j] -= tau * a[r, k] * tmp;
            }
            for (var j = k + 1; j < cols; j++)
            {
                if (colNormsUpdated[j] == 0) continue;
                var temp = Math.Abs(a[k, j]) / colNormsUpdated[j];
                temp = (1 + temp) * (1 - temp);
                temp = temp < 0 ? 0 : temp;
                var ratio = colNormsUpdated[j] / colNormsDirect[j];
                var temp2 = temp * ratio * ratio;
                if (temp2 <= normDowndateThreshold) colNormsUpdated[j] = colNormsDirect[j] = Norm(j, k + 1);
                else colNormsUpdated[j] *= Math.Sqrt(temp);
            }
        }
        // householderQ().evalTo(V): identity, then H1 on the bottom right 2x2, then H0 on the whole (both from the left)
        var q = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        for (var k = size - 1; k >= 0; k--)
        {
            var tau = hCoeffs[k];
            var cornerRows = rows - k;
            if (cornerRows == 1) { for (var j = k; j < rows; j++) q[k, j] *= 1 - tau; continue; }
            if (tau == 0) continue;
            for (var j = k; j < rows; j++)
            {
                double tmp = 0;
                for (var r = k + 1; r < rows; r++) tmp += a[r, k] * q[r, j];
                tmp += q[k, j];
                q[k, j] -= tau * tmp;
                for (var r = k + 1; r < rows; r++) q[r, j] -= tau * a[r, k] * tmp;
            }
        }
        return new Vec3d(q[0, 2], q[1, 2], q[2, 2]);
    }
}
