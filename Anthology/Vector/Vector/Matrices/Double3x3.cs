// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Globalization;
using System.Text;

namespace Prowl.Vector;

/// <summary>A 3x3 matrix of doubles.</summary>
[System.Serializable]
public partial struct Double3x3 : System.IEquatable<Double3x3>, IFormattable
{
    /// <summary>Double3x3 identity transform.</summary>
    public static readonly Double3x3 Identity = new Double3x3(new Double3(1.0, 0.0, 0.0), new Double3(0.0, 1.0, 0.0), new Double3(0.0, 0.0, 1.0));
    /// <summary>Double3x3 zero value.</summary>
    public static readonly Double3x3 Zero = new Double3x3(Double3.Zero, Double3.Zero, Double3.Zero);


    /// <summary>Column 0 of the matrix.</summary>
    public Double3 C0;
    /// <summary>Column 1 of the matrix.</summary>
    public Double3 C1;
    /// <summary>Column 2 of the matrix.</summary>
    public Double3 C2;


    #region Properties

    /// <summary>Gets or sets the translation component of the matrix.</summary>
    public Double3 Translation
    {
        get => C2;
        set => C2 = value;
    }


    /// <summary>Returns a reference to the Double3 (column) at a specified index.</summary>
    public unsafe ref Double3 this[int index]
    {
        get
        {
            if ((uint)index >= 3)
                throw new System.ArgumentOutOfRangeException(nameof(index), $"Column index must be between 0 and 2, but was {index}.");

            fixed (Double3* pC0 = &this.C0)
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
            if ((uint)column >= 3)
                throw new System.ArgumentOutOfRangeException(nameof(column));
            return this[column][row];
        }
        set
        {
            if ((uint)column >= 3)
                throw new System.ArgumentOutOfRangeException(nameof(column));
            Double3 temp = this[column];
            temp[row] = value;
            this[column] = temp;
        }
    }

    #endregion


    #region Constructors

    public Double3x3(Double3 col0, Double3 col1, Double3 col2)
    {
        this.C0 = col0;
        this.C1 = col1;
        this.C2 = col2;
    }

    public Double3x3(double m00, double m01, double m02, double m10, double m11, double m12, double m20, double m21, double m22)
    {
        this.C0 = new Double3(m00, m10, m20);
        this.C1 = new Double3(m01, m11, m21);
        this.C2 = new Double3(m02, m12, m22);
    }

    public Double3x3(double v)
    {
        this.C0 = new Double3(v);
        this.C1 = new Double3(v);
        this.C2 = new Double3(v);
    }

    public Double3x3(Float3x3 m)
    {
        this.C0 = new Double3(m.C0);
        this.C1 = new Double3(m.C1);
        this.C2 = new Double3(m.C2);
    }

    /// <summary>
    /// Constructs a Double3x3 from the upper left 3x3 of a Double4x4.
    /// </summary>
    /// <param name="d4x4">Double4x4 to extract a Double3x3 from.</param>
    public Double3x3(Double4x4 d4x4)
    {
        C0 = d4x4.C0.XYZ;
        C1 = d4x4.C1.XYZ;
        C2 = d4x4.C2.XYZ;
    }

    #endregion


    #region Public Methods

    public Double3 GetRow0() => new Double3(C0.X, C1.X, C2.X);
    public void SetRow0(Double3 value)
    {
        C0.X = value.X;
        C1.X = value.Y;
        C2.X = value.Z;
    }

    public Double3 GetRow1() => new Double3(C0.Y, C1.Y, C2.Y);
    public void SetRow1(Double3 value)
    {
        C0.Y = value.X;
        C1.Y = value.Y;
        C2.Y = value.Z;
    }

    public Double3 GetRow2() => new Double3(C0.Z, C1.Z, C2.Z);
    public void SetRow2(Double3 value)
    {
        C0.Z = value.X;
        C1.Z = value.Y;
        C2.Z = value.Z;
    }

    /// <summary>Calculates the inverse of this matrix.</summary>
    /// <returns>The inverted matrix, or a matrix filled with NaN if inversion fails.</returns>
    public Double3x3 Invert()
    {
        Invert(this, out Double3x3 result);
        return result;
    }

    #endregion


    #region Static Methods

    /// <summary>Constructs a Double3x3 matrix from a unit quaternion.</summary>
    /// <param name="q">The quaternion rotation.</param>
    public static Double3x3 FromQuaternion(Quaternion q)
    {
        // Standard formula
        double xx = q.X * q.X; double yy = q.Y * q.Y; double zz = q.Z * q.Z;
        double xy = q.X * q.Y; double xz = q.X * q.Z; double yz = q.Y * q.Z;
        double wx = q.W * q.X; double wy = q.W * q.Y; double wz = q.W * q.Z;

        double m00 = 1.0 - 2.0 * (yy + zz);
        double m01 = 2.0 * (xy - wz);
        double m02 = 2.0 * (xz + wy);

        double m10 = 2.0 * (xy + wz);
        double m11 = 1.0 - 2.0 * (xx + zz);
        double m12 = 2.0 * (yz - wx);

        double m20 = 2.0 * (xz - wy);
        double m21 = 2.0 * (yz + wx);
        double m22 = 1.0 - 2.0 * (xx + yy);

        return new Double3x3(m00, m01, m02, m10, m11, m12, m20, m21, m22);
    }

    /// <summary>
    /// Returns a Double3x3 matrix representing a rotation around a unit axis by an angle in radians.
    /// </summary>
    /// <param name="axis">The rotation axis (must be normalized).</param>
    /// <param name="angle">The angle of rotation in radians.</param>
    public static Double3x3 FromAxisAngle(Double3 axis, double angle)
    {
        double s = Math.Sin(angle);
        double c = Math.Cos(angle);

        double t = 1.0 - c;

        double x = axis.X;
        double y = axis.Y;
        double z = axis.Z;

        // Assumes axis is normalized
        double m00 = t * x * x + c;
        double m01 = t * x * y - s * z;
        double m02 = t * x * z + s * y;

        double m10 = t * x * y + s * z;
        double m11 = t * y * y + c;
        double m12 = t * y * z - s * x;

        double m20 = t * x * z - s * y;
        double m21 = t * y * z + s * x;
        double m22 = t * z * z + c;

        return new Double3x3(m00, m01, m02, m10, m11, m12, m20, m21, m22);
    }

    /// <summary>Returns a Double3x3 matrix that rotates around the X-axis.</summary>
    public static Double3x3 RotateX(double angle)
    {
        double s = Math.Sin(angle);
        double c = Math.Cos(angle);

        return new Double3x3(
            1.0, 0.0, 0.0,
            0.0, c, -s,
            0.0, s, c
        );
    }

    /// <summary>Returns a Double3x3 matrix that rotates around the Y-axis.</summary>
    public static Double3x3 RotateY(double angle)
    {
        double s = Math.Sin(angle);
        double c = Math.Cos(angle);

        return new Double3x3(
            c, 0.0, s,
            0.0, 1.0, 0.0,
           -s, 0.0, c
        );
    }

    /// <summary>Returns a Double3x3 matrix that rotates around the Z-axis.</summary>
    public static Double3x3 RotateZ(double angle)
    {
        double s = Math.Sin(angle);
        double c = Math.Cos(angle);

        return new Double3x3(
            c, -s, 0.0,
            s, c, 0.0,
            0.0, 0.0, 1.0
        );
    }

    /// <summary>Returns a Double3x3 matrix representing a uniform scaling.</summary>
    public static Double3x3 Scale(double s)
    {
        return new Double3x3(
            s, 0.0, 0.0,
            0.0, s, 0.0,
            0.0, 0.0, s
        );
    }

    /// <summary>Returns a Double3x3 matrix representing a non-uniform axis scaling.</summary>
    public static Double3x3 Scale(double x, double y, double z)
    {
        return new Double3x3(
            x, 0.0, 0.0,
            0.0, y, 0.0,
            0.0, 0.0, z
        );
    }

    /// <summary>Returns a Double3x3 matrix representing a non-uniform axis scaling.</summary>
    public static Double3x3 Scale(Double3 v)
    {
        return Scale(v.X, v.Y, v.Z);
    }

    /// <summary>Creates a 3x3 view rotation matrix. Assumes forward and up are normalized and not collinear.</summary>
    public static Double3x3 CreateLookRotation(Double3 forward, Double3 up)
    {
        if (Double3.LengthSquared(forward) < Maths.Epsilon || Double3.LengthSquared(up) < Maths.Epsilon)
            return Double3x3.Identity;

        Double3 zaxis = Double3.Normalize(forward);
        Double3 xaxis = Double3.Cross(up, zaxis);

        if (Double3.LengthSquared(xaxis) < Maths.Epsilon) // Collinear (degenerate)
        {
            return Double3x3.Identity;
        }
        else
        {
            xaxis = Double3.Normalize(xaxis);
        }

        Double3 yaxis = Double3.Cross(zaxis, xaxis); // Already normalized if xaxis and zaxis are orthonormal

        return new Double3x3(
            xaxis.X, yaxis.X, zaxis.X,
            xaxis.Y, yaxis.Y, zaxis.Y,
            xaxis.Z, yaxis.Z, zaxis.Z
        );
    }

    /// <summary>Returns the transpose of a Double3x3 matrix.</summary>
    /// <param name="m">The matrix to transpose.</param>
    /// <returns>The transposed matrix (Double3x3).</returns>
    public static Double3x3 Transpose(Double3x3 m) => new Double3x3(
            new Double3(m.C0.X, m.C1.X, m.C2.X),
            new Double3(m.C0.Y, m.C1.Y, m.C2.Y),
            new Double3(m.C0.Z, m.C1.Z, m.C2.Z)
        );

    /// <summary>Transforms a 2D point using a 3x3 matrix (treating point as homogeneous with w=1).</summary>
    /// <param name="point">The 2D point to transform.</param>
    /// <param name="matrix">The 3x3 transformation matrix.</param>
    /// <returns>The transformed 2D point with perspective divide applied.</returns>
    public static Double2 TransformPoint(Double2 point, Double3x3 matrix)
    {
        // Treat point as homogeneous coordinates (x, y, 1)
        Double3 homogeneous = new Double3(point.X, point.Y, 1.0);
        Double3 transformed = matrix * homogeneous;

        // Perform perspective divide
        if (Maths.Abs(transformed.Z) > double.Epsilon)
            return new Double2(transformed.X / transformed.Z, transformed.Y / transformed.Z);
        else
            return new Double2(transformed.X, transformed.Y);
    }

    /// <summary>Transforms a 2D normal vector using the upper-left 2x2 portion of a 3x3 matrix.</summary>
    /// <param name="normal">The 2D normal vector to transform.</param>
    /// <param name="matrix">The 3x3 transformation matrix.</param>
    /// <returns>The transformed and normalized normal vector.</returns>
    public static Double2 TransformNormal(Double2 normal, Double3x3 matrix)
    {
        // Extract the upper-left 2x2 portion for rotation/scale
        Double2x2 upperLeft = new Double2x2(
            matrix.C0.X, matrix.C0.Y,
            matrix.C1.X, matrix.C1.Y
        );
        return Double2x2.TransformNormal(normal, upperLeft);
    }

    /// <summary>Transforms a 3D normal vector using the inverse transpose of a 3x3 matrix.</summary>
    /// <param name="normal">The 3D normal vector to transform.</param>
    /// <param name="matrix">The 3x3 transformation matrix.</param>
    /// <returns>The transformed and normalized normal vector.</returns>
    public static Double3 TransformNormal(Double3 normal, Double3x3 matrix)
    {
        // For normals, we need to use the inverse transpose of the matrix
        if (!Invert(matrix, out Double3x3 inverse))
        {
            // Matrix is singular, return the original normal
            return normal;
        }
        Double3x3 invTranspose = Transpose(inverse);
        Double3 transformed = invTranspose * normal;
        return Double3.Normalize(transformed);
    }

    /// <summary>Attempts to calculate the inverse of the given matrix. If successful, result will contain the inverted matrix.</summary>
    /// <param name="matrix">The source matrix to invert.</param>
    /// <param name="result">If successful, contains the inverted matrix.</param>
    /// <returns>True if the source matrix could be inverted; False otherwise.</returns>
    public static bool Invert(Double3x3 matrix, out Double3x3 result)
    {
        double m00 = matrix.C0.X; double m01 = matrix.C1.X; double m02 = matrix.C2.X;
        double m10 = matrix.C0.Y; double m11 = matrix.C1.Y; double m12 = matrix.C2.Y;
        double m20 = matrix.C0.Z; double m21 = matrix.C1.Z; double m22 = matrix.C2.Z;

        // Calculate determinant
        double det = m00 * (m11 * m22 - m12 * m21) -
                  m01 * (m10 * m22 - m12 * m20) +
                  m02 * (m10 * m21 - m11 * m20);

        if (Math.Abs(det) < double.Epsilon)
        {
            result = new Double3x3(
                new Double3(double.NaN, double.NaN, double.NaN),
                new Double3(double.NaN, double.NaN, double.NaN),
                new Double3(double.NaN, double.NaN, double.NaN)
            );
            return false;
        }

        double invDet = 1.0 / det;

        // Calculate cofactors and transpose (adjugate matrix)
        result = new Double3x3(
            new Double3(
                (m11 * m22 - m12 * m21) * invDet,
                -(m10 * m22 - m12 * m20) * invDet,
                (m10 * m21 - m11 * m20) * invDet
            ),
            new Double3(
                -(m01 * m22 - m02 * m21) * invDet,
                (m00 * m22 - m02 * m20) * invDet,
                -(m00 * m21 - m01 * m20) * invDet
            ),
            new Double3(
                (m01 * m12 - m02 * m11) * invDet,
                -(m00 * m12 - m02 * m10) * invDet,
                (m00 * m11 - m01 * m10) * invDet
            )
        );
        return true;
    }

    /// <summary>Calculates the determinant of a Double3x3 matrix.</summary>
    /// <param name="m">The matrix to calculate the determinant of.</param>
    /// <returns>The determinant of the matrix.</returns>
    public static double Determinant(Double3x3 m) =>
        // Using the scalar triple product formula: a · (b x c)
        m.C0.X * (m.C1.Y * m.C2.Z - m.C1.Z * m.C2.Y) -
               m.C0.Y * (m.C1.X * m.C2.Z - m.C1.Z * m.C2.X) +
               m.C0.Z * (m.C1.X * m.C2.Y - m.C1.Y * m.C2.X);

    #endregion


    #region Operators

    /// <summary>
    /// Returns the result of a matrix-matrix multiplication.
    /// </summary>
    /// <returns>Order matters, so the result of A * B is that B is applied first, then A.</returns>
    public static Double3x3 operator *(Double3x3 a, Double3x3 b) => new Double3x3(
            a.C0 * b.C0.X + a.C1 * b.C0.Y + a.C2 * b.C0.Z,
            a.C0 * b.C1.X + a.C1 * b.C1.Y + a.C2 * b.C1.Z,
            a.C0 * b.C2.X + a.C1 * b.C2.Y + a.C2 * b.C2.Z
        );

    /// <summary>Returns the result of a matrix-vector multiplication.</summary>
    /// <param name="m">The matrix.</param>
    /// <param name="v">The vector.</param>
    /// <returns>The result of m * v.</returns>
    public static Double3 operator *(Double3x3 m, Double3 v) => m.C0 * v.X +
            m.C1 * v.Y +
            m.C2 * v.Z;


    #endregion


    #region Casting

    public static explicit operator Double3x3(Float3x3 m)
    {
        return new Double3x3((Double3)m.C0, (Double3)m.C1, (Double3)m.C2);
    }

    #endregion


    #region Equals and GetHashCode

    public static bool operator ==(Double3x3 lhs, Double3x3 rhs) => lhs.C0 == rhs.C0 && lhs.C1 == rhs.C1 && lhs.C2 == rhs.C2;
    public static bool operator !=(Double3x3 lhs, Double3x3 rhs) => !(lhs == rhs);
    public bool Equals(Double3x3 rhs) => this.C0.Equals(rhs.C0) && this.C1.Equals(rhs.C1) && this.C2.Equals(rhs.C2);
    public override bool Equals(object? o) => o is Double3x3 converted && Equals(converted);
    public override int GetHashCode()
    {
        unchecked // Overflow is fine, just wrap
        {
            int hash = 17;
            hash = hash * 23 + C0.GetHashCode();
            hash = hash * 23 + C1.GetHashCode();
            hash = hash * 23 + C2.GetHashCode();
            return hash;
        }
    }

    #endregion


    /// <summary>Returns an array of components.</summary>
    public double[] ToArray()
    {
        double[] array = new double[9];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                array[i * 3 + j] = this[i, j];
        return array;
    }

    public override string ToString() => ToString(null, CultureInfo.CurrentCulture);
    public string ToString(string? format) => ToString(format, CultureInfo.CurrentCulture);
    public string ToString(string? format, IFormatProvider? formatProvider)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("Double3x3(");
        sb.Append(this.C0.X.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C1.X.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C2.X.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append("  ");
        sb.Append(this.C0.Y.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C1.Y.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C2.Y.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append("  ");
        sb.Append(this.C0.Z.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C1.Z.ToString(format, formatProvider));
        sb.Append(", ");
        sb.Append(this.C2.Z.ToString(format, formatProvider));
        sb.Append(')');
        return sb.ToString();
    }

}
