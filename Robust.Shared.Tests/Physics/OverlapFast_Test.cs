using System;
using System.Collections.Generic;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Shapes;

namespace Robust.UnitTesting.Shared.Physics;

/// <summary>
/// Lupine: the quick overlap test gives GJK's answer whenever it gives one, and gives one nearly always.
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
[TestOf(typeof(CollisionManager))]
public sealed class OverlapFast_Test
{
    private const int Rounds = 300_000;

    [Test]
    public void SameAsGjk([Values(0f, 100f, 5_000f, 100_000f)] float origin, [Values] bool ignoreSkin)
    {
        var random = new Random(1226);
        var answered = 0;
        var overlapping = 0;

        for (var i = 0; i < Rounds; i++)
        {
            var at = new Vector2(origin, -origin) * (random.NextSingle() + 0.5f);

            // One in two has its position in the shape, as the queries of an entity lookup do.
            var shapeA = GetShape(random, out var size, out var slim);
            var offset = Range(random, 1.3f * size + 1.3f);
            var xfA = new Transform(at + new Vector2(offset * (random.NextSingle() - 0.5f), offset * (random.NextSingle() - 0.5f)), GetAngle(random));
            var shapeB = GetShape(random, out _, out _);
            var xfB = new Transform(at, GetAngle(random));

            if (random.Next(2) == 0)
            {
                slim = GetSlim(random, xfA.Position, size, out _);
                shapeA = random.Next(2) == 0 ? new PhysShapeCircle(size / 2f, xfA.Position) : shapeA;
                if (shapeA is PhysShapeCircle)
                    slim = null;
                xfA = Transform.Empty;
            }

            bool? fast;
            bool gjk;
            if (slim is { } box)
            {
                fast = CollisionManager.TestOverlapFast(in box, shapeB, xfA, xfB, ignoreSkin);
                gjk = CollisionManager.TestOverlapGjk(box, 0, shapeB, 0, xfA, xfB, ignoreSkin);
            }
            else
            {
                fast = CollisionManager.TestOverlapFast(in shapeA, shapeB, xfA, xfB, ignoreSkin);
                gjk = CollisionManager.TestOverlapGjk(shapeA, 0, shapeB, 0, xfA, xfB, ignoreSkin);
            }

            if (gjk)
                overlapping++;

            if (fast == null)
                continue;

            answered++;
            if (fast != gjk)
            {
                Assert.Fail($"round {i}: got {fast}, GJK says {gjk}. A: {Describe(slim is { } s ? s : shapeA)} at {xfA.Position} {xfA.Quaternion2D.Angle}. "
                            + $"B: {Describe(shapeB)} at {xfB.Position} {xfB.Quaternion2D.Angle}");
            }
        }

        TestContext.Out.WriteLine($"answered {answered * 100.0 / Rounds:F1}%, overlapping {overlapping * 100.0 / Rounds:F1}%");
        Assert.That(overlapping, Is.InRange(Rounds / 10, Rounds * 9 / 10), "the cases are one-sided");
        Assert.That(answered, Is.GreaterThan(Rounds / 2));
    }

    [Test]
    public void LeavesOddInputToGjk()
    {
        IPhysShape circle = new PhysShapeCircle(0.4f);
        IPhysShape edge = new EdgeShape(Vector2.Zero, Vector2.One);
        var inverted = new SlimPolygon(Box2.CentredAroundZero(Vector2.One));
        inverted._normals[0] = -inverted._normals[0];
        var nan = new Transform(new Vector2(float.NaN, 0f), 0f);

        Assert.That(CollisionManager.TestOverlapFast(in edge, circle, Transform.Empty, Transform.Empty, false), Is.Null);
        Assert.That(CollisionManager.TestOverlapFast(in inverted, circle, Transform.Empty, Transform.Empty, false), Is.Null);
        Assert.That(CollisionManager.TestOverlapFast(in circle, circle, nan, Transform.Empty, false), Is.Null);
        Assert.That(CollisionManager.TestOverlapFast(in circle, circle, default, Transform.Empty, false), Is.Null);
    }

    private static float Range(Random random, float max) => random.NextSingle() * max * 2f;

    private static float GetAngle(Random random)
    {
        return random.Next(3) == 0 ? random.Next(4) * MathF.PI / 2f : random.NextSingle() * MathF.Tau;
    }

    private static SlimPolygon GetSlim(Random random, Vector2 centre, float size, out Box2 box)
    {
        // Not so thin that its corners round to the same place far from the origin.
        box = Box2.CenteredAround(centre, new Vector2(0.05f + size * random.NextSingle(), 0.05f + size * random.NextSingle()));
        return random.Next(2) == 0
            ? new SlimPolygon(box)
            : new SlimPolygon(new Box2Rotated(box, GetAngle(random), centre));
    }

    private static IPhysShape GetShape(Random random, out float size, out SlimPolygon? slim)
    {
        slim = null;
        size = random.Next(4) switch
        {
            0 => 0.05f + random.NextSingle() * 0.2f,
            1 => 0.8f,
            2 => 1f + random.NextSingle() * 3f,
            _ => 5f + random.NextSingle() * 20f,
        };

        switch (random.Next(4))
        {
            case 0:
                return new PhysShapeCircle(size / 2f, new Vector2(random.NextSingle(), random.NextSingle()) * 0.2f);
            case 1:
                slim = GetSlim(random, Vector2.Zero, size, out _);
                var box = new PolygonShape();
                box.SetAsBox(size / 2f, size / 2f * (random.NextSingle() + 0.01f));
                return box;
            default:
                while (true)
                {
                    var points = new List<Vector2>();
                    var count = random.Next(3, PhysicsConstants.MaxPolygonVertices + 1);
                    for (var i = 0; i < count; i++)
                    {
                        points.Add(new Vector2(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f) * size);
                    }

                    var polygon = new PolygonShape();
                    if (polygon.Set(points))
                        return polygon;
                }
        }
    }

    private static string Describe(IPhysShape shape)
    {
        return shape switch
        {
            PhysShapeCircle circle => $"circle {circle.Position} r {circle.Radius}",
            PolygonShape polygon => $"polygon {string.Join(' ', polygon.Vertices)} r {polygon.Radius}",
            SlimPolygon slim => $"box {string.Join(' ', slim.Vertices)}",
            _ => shape.ToString()!,
        };
    }
}