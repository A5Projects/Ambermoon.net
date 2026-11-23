#if !GLES
using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Ambermoon.Renderer.OpenGL.Experimental;

/// <summary>
/// Six-plane view frustum extracted from Ambermoon's row-major OpenGL
/// <see cref="Matrix4"/> projection and model-view matrices via the Gribb-Hartmann method.
/// Each plane stores an inward-pointing unit normal in <c>(X, Y, Z)</c> and signed offset in <c>W</c>.
/// </summary>
internal readonly struct Frustum3D : IEquatable<Frustum3D>
{
    public const float DefaultMargin = 0.02f;

    static readonly Vector4 AlwaysPassPlane = new(0.0f, 0.0f, 0.0f, 1.0f);

    public Vector4 Left { get; }
    public Vector4 Right { get; }
    public Vector4 Bottom { get; }
    public Vector4 Top { get; }
    public Vector4 Near { get; }
    public Vector4 Far { get; }
    public bool IsUnbounded { get; }

    public Frustum3D(
        Vector4 left,
        Vector4 right,
        Vector4 bottom,
        Vector4 top,
        Vector4 near,
        Vector4 far,
        bool isUnbounded = false)
    {
        Left = left;
        Right = right;
        Bottom = bottom;
        Top = top;
        Near = near;
        Far = far;
        IsUnbounded = isUnbounded;
    }

    public static Frustum3D AllVisible => new(
        AlwaysPassPlane,
        AlwaysPassPlane,
        AlwaysPassPlane,
        AlwaysPassPlane,
        AlwaysPassPlane,
        AlwaysPassPlane,
        isUnbounded: true);

    /// <summary>
    /// Extracts the 6 normalized inward frustum planes from a combined row-major
    /// <c>Projection * ModelView</c> matrix matching <c>gl_Position = projMat * (mvMat * vec4(pos, 1.0))</c>.
    /// </summary>
    public static Frustum3D Extract(Matrix4 viewProjection)
    {
        if (viewProjection == null)
            return AllVisible;

        float[] m = viewProjection.ToArray();
        if (m == null || m.Length < 16)
            return AllVisible;

        return FromRowMajorRows(
            m[0], m[1], m[2], m[3],
            m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11],
            m[12], m[13], m[14], m[15]);
    }

    /// <summary>
    /// Extracts the 6 normalized inward frustum planes directly from separate row-major
    /// <paramref name="projection"/> and <paramref name="modelView"/> matrices with zero heap allocation.
    /// </summary>
    public static Frustum3D Extract(Matrix4 projection, Matrix4 modelView)
    {
        if (projection == null || modelView == null)
            return AllVisible;

        float[] p = projection.ToArray();
        float[] mv = modelView.ToArray();
        if (p == null || mv == null || p.Length < 16 || mv.Length < 16)
            return AllVisible;

        // Compute M = P * MV on the stack in double precision (row-major: M(r, c) = sum_k p[r*4+k] * mv[k*4+c])
        // so Near/Far plane subtraction (R3 +/- R2) preserves full precision at small clipNear / large far distances.
        double r00 = (double)p[0] * mv[0] + (double)p[1] * mv[4] + (double)p[2] * mv[8] + (double)p[3] * mv[12];
        double r01 = (double)p[0] * mv[1] + (double)p[1] * mv[5] + (double)p[2] * mv[9] + (double)p[3] * mv[13];
        double r02 = (double)p[0] * mv[2] + (double)p[1] * mv[6] + (double)p[2] * mv[10] + (double)p[3] * mv[14];
        double r03 = (double)p[0] * mv[3] + (double)p[1] * mv[7] + (double)p[2] * mv[11] + (double)p[3] * mv[15];

        double r10 = (double)p[4] * mv[0] + (double)p[5] * mv[4] + (double)p[6] * mv[8] + (double)p[7] * mv[12];
        double r11 = (double)p[4] * mv[1] + (double)p[5] * mv[5] + (double)p[6] * mv[9] + (double)p[7] * mv[13];
        double r12 = (double)p[4] * mv[2] + (double)p[5] * mv[6] + (double)p[6] * mv[10] + (double)p[7] * mv[14];
        double r13 = (double)p[4] * mv[3] + (double)p[5] * mv[7] + (double)p[6] * mv[11] + (double)p[7] * mv[15];

        double r20 = (double)p[8] * mv[0] + (double)p[9] * mv[4] + (double)p[10] * mv[8] + (double)p[11] * mv[12];
        double r21 = (double)p[8] * mv[1] + (double)p[9] * mv[5] + (double)p[10] * mv[9] + (double)p[11] * mv[13];
        double r22 = (double)p[8] * mv[2] + (double)p[9] * mv[6] + (double)p[10] * mv[10] + (double)p[11] * mv[14];
        double r23 = (double)p[8] * mv[3] + (double)p[9] * mv[7] + (double)p[10] * mv[11] + (double)p[11] * mv[15];

        double r30 = (double)p[12] * mv[0] + (double)p[13] * mv[4] + (double)p[14] * mv[8] + (double)p[15] * mv[12];
        double r31 = (double)p[12] * mv[1] + (double)p[13] * mv[5] + (double)p[14] * mv[9] + (double)p[15] * mv[13];
        double r32 = (double)p[12] * mv[2] + (double)p[13] * mv[6] + (double)p[14] * mv[10] + (double)p[15] * mv[14];
        double r33 = (double)p[12] * mv[3] + (double)p[13] * mv[7] + (double)p[14] * mv[11] + (double)p[15] * mv[15];

        return FromRowMajorRows(
            r00, r01, r02, r03,
            r10, r11, r12, r13,
            r20, r21, r22, r23,
            r30, r31, r32, r33);
    }

    static Frustum3D FromRowMajorRows(
        double r00, double r01, double r02, double r03,
        double r10, double r11, double r12, double r13,
        double r20, double r21, double r22, double r23,
        double r30, double r31, double r32, double r33)
    {
        // OpenGL clip volume satisfies -w <= x, y, z <= w for both standard and Ambermoon's
        // shifted-eye perspective (row3 = [0, 0, -1, near]).
        var left = NormalizePlane(r30 + r00, r31 + r01, r32 + r02, r33 + r03);
        var right = NormalizePlane(r30 - r00, r31 - r01, r32 - r02, r33 - r03);
        var bottom = NormalizePlane(r30 + r10, r31 + r11, r32 + r12, r33 + r13);
        var top = NormalizePlane(r30 - r10, r31 - r11, r32 - r12, r33 - r13);
        var near = NormalizePlane(r30 + r20, r31 + r21, r32 + r22, r33 + r23);
        var far = NormalizePlane(r30 - r20, r31 - r21, r32 - r22, r33 - r23);

        return new Frustum3D(left, right, bottom, top, near, far, isUnbounded: false);
    }

    static Vector4 NormalizePlane(double a, double b, double c, double d)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(c) || !double.IsFinite(d))
            return AlwaysPassPlane;

        double lenSq = a * a + b * b + c * c;
        if (lenSq <= 1e-12 || !double.IsFinite(lenSq))
            return AlwaysPassPlane;

        double invLen = 1.0 / Math.Sqrt(lenSq);
        float nx = (float)(a * invLen);
        float ny = (float)(b * invLen);
        float nz = (float)(c * invLen);
        float nw = (float)(d * invLen);

        if (!float.IsFinite(nx) || !float.IsFinite(ny) || !float.IsFinite(nz) || !float.IsFinite(nw))
            return AlwaysPassPlane;

        return new Vector4(nx, ny, nz, nw);
    }

    /// <summary>
    /// Conservative AABB-vs-frustum test using the per-plane positive vertex (p-vertex).
    /// Guaranteed zero false negatives: returns <c>false</c> only when all 8 corners lie strictly
    /// outside at least one plane by more than <paramref name="margin"/> world units.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IntersectsAabb(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        float margin = DefaultMargin)
    {
        if (minX > maxX || minY > maxY || minZ > maxZ)
            return false;

        if (IsUnbounded)
            return true;

        float negMargin = -margin;
        if (IsOutsidePlane(Left, minX, minY, minZ, maxX, maxY, maxZ, negMargin)) return false;
        if (IsOutsidePlane(Right, minX, minY, minZ, maxX, maxY, maxZ, negMargin)) return false;
        if (IsOutsidePlane(Bottom, minX, minY, minZ, maxX, maxY, maxZ, negMargin)) return false;
        if (IsOutsidePlane(Top, minX, minY, minZ, maxX, maxY, maxZ, negMargin)) return false;
        if (IsOutsidePlane(Near, minX, minY, minZ, maxX, maxY, maxZ, negMargin)) return false;
        if (IsOutsidePlane(Far, minX, minY, minZ, maxX, maxY, maxZ, negMargin)) return false;

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IntersectsAabb(in SceneBounds3D bounds, float margin = DefaultMargin)
        => !bounds.IsEmpty && IntersectsAabb(bounds.MinX, bounds.MinY, bounds.MinZ, bounds.MaxX, bounds.MaxY, bounds.MaxZ, margin);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool IsOutsidePlane(
        in Vector4 plane,
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        float negMargin)
    {
        float px = plane.X >= 0.0f ? maxX : minX;
        float py = plane.Y >= 0.0f ? maxY : minY;
        float pz = plane.Z >= 0.0f ? maxZ : minZ;
        return plane.X * px + plane.Y * py + plane.Z * pz + plane.W < negMargin;
    }

    public bool Equals(in Frustum3D other)
        => IsUnbounded == other.IsUnbounded
        && Left == other.Left
        && Right == other.Right
        && Bottom == other.Bottom
        && Top == other.Top
        && Near == other.Near
        && Far == other.Far;

    public bool Equals(Frustum3D other) => Equals(in other);

    public override bool Equals(object obj) => obj is Frustum3D other && Equals(in other);

    public override int GetHashCode()
        => HashCode.Combine(IsUnbounded, Left, Right, Bottom, Top, Near, Far);

    public static bool operator ==(Frustum3D left, Frustum3D right) => left.Equals(in right);
    public static bool operator !=(Frustum3D left, Frustum3D right) => !left.Equals(in right);
}
#endif
