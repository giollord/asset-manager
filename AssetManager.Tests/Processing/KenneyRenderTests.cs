using System.Numerics;
using System.Text.Json.Nodes;
using AssetManager.Processing.Models;
using AssetManager.Tests.Fixtures;

namespace AssetManager.Tests.Processing;

/// <summary>
/// Spec asset-previews "Renders match the model file", scenarios "Kenney road tile" and "OBJ colours" (design D8), with
/// Kenney's CC0 road tiles. Their glTF files come from an early <c>obj2gltf</c> that ear-clipped concave faces without the
/// reflex check (slivers over the neighbouring faces, wound backwards) and copied the MTL colours as they were.
/// </summary>
public class KenneyRenderTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Kenney", name);

    private static JsonNode GlbJson(byte[] glb) =>
        JsonNode.Parse(System.Text.Encoding.UTF8.GetString(glb, 20, BitConverter.ToInt32(glb, 12)))!;

    /// <summary>Area per material and facing ("up", "down", "side"), counting each triangle by its winding about its normals.</summary>
    private static Dictionary<string, (double Front, double Back)> Areas(LoadedModel model)
    {
        var areas = new Dictionary<string, (double Front, double Back)>();
        foreach (var mesh in model.Scene.Meshes)
            foreach (var f in mesh.Faces.Where(f => f.IndexCount == 3))
            {
                Vector3 a = mesh.Vertices[f.Indices[0]], b = mesh.Vertices[f.Indices[1]], c = mesh.Vertices[f.Indices[2]];
                var n = Vector3.Normalize(mesh.Normals[f.Indices[0]] + mesh.Normals[f.Indices[1]] + mesh.Normals[f.Indices[2]]);
                var signed = Vector3.Dot(Vector3.Cross(b - a, c - a), n) / 2;
                var key = model.Scene.Materials[mesh.MaterialIndex].Name + (MathF.Abs(n.Y) > 0.9f ? (n.Y > 0 ? " up" : " down") : " side");
                var (front, back) = areas.GetValueOrDefault(key);
                areas[key] = signed >= 0 ? (front + signed, back) : (front, back - signed);
            }
        return areas;
    }

    [Theory]
    [InlineData("roadTile_242", new[] { "Grass", "Stone", "Water" })]
    [InlineData("roadTile_250", new[] { "Asphalt", "Stone" })]
    public void The_gltf_tile_covers_exactly_what_the_obj_covers(string tile, string[] materials)
    {
        Assert.True(WindingRepair.CountReversed(Unrepaired(Fixture(tile + ".gltf"))) > 0); // the file is broken as shipped

        using var gltf = ModelAnalyzer.Load(Fixture(tile + ".gltf"));
        using var obj = ModelAnalyzer.Load(Fixture(tile + ".obj"));

        Assert.True(gltf.RepairedFaces > 0);
        Assert.Equal(0, obj.RepairedFaces); // a correct file is left alone
        Assert.Equal(0, WindingRepair.CountReversed(gltf.Scene));
        var want = Areas(obj);
        var got = Areas(gltf);
        Assert.Equal(want.Keys.Order(), got.Keys.Order());
        foreach (var (key, (front, back)) in want)
        {
            Assert.Equal(0, back);
            Assert.True(Math.Abs(front - got[key].Front) < 1e-3, $"{tile} {key}: {got[key].Front} vs {front}");
            Assert.True(got[key].Back < 1e-6, $"{tile} {key}: {got[key].Back} faces wound backwards");
        }
        Assert.Equal(materials.Order(), got.Keys.Select(k => k[..k.IndexOf(' ')]).Distinct().Order());
    }

    private static Assimp.Scene Unrepaired(string path)
    {
        using var ctx = new Assimp.AssimpContext();
        return ctx.ImportFile(path, Assimp.PostProcessSteps.Triangulate);
    }

    /// <summary>Per-primitive material names and colours in the GLB the renderer gets: the MTL's display colours, made linear.</summary>
    [Theory]
    [InlineData("roadTile_242.obj")]
    [InlineData("roadTile_242.gltf")]
    public void Glb_has_the_mtl_colours_in_linear_space_and_single_sided_materials(string file)
    {
        using var model = ModelAnalyzer.Load(Fixture(file));
        Assert.True(model.SrgbColors);

        var json = GlbJson(model.ToGlb());

        var materials = json["materials"]!.AsArray();
        var used = json["meshes"]!.AsArray().SelectMany(m => m!["primitives"]!.AsArray()).Select(p => materials[p!["material"]!.GetValue<int>()]!).ToList();
        var kd = new Dictionary<string, float[]>
        {
            ["Grass"] = [0.541176f, 0.709804f, 0.286275f], ["Water"] = [0.690196f, 0.843137f, 0.964706f], ["Stone"] = [0.847059f, 0.827451f, 0.749020f],
        };
        Assert.Equal(kd.Keys.Order(), used.Select(m => m["name"]!.GetValue<string>()).Distinct().Order());
        foreach (var m in used)
        {
            var color = m["pbrMetallicRoughness"]!["baseColorFactor"]!.AsArray().Select(v => v!.GetValue<float>()).ToArray();
            var expected = kd[m["name"]!.GetValue<string>()].Select(GlbWriter.SrgbToLinear).ToArray();
            Assert.All(expected.Zip(color), p => Assert.Equal(p.First, p.Second, 4));
            Assert.Null(m["doubleSided"]);
        }
    }

    [Fact]
    public void Gltf_colours_are_linear_unless_obj2gltf_wrote_them()
    {
        using var dir = FixtureBuilder.TempDir();
        var other = Path.Combine(dir.Path, "other.gltf");
        File.WriteAllText(other, """{"asset":{"version":"2.0","generator":"Khronos glTF Blender I/O"}}""");

        Assert.True(ModelAnalyzer.HasSrgbColors(Fixture("roadTile_242.obj")));
        Assert.True(ModelAnalyzer.HasSrgbColors(Fixture("roadTile_242.gltf")));
        Assert.Equal("obj2gltf", ModelAnalyzer.GltfGenerator(Fixture("roadTile_242.gltf")));
        Assert.False(ModelAnalyzer.HasSrgbColors(other));
        Assert.Equal(0.5f, GlbWriter.SrgbToLinear(0.735357f), 3);
    }

    /// <summary>A two-sided material stays two-sided; the renderer draws its back.</summary>
    [Fact]
    public void Double_sided_gltf_materials_stay_double_sided()
    {
        using var dir = FixtureBuilder.TempDir();
        float[] positions = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        var bytes = new byte[positions.Length * 4];
        Buffer.BlockCopy(positions, 0, bytes, 0, bytes.Length);
        var path = Path.Combine(dir.Path, "leaf.gltf");
        File.WriteAllText(path, $$$"""
        {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0}],
         "materials":[{"name":"Leaf","doubleSided":true,"pbrMetallicRoughness":{"baseColorFactor":[0.2,0.5,0.1,1]}}],
         "meshes":[{"primitives":[{"attributes":{"POSITION":0},"material":0}]}],
         "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]}],
         "bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":{{{bytes.Length}}}}],
         "buffers":[{"byteLength":{{{bytes.Length}}},"uri":"data:application/octet-stream;base64,{{{Convert.ToBase64String(bytes)}}}"}]}
        """);
        using var model = ModelAnalyzer.Load(path);

        var leaf = GlbJson(model.ToGlb())["materials"]!.AsArray().Single(m => m!["name"]!.GetValue<string>() == "Leaf")!;

        Assert.True(leaf["doubleSided"]!.GetValue<bool>());
        Assert.Equal(0.5f, leaf["pbrMetallicRoughness"]!["baseColorFactor"]![1]!.GetValue<float>(), 4); // linear glTF factor kept
    }
}
