// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Globalization;
using System.Text;

namespace Prowl.Vector;

/// <summary>A 4x4 matrix of doubles.</summary>
[System.Serializable]
public partial struct Double4x4 : System.IEquatable<Double4x4>, IFormattable
{
    /// <summary>Double4x4 identity transform.</summary>
    public static readonly Double4x4 Identity = new Double4x4(new Double4(1.0, 0.0, 0.0, 0.0), new Double4(0.0, 1.0, 0.0, 0.0), new Double4(0.0, 0.0, 1.0, 0.0), new Double4(0.0, 0.0, 0.0, 1.0));
    /// <summary>Double4x4 zero value.</summary>
    public static readonly Double4x4 Zero = new Double4x4(Double4.Zero, Double4.Zero, Double4.Zero, Double4.Zero);


    /// <summary>Column 0 of the matrix.</summary>
    public Double4 C0;
    /// <summary>Column 1 of the matrix.</summary>
    public Double4 C1;
    /// <summary>Column 2 of the matrix.</summary>
    public Double4 C2;
    /// <summary>Column 3 of the matrix.</summary>
    public Double4 C3;


    #region Properties

    /// <summary>Gets or sets the translation component of the matrix.</summary>
    public Double4 Translation
    {
        get => C3;
        set => C3 = value;
    }

    /// <summary>Returns a reference to the Double4 (column) at a specified index.</summary>
    public unsafe ref Double4 this[int index]
    {
        get
        {
            if ((uint)index >= 4)
                throw new System.ArgumentOutOfRangeException(nameof(index), $"Column index must be between 0 and 3, but was {index}.");

            fixed (Double4* pC0 = &this.C0)
            {
                return ref pC0[index];
            }
        }
    }

    /// <summary>Returns the element at row and column indices.</summary>
    public double this[int row, int column]
    {
        get
        {
            if ((uint)column >= 4)
                throw new System.ArgumentOutOfRangeException(nameof(column));
            return this[column][row];
        }
        set
        {
            if ((uint)column >= 4)
                throw new System.ArgumentOutOfRangeException(nameof(column));
            Double4 temp = this[column];
            temp[row] = value;
            this[column] = temp;
        }
    }

    #endregion


    #region Constructors

    public Double4x4(Double4 col0, Double4 col1, Double4 col2, Double4 col3)
    {
        this.C0 = col0;
        this.C1 = col1;
        this.C2 = col2;
        this.C3 = col3;
    }

    public Double4x4(double m00, double m01, double m02, double m03, double m10, double m11, double m12, double m13, double m20, double m21, double m22, double m23, double m30, double m31, double m32, double m33)
    {
        this.C0 = new Double4(m00, m10, m20, m30);
        this.C1 = new Double4(m01, m11, m21, m31);
        this.C2 = new Double4(m02, m12, m22, m32);
        this.C3 = new Double4(m03, m13, m23, m33);
    }

    public Double4x4(double v)
    {
        this.C0 = new Double4(v);
        this.C1 = new Double4(v);
        this.C2 = new Double4(v);
        this.C3 = new Double4(v);
    }

    public Double4x4(Float4x4 m)
    {
        this.C0 = new Double4(m.C0);
        this.C1 = new Double4(m.C1);
        this.C2 = new Double4(m.C2);
        this.C3 = new Double4(m.C3);
    }

    /// <summary>Constructs a Double4x4 from a Double3x3 rotation matrix and a Double3 translation vector.</summary>
    public Double4x4(Double3x3 rotation, Double3 translation)
    {
        C0 = new Double4(rotation.C0, 0.0);
        C1 = new Double4(rotation.C1, 0.0);
        C2 = new Double4(rotation.C2, 0.0);
        C3 = new Double4(translation, 1.0);
    }

    /// <summary>Constructs a Double4x4 from a QuaternionD rotation and a Double3 translation vector.</summary>
    public Double4x4(Quaternion rotation, Double3 translation)
    {
        Double3x3 rotMatrix = Double3x3.FromQuaternion(rotation);
        C0 = new Double4(rotMatrix.C0, 0.0);
        C1 = new Double4(rotMatrix.C1, 0.0);
        C2 = new Double4(rotMatrix.C2, 0.0);
        C3 = new Double4(translation, 1.0);
    }

    #endregion


    #region Public Methods

    public Double4 GetRow0() => new Double4(C0.X, C1.X, C2.X, C3.X);
    public void SetRow0(Double4 value)
    {
        C0.X = value.X;
        C1.X = value.Y;
        C2.X = value.Z;
        C3.X = value.W;
    }

    public Double4 GetRow1() => new Double4(C0.Y, C1.Y, C2.Y, C3.Y);
    public void SetRow1(Double4 value)
    {
        C0.Y = value.X;
        C1.Y = value.Y;
        C2.Y = value.Z;
        C3.Y = value.W;
    }

    public Double4 GetRow2() => new Double4(C0.Z, C1.Z, C2.Z, C3.Z);
    public void SetRow2(Double4 value)
    {
        C0.Z = value.X;
        C1.Z = value.Y;
        C2.Z = value.Z;
        C3.Z = value.W;
    }

    public Double4 GetRow3() => new Double4(C0.W, C1.W, C2.W, C3.W);
    public void SetRow3(Double4 value)
    {
        C0.W = value.X;
        C1.W = value.Y;
        C2.W = value.Z;
        C3.W = value.W;
    }

    /// <summary>Calculates the inverse of this matrix.</summary>
    /// <returns>The inverted matrix, or a matrix filled with NaN if inversion fails.</returns>
    public Double4x4 Invert()
    {
        Invert(this, out Double4x4 result);
        return result;
    }

    #endregion


    #region Static Methods

    /// <summary>Returns a Double4x4 matrix representing a rotation around an axis by an angle.</summary>
    public static Double4x4 FromAxisAngle(Double3 axis, double angle)
    {
        Double3x3 rot3x3 = Double3x3.FromAxisAngle(axis, angle);
        return new Double4x4(rot3x3, Double3.Zero);
    }

    /// <summary>Returns a Double4x4 matrix that rotates around the X-axis.</summary>
    public static Double4x4 RotateX(double angle)
    {
        Double3x3 rot3x3 = Double3x3.RotateX(angle);
        return new Double4x4(rot3x3, Double3.Zero);
    }

    /// <summary>Returns a Double4x4 matrix that rotates around the Y-axis.</summary>
    public static Double4x4 RotateY(double angle)
    {
        Double3x3 rot3x3 = Double3x3.RotateY(angle);
        return new Double4x4(rot3x3, Double3.Zero);
    }

    /// <summary>Returns a Double4x4 matrix that rotates around the Z-axis.</summary>
    public static Double4x4 RotateZ(double angle)
    {
        Double3x3 rot3x3 = Double3x3.RotateZ(angle);
        return new Double4x4(rot3x3, Double3.Zero);
    }

    /// <summary>Returns a Double4x4 uniform scale matrix.</summary>
    public static Double4x4 CreateScale(double s)
    {
        return new Double4x4(
            s, 0.0, 0.0, 0.0,
            0.0, s, 0.0, 0.0,
            0.0, 0.0, s, 0.0,
            0.0, 0.0, 0.0, 1.0
        );
    }

    /// <summary>Returns a Double4x4 non-uniform scale matrix.</summary>
    public static Double4x4 CreateScale(double x, double y, double z)
    {
        return new Double4x4(
            x, 0.0, 0.0, 0.0,
            0.0, y, 0.0, 0.0,
            0.0, 0.0, z, 0.0,
            0.0, 0.0, 0.0, 1.0
        );
    }

    /// <summary>Returns a Double4x4 non-uniform scale matrix.</summary>
    public static Double4x4 CreateScale(Double3 scales)
    {
        return CreateScale(scales.X, scales.Y, scales.Z);
    }

    /// <summary>Returns a Double4x4 translation matrix.</summary>
    public static Double4x4 CreateTranslation(Double3 vector)
    {
        return new Double4x4(
            1.0, 0.0, 0.0, vector.X,
            0.0, 1.0, 0.0, vector.Y,
            0.0, 0.0, 1.0, vector.Z,
            0.0, 0.0, 0.0, 1.0
        );
    }

    /// <summary>
    /// Creates a translation, rotation, and scale (TRS) matrix.
    /// Operations are applied in order: scale, then rotate, then translate.
    /// </summary>
    public static Double4x4 CreateTRS(Double3 translation, Quaternion rotation, Double3 scale)
    {
        var S = Double4x4.CreateScale(scale);
        var R = Double4x4.CreateFromQuaternion(rotation);
        var T = Double4x4.CreateTranslation(translation);

        // Column-vector convention: apply S, then R, then T
        return T * (R * S); // Maths.Mul(T, Maths.Mul(R, S))
    }

    /// <summary>
    /// Creates a rotation matrix from the given Quaternion rotation value.
    /// </summary>
    /// <param name="quaternion">The source Quaternion.</param>
    /// <returns>The rotation matrix.</returns>
    public static Double4x4 CreateFromQuaternion(Quaternion quaternion)
    {
        Double4x4 result = default;

        double xx = quaternion.X * quaternion.X;
        double yy = quaternion.Y * quaternion.Y;
        double zz = quaternion.Z * quaternion.Z;

        double xy = quaternion.X * quaternion.Y;
        double wz = quaternion.Z * quaternion.W;
        double xz = quaternion.Z * quaternion.X;
        double wy = quaternion.Y * quaternion.W;
        double yz = quaternion.Y * quaternion.Z;
        double wx = quaternion.X * quaternion.W;

        result.C0.X = 1.0 - 2.0 * (yy + zz);
        result.C0.Y = 2.0 * (xy + wz);
        result.C0.Z = 2.0 * (xz - wy);
        result.C0.W = 0.0;
        result.C1.X = 2.0 * (xy - wz);
        result.C1.Y = 1.0 - 2.0 * (zz + xx);
        result.C1.Z = 2.0 * (yz + wx);
        result.C1.W = 0.0;
        result.C2.X = 2.0 * (xz + wy);
        result.C2.Y = 2.0 * (yz - wx);
        result.C2.Z = 1.0 - 2.0 * (yy + xx);
        result.C2.W = 0.0;

        result.C3 = new Double4(0.0, 0.0, 0.0, 1.0);

        return result;
    }


    /// <summary> Creates a Left-Handed view matrix from an eye position, a forward direction, and an up vector. </summary>
    public static Double4x4 CreateLookTo(Double3 eyePosition, Double3 forwardVector, Double3 upVector)
    {
        Double3 f = Double3.Normalize(forwardVector);                 // camera forward
        Double3 s = Double3.Normalize(Double3.Cross(upVector, f));      // right  = up × f
        Double3 u = Double3.Cross(f, s);                              // up     = f × s

        Double4x4 m = Double4x4.Identity;

        m.C0 = new Double4(s.X, u.X, f.X, 0.0);
        m.C1 = new Double4(s.Y, u.Y, f.Y, 0.0);
        m.C2 = new Double4(s.Z, u.Z, f.Z, 0.0);

        m.C3.X = -Double3.Dot(s, eyePosition);
        m.C3.Y = -Double3.Dot(u, eyePosition);
        m.C3.Z = -Double3.Dot(f, eyePosition);
        m.C3.W = 1.0;

        return m;
    }

    /// <summary>Creates a Left-Handed view matrix.</summary>
    public static Double4x4 CreateLookAt(Double3 eyePosition, Double3 targetPosition, Double3 upVector)
    {
        Double3 f = Double3.Normalize(targetPosition - eyePosition);  // camera forward
        Double3 s = Double3.Normalize(Double3.Cross(upVector, f));      // right  = up × f
        Double3 u = Double3.Cross(f, s);                              // up     = f × s

        Double4x4 m = Double4x4.Identity;

        m.C0 = new Double4(s.X, u.X, f.X, 0.0);
        m.C1 = new Double4(s.Y, u.Y, f.Y, 0.0);
        m.C2 = new Double4(s.Z, u.Z, f.Z, 0.0);

        m.C3.X = -Double3.Dot(s, eyePosition);
        m.C3.Y = -Double3.Dot(u, eyePosition);
        m.C3.Z = -Double3.Dot(f, eyePosition);
        m.C3.W = 1.0;

        return m;
    }


    /// <summary>Creates a Left-Handed orthographic projection matrix (Depth [0,1]).</summary>
    public static Double4x4 CreateOrtho(double width, double height, double nearPlane, double farPlane)
    {
        // This implementation is based on the DirectX Math Library XMMatrixOrthographicLH method
        // https://github.com/microsoft/DirectXMath/blob/master/Inc/DirectXMathMatrix.inl

        double range = 1.0 / (farPlane - nearPlane);

        Double4x4 result = default;

        result.C0.X = 2.0 / width;
        result.C0.Y = result.C0.Z = result.C0.W = 0.0;

        result.C1.Y = 2.0 / height;
        result.C1.X = result.C1.Z = result.C1.W = 0.0;

        result.C2.Z = range;
        result.C2.X = result.C2.Y = result.C2.W = 0.0;

        result.C3.X = result.C3.Y = 0.0;
        result.C3.Z = -range * nearPlane;
        result.C3.W = 1;

        return result;
    }

    /// <summary>Creates a Left-Handed orthographic projection matrix (Depth [0,1]).</summary>
    public static Double4x4 CreateOrthoOffCenter(double left, double right, double bottom, double top, double nearPlane, double farPlane)
    {
        // This implementation is based on the DirectX Math Library XMMatrixOrthographicOffCenterLH method
        // https://github.com/microsoft/DirectXMath/blob/master/Inc/DirectXMathMatrix.inl

        double reciprocalWidth = 1.0 / (right - left);
        double reciprocalHeight = 1.0 / (top - bottom);
        double range = 1.0 / (farPlane - nearPlane);

        Double4x4 result = default;

        result.C0 = new Double4(reciprocalWidth + reciprocalWidth, 0, 0, 0);
        result.C1 = new Double4(0, reciprocalHeight + reciprocalHeight, 0, 0);
        result.C2 = new Double4(0, 0, range, 0);
        result.C3 = new Double4(
            -(left + right) * reciprocalWidth,
            -(top + bottom) * reciprocalHeight,
            -range * nearPlane,
            1
        );

        return result;
    }

    /// <summary>Creates a Left-Handed perspective projection matrix (Depth [0,1]).</summary>
    public static Double4x4 CreatePerspectiveFov(double verticalFovRadians, double aspectRatio, double nearPlane, double farPlane)
    {
        // This implementation is based on the DirectX Math Library XMMatrixPerspectiveLH method
        // https://github.com/microsoft/DirectXMath/blob/master/Inc/DirectXMathMatrix.inl

        if (verticalFovRadians <= 0f) throw new ArgumentOutOfRangeException(nameof(verticalFovRadians), "Must be greater than zero.");
        if (verticalFovRadians >= Maths.PI) throw new ArgumentOutOfRangeException(nameof(verticalFovRadians), "Must be less than Pi.");

        if (nearPlane <= 0f) throw new ArgumentOutOfRangeException(nameof(nearPlane), "Must be greater than zero.");
        if (farPlane <= 0f) throw new ArgumentOutOfRangeException(nameof(farPlane), "Must be greater than zero.");
        if (nearPlane >= farPlane) throw new ArgumentOutOfRangeException(nameof(nearPlane), "Must be less than farPlane.");

        double height = 1.0 / Maths.Tan(verticalFovRadians * 0.5);
        double width = height / aspectRatio;
        double range = double.IsPositiveInfinity(farPlane) ? 1.0 : farPlane / (farPlane - nearPlane);

        Double4x4 result = default;

        result.C0 = new Double4(width, 0, 0, 0);
        result.C1 = new Double4(0, height, 0, 0);
        result.C2 = new Double4(0, 0, range, 1.0f);
        result.C3 = new Double4(0, 0, -range * nearPlane, 0);

        return result;
    }

    /// <summary>Returns the transpose of a Double4x4 matrix.</summary>
    /// <param name="m">The matrix to transpose.</param>
    /// <returns>The transposed matrix (Double4x4).</returns>
    public static Double4x4 Transpose(Double4x4 m) => new Double4x4(
            new Double4(m.C0.X, m.C1.X, m.C2.X, m.C3.X),
            new Double4(m.C0.Y, m.C1.Y, m.C2.Y, m.C3.Y),
            new Double4(m.C0.Z, m.C1.Z, m.C2.Z, m.C3.Z),
            new Double4(m.C0.W, m.C1.W, m.C2.W, m.C3.W)
        );

    /// <summary>Transforms a 4D point using a 4x4 matrix (direct multiplication).</summary>
    /// <param name="point">The 4D point to transform.</param>
    /// <param name="matrix">The 4x4 transformation matrix.</param>
    /// <returns>The transformed 4D point.</returns>
    public static Double4 TransformPoint(Double4 point, Double4x4 matrix) => matrix * point;

    /// <summary>Transforms a 3D point using a 4x4 matrix (treating point as homogeneous with w=1).</summary>
    /// <param name="point">The 3D point to transform.</param>
    /// <param name="matrix">The 4x4 transformation matrix.</param>
    /// <returns>The transformed 3D point with perspective divide applied.</returns>
    public static Double3 TransformPoint(Double3 point, Double4x4 matrix)
    {
        // Treat point as homogeneous coordinates (x, y, z, 1)
        Double4 homogeneous = new Double4(point.X, point.Y, point.Z, 1.0);
        Double4 transformed = matrix * homogeneous;

        // Perform perspective divide
        if (Maths.Abs(transformed.W) > double.Epsilon)
            return new Double3(transformed.X / transformed.W, transformed.Y / transformed.W, transformed.Z / transformed.W);
        else
            return new Double3(transformed.X, transformed.Y, transformed.Z);
    }

    /// <summary>Transforms a 3D normal vector using the upper-left 3x3 portion of a 4x4 matrix.</summary>
    /// <param name="normal">The 3D normal vector to transform.</param>
    /// <param name="matrix">The 4x4 transformation matrix.</param>
    /// <returns>The transformed and normalized normal vector.</returns>
    public static Double3 TransformNormal(Double3 normal, Double4x4 matrix)
    {
        // Extract the upper-left 3x3 portion for rotation/scale
        Double3x3 upperLeft = new Double3x3(matrix);
        return Double3x3.TransformNormal(normal, upperLeft);
    }


    /// <summary>Attempts to calculate the inverse of the given matrix. If successful, result will contain the inverted matrix.</summary>
    /// <param name="matrix">The source matrix to invert.</param>
    /// <param name="result">If successful, contains the inverted matrix.</param>
    /// <returns>True if the source matrix could be inverted; False otherwise.</returns>
    public static bool Invert(Double4x4 matrix, out Double4x4 result)
    {
        double a = matrix.C0.X; double b = matrix.C1.X; double c = matrix.C2.X; double d = matrix.C3.X;
        double e = matrix.C0.Y; double f = matrix.C1.Y; double g = matrix.C2.Y; double h = matrix.C3.Y;
        double i = matrix.C0.Z; double j = matrix.C1.Z; double k = matrix.C2.Z; double l = matrix.C3.Z;
        double m = matrix.C0.W; double n = matrix.C1.W; double o = matrix.C2.W; double p = matrix.C3.W;

        double kp_lo = k * p - l * o;
        double jp_ln = j * p - l * n;
        double jo_kn = j * o - k * n;
        double ip_lm = i * p - l * m;
        double io_km = i * o - k * m;
        double in_jm = i * n - j * m;

        double a11 = +(f * kp_lo - g * jp_ln + h * jo_kn);
        double a12 = -(e * kp_lo - g * ip_lm + h * io_km);
        double a13 = +(e * jp_ln - f * ip_lm + h * in_jm);
        double a14 = -(e * jo_kn - f * io_km + g * in_jm);

        double det = a * a11 + b * a12 + c * a13 + d * a14;

        if (Math.Abs(det) < double.Epsilon)
        {
            result = new Double4x4(
                new Double4(double.NaN, double.NaN, double.NaN, double.NaN),
                new Double4(double.NaN, double.NaN, double.NaN, double.NaN),
                new Double4(double.NaN, double.NaN, double.NaN, double.NaN),
                new Double4(double.NaN, double.NaN, double.NaN, double.NaN)
            );
            return false;
        }

        double invDet = 1.0 / det;

        double gp_ho = g * p - h * o;
        double fp_hn = f * p - h * n;
        double fo_gn = f * o - g * n;
        double ep_hm = e * p - h * m;
        double eo_gm = e * o - g * m;
        double en_fm = e * n - f * m;

        double gl_hk = g * l - h * k;
        double fl_hj = f * l - h * j;
        double fk_gj = f * k - g * j;
        double el_hi = e * l - h * i;
        double ek_gi = e * k - g * i;
        double ej_fi = e * j - f * i;

        result = new Double4x4(
            new Double4(
                a11 * invDet,
                a12 * invDet,
                a13 * invDet,
                a14 * invDet
            ),
            new Double4(
                -(b * kp_lo - c * jp_ln + d * jo_kn) * invDet,
                +(a * kp_lo - c * ip_lm + d * io_km) * invDet,
                -(a * jp_ln - b * ip_lm + d * in_jm) * invDet,
                +(a * jo_kn - b * io_km + c * in_jm) * invDet
            ),
            new Double4(
                +(b * gp_ho - c * fp_hn + d * fo_gn) * invDet,
                -(a * gp_ho - c * ep_hm + d * eo_gm) * invDet,
                +(a * fp_hn - b * ep_hm + d * en_fm) * invDet,
                -(a * fo_gn - b * eo_gm + c * en_fm) * invDet
            ),
            new Double4(
                -(b * gl_hk - c * fl_hj + d * fk_gj) * invDet,
                +(a * gl_hk - c * el_hi + d * ek_gi) * invDet,
                -(a * fl_hj - b * el_hi + d * ej_fi) * invDet,
                +(a * fk_gj - b * ek_gi + c * ej_fi) * invDet
            )
        );
        return true;
    }

    #endregion


    #region Operators

    /// <summary>
    /// Returns the result of a matrix-matrix multiplication.
    /// </summary>
    /// <returns>Order matters, so the result of A * B is that B is applied first, then A.</returns>
    public static Double4x4 operator *(Double4x4 a, Double4x4 b) => new Double4x4(
            a.C0 * b.C0.X + a.C1 * b.C0.Y + a.C2 * b.C0.Z + a.C3 * b.C0.W,
            a.C0 * b.C1.X + a.C1 * b.C1.Y + a.C2 * b.C1.Z + a.C3 * b.C1.W,
            a.C0 * b.C2.X + a.C1 * b.C2.Y + a.C2 * b.C2.Z + a.C3 * b.C2.W,
            a.C0 * b.C3.X + a.C1 * b.C3.Y + a.C2 * b.C3.Z + a.C3 * b.C3.W
        );

    /// <summary>Returns the result of a matrix-vector multiplication.</summary>
    /// <param name="m">The matrix.</param>
    /// <param name="v">The vector.</param>
    /// <returns>The result of m * v.</returns>
    public static Double4 operator *(Double4x4 m, Double4 v) => m.C0 * v.X +
            m.C1 * v.Y +
            m.C2 * v.Z +
            m.C3 * v.W;


    /// <summary>Calculates the determinant of a Double4x4 matrix.</summary>
    /// <param name="m">The matrix to calculate the determinant of.</param>
    /// <returns>The determinant of the matrix.</returns>
    public static double Determinant(Double4x4 m)
    {
        // Components are laid out in column-major order, but the formula is often shown in row-major.
        // We'll use component names a,b,c... for clarity, mapping from the column vectors.
        double a = m.C0.X, b = m.C1.X, c = m.C2.X, d = m.C3.X;
        double e = m.C0.Y, f = m.C1.Y, g = m.C2.Y, h = m.C3.Y;
        double i = m.C0.Z, j = m.C1.Z, k = m.C2.Z, l = m.C3.Z;
        double mm = m.C0.W, n = m.C1.W, o = m.C2.W, p = m.C3.W;

        // Pre-calculate 2x2 determinants for cofactors
        double kp_lo = k * p - l * o;
        double jp_ln = j * p - l * n;
        double jo_kn = j * o - k * n;
        double ip_lm = i * p - l * mm;
        double io_km = i * o - k * mm;
        double in_jm = i * n - j * mm;

        // Cofactor expansion across the first row
        return a * (f * kp_lo - g * jp_ln + h * jo_kn) -
               b * (e * kp_lo - g * ip_lm + h * io_km) +
               c * (e * jp_ln - f * ip_lm + h * in_jm) -
               d * (e * jo_kn - f * io_km + g * in_jm);
    }

    #endregion


    #region Casting

    public static explicit operator Double4x4(Float4x4 m)
    {
        return new Double4x4((Double4)m.C0, (Double4)m.C1, (Double4)m.C2, (Double4)m.C3);
    }

    #endregion


    #region Equals and GetHashCode
    public static bool operator ==(Double4x4 lhs, Double4x4 rhs) => lhs.C0 == rhs.C0 && lhs.C1 == rhs.C1 && lhs.C2 == rhs.C2 && lhs.C3 == rhs.C3;
    public static bool operator !=(Double4x4 lhs, Double4x4 rhs) => !(lhs == rhs);
    public bool Equals(Double4x4 rhs) => this.C0.Equals(rhs.C0) && this.C1.Equals(rhs.C1) && this.C2.Equals(rhs.C2) && this.C3.Equals(rhs.C3);
    public override bool Equals(object? o) => o is Double4x4 converted && Equals(converted);
    public override int GetHashCode()
    {
        unchecked // Overflow is fine, just wrap
        {
            int hash = 17;
            hash = hash * 23 + C0.GetHashCode();
            hash = hash * 23 + C1.GetHashCode();
            hash = hash * 23 + C2.GetHashCode();
            hash = hash * 23 + C3.GetHashCode();
            return hash;
        }
    }
    #endregion


    /// <summary>Returns an array of components.</summary>
    public double[] ToArray()
    {
        double[] array = new double[16];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
                array[i * 4 + j] = this[i, j];
        return array;
    }

    public override string ToString() => ToString(null, CultureInfo.CurrentCulture);
    public string ToString(string? format) => ToString(format, CultureInfo.CurrentCulture);
    public string ToString(string? format, IFormatProvider? formatProvider)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("Double4x4(");
        sb.Append(this.C0.X.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C1.X.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C2.X.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C3.X.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append("  ");
        sb.Append(this.C0.Y.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C1.Y.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C2.Y.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C3.Y.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append("  ");
        sb.Append(this.C0.Z.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C1.Z.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C2.Z.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C3.Z.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append("  ");
        sb.Append(this.C0.W.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C1.W.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C2.W.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C3.W.ToString(format, formatProvider));
        sb.Append(')');
        return sb.ToString();
    }

}
