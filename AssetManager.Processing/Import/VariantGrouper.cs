using System.Numerics;
using AssetManager.Core.Domain;
using AssetManager.Processing.Handlers;
using AssetManager.Processing.Models;
using Assimp;
using Microsoft.Extensions.Logging;

namespace AssetManager.Processing.Import;

/// <summary>A format variant of a model: its file group and the rotation that aligns it to the primary (design D13).</summary>
public sealed record VariantOfModel(AssetGroup Group, (int X, int Y, int Z) Align);

/// <summary>One future asset: its primary group plus, for a multi-format model, the other formats.</summary>
public sealed record ModelVariants(AssetGroup Primary, IReadOnlyList<VariantOfModel> Variants);

/// <summary>
/// Merges model files of one source that are the same model in several formats (spec model-variants, design D13):
/// same file name without extension (ignoring case) and the same geometry, which is the triangle count within
/// <see cref="Tolerance"/> and the bounding-box proportions within <see cref="Tolerance"/>. The richest format becomes the
/// primary; each other format gets the axis-aligned rotation that best matches it to the primary.
/// </summary>
public static class VariantGrouper
{
    /// <summary>Relative tolerance on triangle counts and on the sorted, normalised bounding-box extents.</summary>
    public const double Tolerance = 0.02;

    /// <summary>Vertices sampled per model for the centroid (a stride over larger meshes).</summary>
    private const int SampleVertices = 50_000;

    /// <summary>Order of preference for the primary: glTF/GLB, FBX, other formats with materials, OBJ, then STL.</summary>
    public static int FormatRank(string extension) => extension.ToLowerInvariant() switch
    {
        ".glb" or ".gltf" => 0,
        ".fbx" => 1,
        ".obj" => 3,
        _ when ModelHandler.HasNoMaterials(extension) => 4,
        _ => 2,
    };

    /// <summary>The groups of one source, with multi-format models merged; other groups pass through in order.</summary>
    public static IReadOnlyList<ModelVariants> Group(IReadOnlyList<AssetGroup> groups, ILogger? log = null, CancellationToken ct = default)
    {
        var buckets = groups.Where(g => g.Primary.Class.Type == AssetType.Model3D)
            .GroupBy(g => g.Primary.Stem.ToLowerInvariant())
            .Where(b => b.Count() > 1 && b.Select(g => g.Primary.Extension).Distinct().Count() > 1)
            .ToList();
        var merged = new Dictionary<AssetGroup, ModelVariants>(ReferenceEqualityComparer.Instance);
        var absorbed = new HashSet<AssetGroup>(ReferenceEqualityComparer.Instance);
        foreach (var bucket in buckets)
        {
            ct.ThrowIfCancellationRequested();
            var measured = bucket.OrderBy(g => FormatRank(g.Primary.Extension)).ThenBy(g => g.Primary.RelativePath, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Group: g, Shape: Measure(g.Primary.LocalPath, log)))
                .Where(x => x.Shape is not null).ToList();
            while (measured.Count > 1)
            {
                var (seed, shape) = measured[0];
                measured.RemoveAt(0);
                var variants = new List<VariantOfModel>();
                // One file per format: two FBX files with one name in different folders are different models.
                var formats = new HashSet<string> { seed.Primary.Extension };
                foreach (var other in measured.ToList())
                {
                    if (formats.Contains(other.Group.Primary.Extension) || !SameGeometry(shape!, other.Shape!)) continue;
                    formats.Add(other.Group.Primary.Extension);
                    variants.Add(new VariantOfModel(other.Group, Align(other.Shape!, shape!)));
                    measured.Remove(other);
                }
                if (variants.Count == 0) continue;
                merged[seed] = new ModelVariants(seed, variants);
                foreach (var v in variants) absorbed.Add(v.Group);
            }
        }
        return groups.Where(g => !absorbed.Contains(g)).Select(g => merged.GetValueOrDefault(g) ?? new ModelVariants(g, [])).ToList();
    }

    /// <summary>What is compared: triangles, normalised extents, and the vertex centroid's offset from the box centre.</summary>
    public sealed record Shape(int Triangles, Vector3 Extents, Vector3 Offset);

    public static Shape? Measure(string path, ILogger? log)
    {
        try
        {
            using var model = ModelAnalyzer.Load(path);
            return Measure(model.Scene);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or AssimpException)
        {
            log?.LogDebug(e, "Variant grouping: cannot measure {Path}", path);
            return null;
        }
    }

    public static Shape? Measure(Scene scene)
    {
        var points = new List<Vector3>();
        var total = scene.Meshes.Sum(m => m.VertexCount);
        var stride = Math.Max(1, total / SampleVertices);
        void Visit(Node node, Matrix4x4 parent)
        {
            var world = AssimpMatrix.ToNumerics(node.Transform) * parent;
            foreach (var mi in node.MeshIndices)
            {
                var vertices = scene.Meshes[mi].Vertices;
                for (var i = 0; i < vertices.Count; i += stride) points.Add(Vector3.Transform(vertices[i], world));
            }
            foreach (var child in node.Children) Visit(child, world);
        }
        if (scene.RootNode is not null) Visit(scene.RootNode, Matrix4x4.Identity);
        if (points.Count == 0) return null;
        var min = points.Aggregate(Vector3.Min);
        var max = points.Aggregate(Vector3.Max);
        var size = max - min;
        var largest = Math.Max(size.X, Math.Max(size.Y, size.Z));
        if (largest <= 0) return null;
        var centroid = points.Aggregate(Vector3.Zero, (a, p) => a + p) / points.Count;
        return new Shape(scene.Meshes.Sum(m => m.FaceCount), size / largest, (centroid - (min + max) / 2) / largest);
    }

    internal static bool SameGeometry(Shape a, Shape b)
    {
        if (Math.Abs(a.Triangles - b.Triangles) > Tolerance * Math.Max(a.Triangles, b.Triangles)) return false;
        float[] x = [a.Extents.X, a.Extents.Y, a.Extents.Z], y = [b.Extents.X, b.Extents.Y, b.Extents.Z];
        Array.Sort(x);
        Array.Sort(y);
        return x.Zip(y).All(p => Math.Abs(p.First - p.Second) <= Tolerance);
    }

    /// <summary>The 24 axis-aligned rotations as (X, Y, Z) degrees, applied X then Y then Z; the identity first.</summary>
    public static IReadOnlyList<(int X, int Y, int Z)> AxisRotations { get; } = BuildRotations();

    private static List<(int X, int Y, int Z)> BuildRotations()
    {
        var seen = new List<Matrix4x4>();
        var list = new List<(int, int, int)>();
        foreach (var x in new[] { 0, 90, 180, 270 })
            foreach (var y in new[] { 0, 90, 180, 270 })
                foreach (var z in new[] { 0, 90, 180, 270 })
                {
                    var m = Rotation((x, y, z));
                    if (seen.Any(s => Close(s, m))) continue;
                    seen.Add(m);
                    list.Add((x, y, z));
                }
        return list;

        static bool Close(Matrix4x4 a, Matrix4x4 b) =>
            Math.Abs(a.M11 - b.M11) + Math.Abs(a.M12 - b.M12) + Math.Abs(a.M13 - b.M13) + Math.Abs(a.M21 - b.M21) + Math.Abs(a.M22 - b.M22)
            + Math.Abs(a.M23 - b.M23) + Math.Abs(a.M31 - b.M31) + Math.Abs(a.M32 - b.M32) + Math.Abs(a.M33 - b.M33) < 1e-3;
    }

    /// <summary>The rotation matrix (row vectors, as System.Numerics) of degrees about X, then Y, then Z.</summary>
    public static Matrix4x4 Rotation((int X, int Y, int Z) r) =>
        Matrix4x4.CreateRotationX(Rad(r.X)) * Matrix4x4.CreateRotationY(Rad(r.Y)) * Matrix4x4.CreateRotationZ(Rad(r.Z));

    private static float Rad(int degrees) => degrees * MathF.PI / 180;

    /// <summary>The axis rotation that makes the variant's extents and centroid offset closest to the primary's (ties: the identity).</summary>
    internal static (int X, int Y, int Z) Align(Shape variant, Shape primary)
    {
        var best = AxisRotations[0];
        var bestCost = double.MaxValue;
        foreach (var r in AxisRotations)
        {
            var m = Rotation(r);
            var extents = Vector3.Abs(Vector3.TransformNormal(variant.Extents, m));
            var offset = Vector3.TransformNormal(variant.Offset, m);
            var cost = (extents - primary.Extents).Length() + (offset - primary.Offset).Length();
            if (cost < bestCost - 1e-4)
            {
                best = r;
                bestCost = cost;
            }
        }
        return best;
    }
}
