using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Shapes;

namespace Robust.Shared.Physics.Collision;

// Lupine: answers most overlap tests without GJK. Entity lookups test every entity whose box touches the query's, and
// nearly all of them are clearly inside or clearly outside. This only answers when the shapes overlap or are apart by more
// than any rounding error, and leaves the rest to GJK, so the result is always the one GJK gives.
internal sealed partial class CollisionManager
{
    private const float OverlapMargin = 0.01f;

    /// <summary>Added to the margin for each metre that the shapes are from the origin. A float has a relative error of
    /// 6e-8, and GJK works in the coordinates it is given.</summary>
    private const float OverlapMarginScale = 2e-6f;

    /// <summary>
    /// <see cref="TestOverlap{T,U}"/> without the call through the interface, which for a generic method takes longer than
    /// the test itself.
    /// </summary>
    internal static bool Overlaps<T>(
        in T shapeA,
        int indexA,
        IPhysShape shapeB,
        int indexB,
        in Transform xfA,
        in Transform xfB,
        bool ignoreShapeSkin = false)
        where T : IPhysShape
    {
        return TestOverlapFast(in shapeA, shapeB, in xfA, in xfB, ignoreShapeSkin)
               ?? TestOverlapGjk(shapeA, indexA, shapeB, indexB, in xfA, in xfB, ignoreShapeSkin);
    }

    /// <summary>
    /// Whether two shapes overlap, or null if they are too close to call or of a kind that is left to GJK.
    /// </summary>
    internal static bool? TestOverlapFast<T>(
        in T shapeA,
        IPhysShape shapeB,
        in Transform xfA,
        in Transform xfB,
        bool ignoreShapeSkin)
        where T : IPhysShape
    {
        if (!TryGetShape(in shapeA, ignoreShapeSkin, out var a) || !TryGetShape(shapeB, ignoreShapeSkin, out var b))
            return null;

        return TestOverlapFast(in a, in b, in xfA, in xfB);
    }

    private static bool? TestOverlapFast(in OverlapShape a, in OverlapShape b, in Transform xfA, in Transform xfB)
    {
        // A default transform, for one, has no rotation at all, and shrinks a shape to a point.
        if (!IsRotation(xfA.Quaternion2D) || !IsRotation(xfB.Quaternion2D))
            return null;

        var radius = a.Radius + b.Radius;

        if (!a.IsCircle)
        {
            return b.IsCircle
                ? TestCirclePolygon(b.Centre, radius, xfB, a.Vertices, a.Normals, xfA)
                : TestPolygons(a.Vertices, a.Normals, xfA, b.Vertices, b.Normals, xfB, radius);
        }

        if (!b.IsCircle)
            return TestCirclePolygon(a.Centre, radius, xfA, b.Vertices, b.Normals, xfB);

        var centreA = Transform.Mul(xfA, a.Centre);
        var centreB = Transform.Mul(xfB, b.Centre);
        return CompareDistance((centreA - centreB).Length(), radius, GetMargin(centreA, centreB));
    }
    private static bool? TestCirclePolygon(
        Vector2 centre,
        float radius,
        in Transform xfCircle,
        ReadOnlySpan<Vector2> vertices,
        ReadOnlySpan<Vector2> normals,
        in Transform xfPolygon)
    {
        var world = Transform.Mul(xfCircle, centre);
        var margin = GetMargin(world, Transform.Mul(xfPolygon, vertices[0]));
        var local = Transform.MulT(xfPolygon, world);

        var separation = float.MinValue;
        var face = 0;
        for (var i = 0; i < vertices.Length; i++)
        {
            var distance = Vector2.Dot(normals[i], local - vertices[i]);
            if (distance > radius + margin)
                return false;

            if (distance > separation)
            {
                separation = distance;
                face = i;
            }
        }

        // Outside, and closest to a corner instead of a face.
        if (separation > 0f)
        {
            var v1 = vertices[face];
            var v2 = vertices[face + 1 < vertices.Length ? face + 1 : 0];

            if (Vector2.Dot(local - v1, v2 - v1) <= 0f)
                separation = (local - v1).Length();
            else if (Vector2.Dot(local - v2, v1 - v2) <= 0f)
                separation = (local - v2).Length();
        }

        return CompareDistance(separation, radius, margin);
    }

    private static bool? TestPolygons(
        ReadOnlySpan<Vector2> verticesA,
        ReadOnlySpan<Vector2> normalsA,
        in Transform xfA,
        ReadOnlySpan<Vector2> verticesB,
        ReadOnlySpan<Vector2> normalsB,
        in Transform xfB,
        float radius)
    {
        var margin = GetMargin(Transform.Mul(xfA, verticesA[0]), Transform.Mul(xfB, verticesB[0]));
        var apart = radius + margin;

        var separation = GetSeparation(verticesA, normalsA, verticesB, Transform.MulT(xfA, xfB), apart);
        if (separation > apart)
            return false;

        var other = GetSeparation(verticesB, normalsB, verticesA, Transform.MulT(xfB, xfA), apart);
        if (other > apart)
            return false;

        // They overlap in the direction of every face. Any other gap or contact between corners is left to GJK.
        return separation < -margin && other < -margin ? true : null;
    }

    /// <summary>
    /// The largest distance from a face of A to all of B, or the first one above <paramref name="limit"/>.
    /// </summary>
    private static float GetSeparation(
        ReadOnlySpan<Vector2> verticesA,
        ReadOnlySpan<Vector2> normalsA,
        ReadOnlySpan<Vector2> verticesB,
        in Transform bToA,
        float limit)
    {
        Span<Vector2> local = stackalloc Vector2[PhysicsConstants.MaxPolygonVertices];
        local = local[..verticesB.Length];
        for (var i = 0; i < verticesB.Length; i++)
        {
            local[i] = Transform.Mul(bToA, verticesB[i]);
        }

        var largest = float.MinValue;
        for (var i = 0; i < verticesA.Length; i++)
        {
            var normal = normalsA[i];
            var nearest = float.MaxValue;
            foreach (var vertex in local)
            {
                nearest = MathF.Min(nearest, Vector2.Dot(normal, vertex));
            }

            // MathF.Min and Max keep a NaN, which then fails every comparison above.
            largest = MathF.Max(largest, nearest - Vector2.Dot(normal, verticesA[i]));
            if (largest > limit)
                break;
        }

        return largest;
    }

    private static bool IsRotation(in Quaternion2D rotation)
    {
        return MathF.Abs(rotation.C * rotation.C + rotation.S * rotation.S - 1f) < 0.001f;
    }

    private static bool? CompareDistance(float distance, float radius, float margin)
    {
        if (distance < radius - margin)
            return true;

        return distance > radius + margin ? false : null;
    }

    private static float GetMargin(Vector2 a, Vector2 b)
    {
        return OverlapMargin
               + OverlapMarginScale * (MathF.Abs(a.X) + MathF.Abs(a.Y) + MathF.Abs(b.X) + MathF.Abs(b.Y));
    }

    /// <summary>A circle, or a convex polygon with its normals.</summary>
    private ref struct OverlapShape
    {
        public bool IsCircle;
        public Vector2 Centre;
        public float Radius;
        public ReadOnlySpan<Vector2> Vertices;
        public ReadOnlySpan<Vector2> Normals;

        /// <summary>False if the polygon isn't one that the separating axes can be taken from.</summary>
        public readonly bool Validate()
        {
            // The normals of a box with a negative size point inwards.
            return Vertices.Length is >= 3 and <= PhysicsConstants.MaxPolygonVertices
                   && Normals.Length == Vertices.Length
                   && (Vertices.Length != 4
                       || Vector2.Dot(Normals[0], Vertices[2] - Vertices[0]) <= 0f
                       && Vector2.Dot(Normals[1], Vertices[3] - Vertices[1]) <= 0f);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetShape<T>(in T shape, bool ignoreShapeSkin, out OverlapShape result) where T : IPhysShape
    {
        if (!typeof(T).IsValueType)
            return TryGetShape(Unsafe.As<T, IPhysShape>(ref Unsafe.AsRef(in shape)), ignoreShapeSkin, out result);

        result = default;
        if (typeof(T) != typeof(SlimPolygon))
            return false;

        ref var slim = ref Unsafe.As<T, SlimPolygon>(ref Unsafe.AsRef(in shape));
        result.Vertices = slim._vertices.AsSpan;
        result.Normals = slim._normals.AsSpan;
        result.Radius = ignoreShapeSkin ? 0f : slim.Radius;
        return result.Validate();
    }

    private static bool TryGetShape(IPhysShape shape, bool ignoreShapeSkin, out OverlapShape result)
    {
        result = default;

        if (shape is PolygonShape polygon)
        {
            result.Vertices = polygon.Vertices;
            result.Normals = polygon.Normals;
            result.Radius = ignoreShapeSkin ? 0f : polygon.Radius;
            return result.Validate();
        }

        if (shape is not PhysShapeCircle circle)
            return false;

        result.IsCircle = true;
        result.Centre = circle.Position;
        result.Radius = circle.Radius;
        return true;
    }
}