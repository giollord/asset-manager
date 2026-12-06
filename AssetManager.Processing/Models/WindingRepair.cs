using System.Numerics;
using Assimp;

namespace AssetManager.Processing.Models;

/// <summary>
/// Repairs concave polygons that a converter split into a fan (design D8 of usability-and-3d-fixes). Old <c>obj2gltf</c>
/// versions (Kenney's glTF road tiles) triangulated every OBJ face as a fan from its first corner: for a concave face some
/// triangles stick out of the face and others, wound backwards, "subtract" them again. Drawn double-sided they show as dark
/// strips and as faces overlapping their neighbours; drawn single-sided the face has holes and extra pieces.
/// <para>
/// A triangle whose winding disagrees with its own vertex normals marks such a face. Its plane's triangles are replaced by
/// a triangulation of the region they actually enclose: opposite directed edges cancel, the remaining edges are the
/// outline, and the outline is ear-clipped. Faces without a reversed triangle are left exactly as they are.
/// </para>
/// </summary>
public static class WindingRepair
{
    /// <summary>Triangles whose winding disagrees with their vertex normals, over the whole scene.</summary>
    public static int CountReversed(Scene scene) =>
        scene.Meshes.Where(m => m.HasNormals).Sum(m => m.Faces.Count(f => f.IndexCount == 3 && Reversed(m, f)));

    /// <summary>Repairs every mesh; returns how many planar groups were re-triangulated.</summary>
    public static int Repair(Scene scene)
    {
        var repaired = 0;
        foreach (var mesh in scene.Meshes.Where(m => m.HasNormals && m.PrimitiveType.HasFlag(PrimitiveType.Triangle)))
            repaired += Repair(mesh);
        return repaired;
    }

    private static bool Reversed(Mesh mesh, Face f)
    {
        var (a, b, c) = (mesh.Vertices[f.Indices[0]], mesh.Vertices[f.Indices[1]], mesh.Vertices[f.Indices[2]]);
        var geometric = Vector3.Cross(b - a, c - a);
        if (geometric.LengthSquared() < 1e-12f) return false;
        var n = mesh.Normals[f.Indices[0]] + mesh.Normals[f.Indices[1]] + mesh.Normals[f.Indices[2]];
        return Vector3.Dot(Vector3.Normalize(geometric), n) < -1e-4f;
    }

    private const float Quantum = 1e-4f;

    private static (long, long, long) Key(Vector3 v) =>
        ((long)MathF.Round(v.X / Quantum), (long)MathF.Round(v.Y / Quantum), (long)MathF.Round(v.Z / Quantum));

    private static int Repair(Mesh mesh)
    {
        var faces = mesh.Faces;
        if (!faces.Any(f => f.IndexCount == 3 && Reversed(mesh, f))) return 0;

        // Group the triangles by plane: the averaged vertex normal (the face's normal for flat faces) and the distance.
        var groups = new Dictionary<(int, int, int, long), List<int>>();
        for (var i = 0; i < faces.Count; i++)
        {
            var f = faces[i];
            if (f.IndexCount != 3) continue;
            var n = mesh.Normals[f.Indices[0]] + mesh.Normals[f.Indices[1]] + mesh.Normals[f.Indices[2]];
            if (n.LengthSquared() < 1e-12f) continue;
            n = Vector3.Normalize(n);
            var d = Vector3.Dot(n, mesh.Vertices[f.Indices[0]]);
            var key = ((int)MathF.Round(n.X * 1000), (int)MathF.Round(n.Y * 1000), (int)MathF.Round(n.Z * 1000), (long)MathF.Round(d / 1e-3f));
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add(i);
        }

        var replace = new Dictionary<int, List<Face>?>(); // first face of a repaired group → its new faces; others → null
        var repaired = 0;
        foreach (var group in groups.Values)
        {
            if (!group.Any(i => Reversed(mesh, faces[i]))) continue;
            var normal = Vector3.Normalize(group.Aggregate(Vector3.Zero, (s, i) => s + mesh.Normals[faces[i].Indices[0]]));
            var triangles = Retriangulate(mesh, group.Select(i => faces[i]).ToList(), normal);
            if (triangles is null) continue; // an outline this cannot handle (a hole, a pinch): keep the original faces
            replace[group[0]] = triangles;
            foreach (var i in group.Skip(1)) replace[i] = null;
            repaired++;
        }
        if (repaired == 0) return 0;

        var result = new List<Face>(faces.Count);
        for (var i = 0; i < faces.Count; i++)
        {
            if (!replace.TryGetValue(i, out var instead)) result.Add(faces[i]);
            else if (instead is not null) result.AddRange(instead);
        }
        faces.Clear();
        faces.AddRange(result);
        return repaired;
    }

    /// <summary>The group's enclosed region as triangles over the existing vertices; null when the outline is not simple loops.</summary>
    private static List<Face>? Retriangulate(Mesh mesh, List<Face> group, Vector3 normal)
    {
        // One representative vertex index per position: the fan's triangles share corners but not always indices.
        var rep = new Dictionary<(long, long, long), int>();
        int Rep(int index) => rep.TryGetValue(Key(mesh.Vertices[index]), out var r) ? r : rep[Key(mesh.Vertices[index])] = index;

        // Directed edges in each triangle's own winding: whatever ears a clipper cut (even reflex ones, which lie outside
        // the face and come out wound backwards), the inner edges cancel and the face's outline remains.
        var edges = new Dictionary<(int, int), int>();
        void AddEdge(int a, int b)
        {
            if (a == b) return;
            if (edges.TryGetValue((b, a), out var back)) { if (back == 1) edges.Remove((b, a)); else edges[(b, a)] = back - 1; return; }
            edges[(a, b)] = edges.GetValueOrDefault((a, b)) + 1;
        }
        foreach (var f in group)
        {
            int a = Rep(f.Indices[0]), b = Rep(f.Indices[1]), c = Rep(f.Indices[2]);
            var (pa, pb, pc) = (mesh.Vertices[a], mesh.Vertices[b], mesh.Vertices[c]);
            var signed = Vector3.Dot(Vector3.Cross(pb - pa, pc - pa), normal);
            if (MathF.Abs(signed) < 1e-10f) continue; // degenerate
            AddEdge(a, b); AddEdge(b, c); AddEdge(c, a);
        }
        if (edges.Values.Any(n => n != 1)) return null; // overlapping faces count twice: not a fan artefact

        // Trace the outline into loops; a vertex with two ways out (a pinch) is not handled.
        var next = new Dictionary<int, int>();
        foreach (var (a, b) in edges.Keys)
        {
            if (next.ContainsKey(a)) return null;
            next[a] = b;
        }
        var (u, v) = Basis(normal);
        var result = new List<Face>();
        var seen = new HashSet<int>();
        var loops = new List<List<Vector2>>();
        foreach (var start in next.Keys)
        {
            if (seen.Contains(start)) continue;
            var loop = new List<int>();
            for (var at = start; seen.Add(at); at = next.TryGetValue(at, out var n) ? n : -1)
            {
                if (at < 0) return null;
                loop.Add(at);
            }
            if (loop[0] != start || !next.TryGetValue(loop[^1], out var close) || close != start) return null;
            var points = loop.Select(i => new Vector2(Vector3.Dot(mesh.Vertices[i], u), Vector3.Dot(mesh.Vertices[i], v))).ToList();
            // A face wound against its normals (the whole face, not single ears) is turned to face the normal.
            if (SignedArea(points) < 0) { loop.Reverse(); points.Reverse(); }
            // A loop inside another is a hole, which ear clipping of single loops cannot do.
            if (loops.Any(l => Inside(l, points[0]) || Inside(points, l[0]))) return null;
            loops.Add(points);
            var tris = EarClip(points);
            if (tris is null) return null;
            foreach (var (a, b, c) in tris) result.Add(new Face([loop[a], loop[b], loop[c]]));
        }
        return result;
    }

    /// <summary>An orthonormal basis of the plane, oriented so counter-clockwise in 2D is counter-clockwise about the normal.</summary>
    private static (Vector3 U, Vector3 V) Basis(Vector3 n)
    {
        var helper = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(helper, n));
        var v = Vector3.Cross(n, u);
        return (u, v);
    }

    private static float SignedArea(IReadOnlyList<Vector2> p)
    {
        var s = 0f;
        for (var i = 0; i < p.Count; i++) { var (a, b) = (p[i], p[(i + 1) % p.Count]); s += a.X * b.Y - b.X * a.Y; }
        return s / 2;
    }

    private static bool Inside(IReadOnlyList<Vector2> poly, Vector2 p)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) &&
                p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X)
                inside = !inside;
        return inside;
    }

    private static float Cross(Vector2 a, Vector2 b, Vector2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    /// <summary>Ear clipping of a counter-clockwise simple polygon; collinear corners are allowed.</summary>
    private static List<(int, int, int)>? EarClip(IReadOnlyList<Vector2> p)
    {
        var idx = Enumerable.Range(0, p.Count).ToList();
        var tris = new List<(int, int, int)>();
        var guard = 0;
        while (idx.Count > 3)
        {
            if (++guard > p.Count * p.Count + 10) return null;
            var clipped = false;
            for (var i = 0; i < idx.Count; i++)
            {
                int a = idx[(i + idx.Count - 1) % idx.Count], b = idx[i], c = idx[(i + 1) % idx.Count];
                var area = Cross(p[a], p[b], p[c]);
                if (area <= 1e-9f)
                {
                    // A collinear corner adds no area: drop it.
                    if (MathF.Abs(area) <= 1e-9f) { idx.RemoveAt(i); clipped = true; break; }
                    continue; // reflex
                }
                var inside = false;
                foreach (var o in idx)
                {
                    if (o == a || o == b || o == c || p[o] == p[a] || p[o] == p[b] || p[o] == p[c]) continue;
                    if (Cross(p[a], p[b], p[o]) >= -1e-9f && Cross(p[b], p[c], p[o]) >= -1e-9f && Cross(p[c], p[a], p[o]) >= -1e-9f) { inside = true; break; }
                }
                if (inside) continue;
                tris.Add((a, b, c));
                idx.RemoveAt(i);
                clipped = true;
                break;
            }
            if (!clipped) return null;
        }
        if (idx.Count == 3 && Cross(p[idx[0]], p[idx[1]], p[idx[2]]) > 1e-9f) tris.Add((idx[0], idx[1], idx[2]));
        return tris;
    }
}
