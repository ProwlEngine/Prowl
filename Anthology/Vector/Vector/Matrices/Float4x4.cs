// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Prowl.Vector;

/// <summary>A 4x4 matrix of floats.</summary>
[System.Serializable]
public partial struct Float4x4 : System.IEquatable<Float4x4>, IFormattable
{
    /// <summary>Float4x4 identity transform.</summary>
    public static readonly Float4x4 Identity = new Float4x4(new Float4(1f, 0f, 0f, 0f), new Float4(0f, 1f, 0f, 0f), new Float4(0f, 0f, 1f, 0f), new Float4(0f, 0f, 0f, 1f));
    /// <summary>Float4x4 zero value.</summary>
    public static readonly Float4x4 Zero = new Float4x4(Float4.Zero, Float4.Zero, Float4.Zero, Float4.Zero);


    /// <summary>Column 0 of the matrix.</summary>
    public Float4 C0;
    /// <summary>Column 1 of the matrix.</summary>
    public Float4 C1;
    /// <summary>Column 2 of the matrix.</summary>
    public Float4 C2;
    /// <summary>Column 3 of the matrix.</summary>
    public Float4 C3;



    #region Properties
    /// <summary>Gets or sets the translation component of the matrix.</summary>
    public Float4 Translation
    {
        get => C3;
        set => C3 = value;
    }

    /// <summary>Returns a reference to the Float4 (column) at a specified index.</summary>
    public unsafe ref Float4 this[int index]
    {
        get
        {
            if ((uint)index >= 4)
                throw new System.ArgumentOutOfRangeException(nameof(index), $"Column index must be between 0 and 3, but was {index}.");

            fixed (Float4* pC0 = &this.C0)
            {
                return ref pC0[index];
            }
        }
    }

    /// <summary>Returns the element at row and column indices.</summary>
    public float this[int row, int column]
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
            Float4 temp = this[column];
            temp[row] = value;
            this[column] = temp;
        }
    }

    #endregion


    #region Constructors
    public Float4x4(Float4 col0, Float4 col1, Float4 col2, Float4 col3)
    {
        this.C0 = col0;
        this.C1 = col1;
        this.C2 = col2;
        this.C3 = col3;
    }

    public Float4x4(float m00, float m01, float m02, float m03, float m10, float m11, float m12, float m13, float m20, float m21, float m22, float m23, float m30, float m31, float m32, float m33)
    {
        this.C0 = new Float4(m00, m10, m20, m30);
        this.C1 = new Float4(m01, m11, m21, m31);
        this.C2 = new Float4(m02, m12, m22, m32);
        this.C3 = new Float4(m03, m13, m23, m33);
    }

    public Float4x4(float v)
    {
        this.C0 = new Float4(v);
        this.C1 = new Float4(v);
        this.C2 = new Float4(v);
        this.C3 = new Float4(v);
    }

    public Float4x4(Double4x4 m)
    {
        this.C0 = new Float4(m.C0);
        this.C1 = new Float4(m.C1);
        this.C2 = new Float4(m.C2);
        this.C3 = new Float4(m.C3);
    }

    /// <summary>Constructs a Float4x4 from a Float3x3 rotation matrix and a Float3 translation vector.</summary>
    public Float4x4(Float3x3 rotation, Float3 translation)
    {
        C0 = new Float4(rotation.C0, 0.0f);
        C1 = new Float4(rotation.C1, 0.0f);
        C2 = new Float4(rotation.C2, 0.0f);
        C3 = new Float4(translation, 1.0f);
    }

    /// <summary>Constructs a Float4x4 from a Quaternion rotation and a Float3 translation vector.</summary>
    public Float4x4(Quaternion rotation, Float3 translation)
    {
        Float3x3 rotMatrix = Float3x3.FromQuaternion(rotation);
        C0 = new Float4(rotMatrix.C0, 0.0f);
        C1 = new Float4(rotMatrix.C1, 0.0f);
        C2 = new Float4(rotMatrix.C2, 0.0f);
        C3 = new Float4(translation, 1.0f);
    }

    #endregion


    #region Public Methods

    public Float4 GetRow0() => new Float4(C0.X, C1.X, C2.X, C3.X);
    public void SetRow0(Float4 value)
    {
        C0.X = value.X;
        C1.X = value.Y;
        C2.X = value.Z;
        C3.X = value.W;
    }

    public Float4 GetRow1() => new Float4(C0.Y, C1.Y, C2.Y, C3.Y);
    public void SetRow1(Float4 value)
    {
        C0.Y = value.X;
        C1.Y = value.Y;
        C2.Y = value.Z;
        C3.Y = value.W;
    }

    public Float4 GetRow2() => new Float4(C0.Z, C1.Z, C2.Z, C3.Z);
    public void SetRow2(Float4 value)
    {
        C0.Z = value.X;
        C1.Z = value.Y;
        C2.Z = value.Z;
        C3.Z = value.W;
    }

    public Float4 GetRow3() => new Float4(C0.W, C1.W, C2.W, C3.W);
    public void SetRow3(Float4 value)
    {
        C0.W = value.X;
        C1.W = value.Y;
        C2.W = value.Z;
        C3.W = value.W;
    }

    /// <summary>Calculates the inverse of this matrix.</summary>
    /// <returns>The inverted matrix, or a matrix filled with NaN if inversion fails.</returns>
    public Float4x4 Invert()
    {
        Invert(this, out Float4x4 result);
        return result;
    }

    #endregion


    #region Static Methods

    /// <summary>Returns a Float4x4 matrix representing a rotation around an axis by an angle.</summary>
    public static Float4x4 FromAxisAngle(Float3 axis, float angle)
    {
        Float3x3 rot3x3 = Float3x3.FromAxisAngle(axis, angle);
        return new Float4x4(rot3x3, Float3.Zero);
    }

    /// <summary>Returns a Float4x4 matrix that rotates around the X-axis.</summary>
    public static Float4x4 RotateX(float angle)
    {
        Float3x3 rot3x3 = Float3x3.RotateX(angle);
        return new Float4x4(rot3x3, Float3.Zero);
    }

    /// <summary>Returns a Float4x4 matrix that rotates around the Y-axis.</summary>
    public static Float4x4 RotateY(float angle)
    {
        Float3x3 rot3x3 = Float3x3.RotateY(angle);
        return new Float4x4(rot3x3, Float3.Zero);
    }

    /// <summary>Returns a Float4x4 matrix that rotates around the Z-axis.</summary>
    public static Float4x4 RotateZ(float angle)
    {
        Float3x3 rot3x3 = Float3x3.RotateZ(angle);
        return new Float4x4(rot3x3, Float3.Zero);
    }

    /// <summary>Returns a Float4x4 uniform scale matrix.</summary>
    public static Float4x4 CreateScale(float s)
    {
        return new Float4x4(
            s, 0.0f, 0.0f, 0.0f,
            0.0f, s, 0.0f, 0.0f,
            0.0f, 0.0f, s, 0.0f,
            0.0f, 0.0f, 0.0f, 1.0f
        );
    }

    /// <summary>Returns a Float4x4 non-uniform scale matrix.</summary>
    public static Float4x4 CreateScale(float x, float y, float z)
    {
        return new Float4x4(
            x, 0.0f, 0.0f, 0.0f,
            0.0f, y, 0.0f, 0.0f,
            0.0f, 0.0f, z, 0.0f,
            0.0f, 0.0f, 0.0f, 1.0f
        );
    }

    /// <summary>Returns a Float4x4 non-uniform scale matrix.</summary>
    public static Float4x4 CreateScale(Float3 scales)
    {
        return CreateScale(scales.X, scales.Y, scales.Z);
    }

    /// <summary>Returns a Float4x4 translation matrix.</summary>
    public static Float4x4 CreateTranslation(Float3 vector)
    {
        return new Float4x4(
            1.0f, 0.0f, 0.0f, vector.X,
            0.0f, 1.0f, 0.0f, vector.Y,
            0.0f, 0.0f, 1.0f, vector.Z,
            0.0f, 0.0f, 0.0f, 1.0f
        );
    }

    /// <summary>
    /// Creates a translation, rotation, and scale (TRS) matrix.
    /// Operations are applied in order: scale, then rotate, then translate.
    /// </summary>
    public static Float4x4 CreateTRS(Float3 translation, Quaternion rotation, Float3 scale)
    {
        var s = Float4x4.CreateScale(scale);
        var r = Float4x4.CreateFromQuaternion(rotation);
        var t = Float4x4.CreateTranslation(translation);

        // Column-vector convention: apply S, then R, then T
        return t * (r * s); // Maths.Mul(T, Maths.Mul(R, S))
    }

    /// <summary>
    /// Splits a matrix made by <see cref="CreateTRS"/> back into its translation, rotation and scale. A matrix that
    /// mirrors gets a negative X scale. Shear, which no TRS can hold, is lost.
    /// </summary>
    public void Decompose(out Float3 translation, out Quaternion rotation, out Float3 scale)
    {
        translation = C3.XYZ;
        scale = new Float3(Float3.Length(C0.XYZ), Float3.Length(C1.XYZ), Float3.Length(C2.XYZ));
        if (Determinant(this) < 0f) scale.X = -scale.X;
        Float3 x = scale.X != 0f ? C0.XYZ / scale.X : Float3.UnitX;
        Float3 y = scale.Y != 0f ? C1.XYZ / scale.Y : Float3.UnitY;
        Float3 z = scale.Z != 0f ? C2.XYZ / scale.Z : Float3.UnitZ;
        rotation = scale.X != 0f && scale.Y != 0f && scale.Z != 0f ? Quaternion.Normalize(Quaternion.FromMatrix(new Float3x3(x, y, z))) : FlattenedRotation(x, y, z, scale);
    }

    /// <summary>The rotation with the axes that have a scale, as one of zero leaves nothing of its axis in the matrix.</summary>
    private static Quaternion FlattenedRotation(Float3 x, Float3 y, Float3 z, Float3 scale)
    {
        int flat = (scale.X == 0f ? 1 : 0) + (scale.Y == 0f ? 1 : 0) + (scale.Z == 0f ? 1 : 0);
        if (flat > 1)
            return scale.X != 0f ? Quaternion.FromToRotation(Float3.UnitX, x) : scale.Y != 0f ? Quaternion.FromToRotation(Float3.UnitY, y) : Quaternion.FromToRotation(Float3.UnitZ, z);

        // The one missing is square to the other two
        if (scale.X == 0f) x = Float3.Cross(y, z);
        else if (scale.Y == 0f) y = Float3.Cross(z, x);
        else z = Float3.Cross(x, y);
        return Quaternion.Normalize(Quaternion.FromMatrix(new Float3x3(x, y, z)));
    }

    /// <summary>
    /// Creates a rotation matrix from the given Quaternion rotation value.
    /// </summary>
    /// <param name="quaternion">The source Quaternion.</param>
    /// <returns>The rotation matrix.</returns>
    public static Float4x4 CreateFromQuaternion(Quaternion quaternion)
    {
        Float4x4 result = default;

        float xx = (float)(quaternion.X * quaternion.X);
        float yy = (float)(quaternion.Y * quaternion.Y);
        float zz = (float)(quaternion.Z * quaternion.Z);

        float xy = (float)(quaternion.X * quaternion.Y);
        float wz = (float)(quaternion.Z * quaternion.W);
        float xz = (float)(quaternion.Z * quaternion.X);
        float wy = (float)(quaternion.Y * quaternion.W);
        float yz = (float)(quaternion.Y * quaternion.Z);
        float wx = (float)(quaternion.X * quaternion.W);

        result.C0.X = 1.0f - 2.0f * (yy + zz);
        result.C0.Y = 2.0f * (xy + wz);
        result.C0.Z = 2.0f * (xz - wy);
        result.C0.W = 0.0f;
        result.C1.X = 2.0f * (xy - wz);
        result.C1.Y = 1.0f - 2.0f * (zz + xx);
        result.C1.Z = 2.0f * (yz + wx);
        result.C1.W = 0.0f;
        result.C2.X = 2.0f * (xz + wy);
        result.C2.Y = 2.0f * (yz - wx);
        result.C2.Z = 1.0f - 2.0f * (yy + xx);
        result.C2.W = 0.0f;

        result.C3 = new Float4(0.0f, 0.0f, 0.0f, 1.0f);

        return result;
    }

    /// <summary> Creates a Left-Handed view matrix from an eye position, a forward direction, and an up vector. </summary>
    public static Float4x4 CreateLookTo(Float3 eyePosition, Float3 forwardVector, Float3 upVector)
    {
        // Simply call CreateLookAt using a target point one unit in the forward direction
        return CreateLookAt(eyePosition, eyePosition + forwardVector, upVector);
    }

    /// <summary>Creates a Left-Handed view matrix from an eye position, a forward direction, and an up vector.</summary>
    public static Float4x4 CreateLookAt(Float3 eyePosition, Float3 targetPosition, Float3 upVector)
    {
        // Calculate camera basis vectors
        Float3 f = Float3.Normalize(targetPosition - eyePosition); // camera forward (+Z in camera space)
        Float3 s = Float3.Normalize(Float3.Cross(upVector, f));     // right  = up × f
        Float3 u = Float3.Cross(f, s);                             // up     = f × s

        // A view matrix transforms from world space to camera space.
        // We need the inverse of the camera-to-world transform.
        // For an orthonormal rotation matrix, the inverse is the transpose.
        // The inverse translation is: -R^T * eyePosition

        Float4x4 m = Float4x4.Identity;

        // Put axes in ROWS (transpose of rotation)
        m[0, 0] = s.X; m[0, 1] = s.Y; m[0, 2] = s.Z;  // row 0 = right
        m[1, 0] = u.X; m[1, 1] = u.Y; m[1, 2] = u.Z;  // row 1 = up
        m[2, 0] = f.X; m[2, 1] = f.Y; m[2, 2] = f.Z;  // row 2 = forward

        // Translation: -R^T * eyePosition = -(dot products with eye position)
        m[0, 3] = -Float3.Dot(s, eyePosition);
        m[1, 3] = -Float3.Dot(u, eyePosition);
        m[2, 3] = -Float3.Dot(f, eyePosition);

        // m[3,*] already [0,0,0,1]
        return m;
    }


    /// <summary>Creates a Left-Handed orthographic projection matrix (Depth [0,1]).</summary>
    public static Float4x4 CreateOrtho(float width, float height, float nearPlane, float farPlane)
    {
        // This implementation is based on the DirectX Math Library XMMatrixOrthographicLH method
        // https://github.com/microsoft/DirectXMath/blob/master/Inc/DirectXMathMatrix.inl

        float range = 1.0f / (farPlane - nearPlane);

        Float4x4 result = default;

        result.C0.X = 2.0f / width;
        result.C0.Y = result.C0.Z = result.C0.W = 0.0f;

        result.C1.Y = 2.0f / height;
        result.C1.X = result.C1.Z = result.C1.W = 0.0f;

        result.C2.Z = range;
        result.C2.X = result.C2.Y = result.C2.W = 0.0f;

        result.C3.X = result.C3.Y = 0.0f;
        result.C3.Z = -range * nearPlane;
        result.C3.W = 1f;

        return result;
    }

    /// <summary>Creates a Left-Handed orthographic projection matrix (Depth [0,1]).</summary>
    public static Float4x4 CreateOrthoOffCenter(float left, float right, float bottom, float top, float nearPlane, float farPlane)
    {
        // This implementation is based on the DirectX Math Library XMMatrixOrthographicOffCenterLH method
        // https://github.com/microsoft/DirectXMath/blob/master/Inc/DirectXMathMatrix.inl

        float reciprocalWidth = 1.0f / (right - left);
        float reciprocalHeight = 1.0f / (top - bottom);
        float range = 1.0f / (farPlane - nearPlane);

        Float4x4 result = default;

        result.C0 = new Float4(reciprocalWidth + reciprocalWidth, 0, 0, 0);
        result.C1 = new Float4(0, reciprocalHeight + reciprocalHeight, 0, 0);
        result.C2 = new Float4(0, 0, range, 0);
        result.C3 = new Float4(
            -(left + right) * reciprocalWidth,
            -(top + bottom) * reciprocalHeight,
            -range * nearPlane,
            1
        );

        return result;
    }

    /// <summary>Creates a Left-Handed perspective projection matrix (Depth [0,1]).</summary>
    public static Float4x4 CreatePerspectiveFov(float verticalFovRadians, float aspectRatio, float nearPlane, float farPlane)
    {
        // This implementation is based on the DirectX Math Library XMMatrixPerspectiveLH method
        // https://github.com/microsoft/DirectXMath/blob/master/Inc/DirectXMathMatrix.inl

        if (verticalFovRadians <= 0f) throw new ArgumentOutOfRangeException(nameof(verticalFovRadians), "Must be greater than zero.");
        if (verticalFovRadians >= Maths.PI) throw new ArgumentOutOfRangeException(nameof(verticalFovRadians), "Must be less than Pi.");

        if (nearPlane <= 0f) throw new ArgumentOutOfRangeException(nameof(nearPlane), "Must be greater than zero.");
        if (farPlane <= 0f) throw new ArgumentOutOfRangeException(nameof(farPlane), "Must be greater than zero.");
        if (nearPlane >= farPlane) throw new ArgumentOutOfRangeException(nameof(nearPlane), "Must be less than farPlane.");

        float height = 1.0f / Maths.Tan(verticalFovRadians * 0.5f);
        float width = height / aspectRatio;
        float range = float.IsPositiveInfinity(farPlane) ? 1.0f : farPlane / (farPlane - nearPlane);

        Float4x4 result = default;

        result.C0 = new Float4(width, 0, 0, 0);
        result.C1 = new Float4(0, height, 0, 0);
        result.C2 = new Float4(0, 0, range, 1.0f);
        result.C3 = new Float4(0, 0, -range * nearPlane, 0);

        return result;
    }

    /// <summary>Returns the transpose of a Float4x4 matrix.</summary>
    /// <param name="m">The matrix to transpose.</param>
    /// <returns>The transposed matrix (Float4x4).</returns>
    public static Float4x4 Transpose(Float4x4 m) => new Float4x4(
            new Float4(m.C0.X, m.C1.X, m.C2.X, m.C3.X),
            new Float4(m.C0.Y, m.C1.Y, m.C2.Y, m.C3.Y),
            new Float4(m.C0.Z, m.C1.Z, m.C2.Z, m.C3.Z),
            new Float4(m.C0.W, m.C1.W, m.C2.W, m.C3.W)
        );

    /// <summary>Transforms a 3D point using a 4x4 matrix (treating point as homogeneous with w=1).</summary>
    /// <param name="point">The 3D point to transform.</param>
    /// <param name="matrix">The 4x4 transformation matrix.</param>
    /// <returns>The transformed 3D point with perspective divide applied.</returns>
    public static Float3 TransformPoint(Float3 point, Float4x4 matrix)
    {
        // Treat point as homogeneous coordinates (x, y, z, 1)
        Float4 homogeneous = new Float4(point.X, point.Y, point.Z, 1.0f);
        Float4 transformed = matrix * homogeneous;

        // Perform perspective divide
        if (Maths.Abs(transformed.W) > float.Epsilon)
            return new Float3(transformed.X / transformed.W, transformed.Y / transformed.W, transformed.Z / transformed.W);
        else
            return new Float3(transformed.X, transformed.Y, transformed.Z);
    }

    /// <summary>Transforms a 4D point using a 4x4 matrix (direct multiplication).</summary>
    /// <param name="point">The 4D point to transform.</param>
    /// <param name="matrix">The 4x4 transformation matrix.</param>
    /// <returns>The transformed 4D point.</returns>
    public static Float4 TransformPoint(Float4 point, Float4x4 matrix) => matrix * point;

    /// <summary>Transforms a 3D normal vector using the upper-left 3x3 portion of a 4x4 matrix.</summary>
    /// <param name="normal">The 3D normal vector to transform.</param>
    /// <param name="matrix">The 4x4 transformation matrix.</param>
    /// <returns>The transformed and normalized normal vector.</returns>
    public static Float3 TransformNormal(Float3 normal, Float4x4 matrix)
    {
        // Extract the upper-left 3x3 portion for rotation/scale
        Float3x3 upperLeft = new Float3x3(matrix);
        return Float3x3.TransformNormal(normal, upperLeft);
    }

    /// <summary>Attempts to calculate the inverse of the given matrix. If successful, result will contain the inverted matrix.</summary>
    /// <param name="matrix">The source matrix to invert.</param>
    /// <param name="result">If successful, contains the inverted matrix.</param>
    /// <returns>True if the source matrix could be inverted; False otherwise.</returns>
    public static bool Invert(Float4x4 matrix, out Float4x4 result)
    {
        float a = matrix.C0.X; float b = matrix.C1.X; float c = matrix.C2.X; float d = matrix.C3.X;
        float e = matrix.C0.Y; float f = matrix.C1.Y; float g = matrix.C2.Y; float h = matrix.C3.Y;
        float i = matrix.C0.Z; float j = matrix.C1.Z; float k = matrix.C2.Z; float l = matrix.C3.Z;
        float m = matrix.C0.W; float n = matrix.C1.W; float o = matrix.C2.W; float p = matrix.C3.W;

        float kp_lo = k * p - l * o;
        float jp_ln = j * p - l * n;
        float jo_kn = j * o - k * n;
        float ip_lm = i * p - l * m;
        float io_km = i * o - k * m;
        float in_jm = i * n - j * m;

        float a11 = +(f * kp_lo - g * jp_ln + h * jo_kn);
        float a12 = -(e * kp_lo - g * ip_lm + h * io_km);
        float a13 = +(e * jp_ln - f * ip_lm + h * in_jm);
        float a14 = -(e * jo_kn - f * io_km + g * in_jm);

        float det = a * a11 + b * a12 + c * a13 + d * a14;

        if (MathF.Abs(det) < float.Epsilon)
        {
            result = new Float4x4(
                new Float4(float.NaN, float.NaN, float.NaN, float.NaN),
                new Float4(float.NaN, float.NaN, float.NaN, float.NaN),
                new Float4(float.NaN, float.NaN, float.NaN, float.NaN),
                new Float4(float.NaN, float.NaN, float.NaN, float.NaN)
            );
            return false;
        }

        float invDet = 1f / det;

        float gp_ho = g * p - h * o;
        float fp_hn = f * p - h * n;
        float fo_gn = f * o - g * n;
        float ep_hm = e * p - h * m;
        float eo_gm = e * o - g * m;
        float en_fm = e * n - f * m;

        float gl_hk = g * l - h * k;
        float fl_hj = f * l - h * j;
        float fk_gj = f * k - g * j;
        float el_hi = e * l - h * i;
        float ek_gi = e * k - g * i;
        float ej_fi = e * j - f * i;

        result = new Float4x4(
            new Float4(
                a11 * invDet,
                a12 * invDet,
                a13 * invDet,
                a14 * invDet
            ),
            new Float4(
                -(b * kp_lo - c * jp_ln + d * jo_kn) * invDet,
                +(a * kp_lo - c * ip_lm + d * io_km) * invDet,
                -(a * jp_ln - b * ip_lm + d * in_jm) * invDet,
                +(a * jo_kn - b * io_km + c * in_jm) * invDet
            ),
            new Float4(
                +(b * gp_ho - c * fp_hn + d * fo_gn) * invDet,
                -(a * gp_ho - c * ep_hm + d * eo_gm) * invDet,
                +(a * fp_hn - b * ep_hm + d * en_fm) * invDet,
                -(a * fo_gn - b * eo_gm + c * en_fm) * invDet
            ),
            new Float4(
                -(b * gl_hk - c * fl_hj + d * fk_gj) * invDet,
                +(a * gl_hk - c * el_hi + d * ek_gi) * invDet,
                -(a * fl_hj - b * el_hi + d * ej_fi) * invDet,
                +(a * fk_gj - b * ek_gi + c * ej_fi) * invDet
            )
        );
        return true;
    }

    /// <summary>Calculates the determinant of a Float4x4 matrix.</summary>
    /// <param name="m">The matrix to calculate the determinant.</param>
    public static float Determinant(Float4x4 m)
    {
        // Components are laid out in column-major order, but the formula is often shown in row-major.
        // We'll use component names a,b,c... for clarity, mapping from the column vectors.
        float a = m.C0.X, b = m.C1.X, c = m.C2.X, d = m.C3.X;
        float e = m.C0.Y, f = m.C1.Y, g = m.C2.Y, h = m.C3.Y;
        float i = m.C0.Z, j = m.C1.Z, k = m.C2.Z, l = m.C3.Z;
        float mm = m.C0.W, n = m.C1.W, o = m.C2.W, p = m.C3.W;

        // Pre-calculate 2x2 determinants for cofactors
        float kp_lo = k * p - l * o;
        float jp_ln = j * p - l * n;
        float jo_kn = j * o - k * n;
        float ip_lm = i * p - l * mm;
        float io_km = i * o - k * mm;
        float in_jm = i * n - j * mm;

        // Cofactor expansion across the first row
        return a * (f * kp_lo - g * jp_ln + h * jo_kn) -
               b * (e * kp_lo - g * ip_lm + h * io_km) +
               c * (e * jp_ln - f * ip_lm + h * in_jm) -
               d * (e * jo_kn - f * io_km + g * in_jm);
    }

    #endregion


    #region Operators

    /// <summary>
    /// Returns the result of a matrix-matrix multiplication.
    /// </summary>
    /// <returns>Order matters, so the result of A * B is that B is applied first, then A.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Float4x4 operator *(Float4x4 a, Float4x4 b) => new Float4x4(
            a.C0 * b.C0.X + a.C1 * b.C0.Y + a.C2 * b.C0.Z + a.C3 * b.C0.W,
            a.C0 * b.C1.X + a.C1 * b.C1.Y + a.C2 * b.C1.Z + a.C3 * b.C1.W,
            a.C0 * b.C2.X + a.C1 * b.C2.Y + a.C2 * b.C2.Z + a.C3 * b.C2.W,
            a.C0 * b.C3.X + a.C1 * b.C3.Y + a.C2 * b.C3.Z + a.C3 * b.C3.W
        );

    /// <summary>Returns the result of a matrix-vector multiplication.</summary>
    /// <param name="m">The matrix.</param>
    /// <param name="v">The vector.</param>
    /// <returns>The result of m * v.</returns>
    public static Float4 operator *(Float4x4 m, Float4 v) => m.C0 * v.X +
            m.C1 * v.Y +
            m.C2 * v.Z +
            m.C3 * v.W;

    #endregion


    #region Casting

    // System.Numerics Casts
    public static implicit operator System.Numerics.Matrix4x4(Float4x4 m)
    {
        return new System.Numerics.Matrix4x4(
            m.C0.X, m.C1.X, m.C2.X, m.C3.X,
            m.C0.Y, m.C1.Y, m.C2.Y, m.C3.Y,
            m.C0.Z, m.C1.Z, m.C2.Z, m.C3.Z,
            m.C0.W, m.C1.W, m.C2.W, m.C3.W);
    }

    public static implicit operator Float4x4(System.Numerics.Matrix4x4 m)
    {
        return new Float4x4(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);
    }


    public static explicit operator Float4x4(Double4x4 m)
    {
        return new Float4x4((Float4)m.C0, (Float4)m.C1, (Float4)m.C2, (Float4)m.C3);
    }

    #endregion


    #region Equals and GetHashCode
    public static bool operator ==(Float4x4 lhs, Float4x4 rhs) => lhs.C0 == rhs.C0 && lhs.C1 == rhs.C1 && lhs.C2 == rhs.C2 && lhs.C3 == rhs.C3;
    public static bool operator !=(Float4x4 lhs, Float4x4 rhs) => !(lhs == rhs);
    public bool Equals(Float4x4 rhs) => this.C0.Equals(rhs.C0) && this.C1.Equals(rhs.C1) && this.C2.Equals(rhs.C2) && this.C3.Equals(rhs.C3);
    public override bool Equals(object? o) => o is Float4x4 converted && Equals(converted);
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

    public float[] ToArray()
    {
        float[] array = new float[16];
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
        sb.Append("Float4x4(");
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
