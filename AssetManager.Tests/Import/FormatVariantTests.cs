using System.Numerics;
using AssetManager.Core.Domain;
using AssetManager.Processing.Import;
using AssetManager.Processing.Models;
using AssetManager.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using static AssetManager.Tests.Fixtures.ModelFixtures;

namespace AssetManager.Tests.Import;

/// <summary>Spec model-variants "Format variants form one asset" and "One representative variant" (design D13).</summary>
public class FormatVariantTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Kenney(string file) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Kenney", file);

    /// <summary>A Kenney tile as Kenney ships it: GLB, FBX and OBJ (with its .mtl) folders; the FBX optionally turned.</summary>
    internal static void KenneyPack(TempDir dir, string pack, string name = "roadTile_242", Matrix4x4? fbxRoot = null)
    {
        using var model = ModelAnalyzer.Load(Kenney("roadTile_242.gltf"));
        Write(dir, $"{pack}/Models/GLB format/{name}.glb", model.Scene, "glb2");
        if (fbxRoot is { } turn)
            foreach (var mesh in model.Scene.Meshes) // baked into the vertices: exporters may drop a root transform
                for (var i = 0; i < mesh.VertexCount; i++)
                {
                    mesh.Vertices[i] = Vector3.Transform(mesh.Vertices[i], turn);
                    if (mesh.HasNormals) mesh.Normals[i] = Vector3.TransformNormal(mesh.Normals[i], turn);
                }
        Write(dir, $"{pack}/Models/FBX format/{name}.fbx", model.Scene, "fbx");
        var obj = Path.Combine(dir.Path, pack, "Models", "OBJ format");
        Directory.CreateDirectory(obj);
        File.WriteAllText(Path.Combine(obj, name + ".obj"), File.ReadAllText(Kenney("roadTile_242.obj")).Replace("roadTile_242.mtl", name + ".mtl"));
        File.Copy(Kenney("roadTile_242.mtl"), Path.Combine(obj, name + ".mtl"));
    }

    private static async Task<List<Asset>> ModelsAsync(ImportKit kit)
    {
        await using var db = kit.Catalog.Db();
        return await db.Assets.Include(a => a.Files).Include(a => a.Source).Where(a => a.Type == AssetType.Model3D).OrderBy(a => a.Id).ToListAsync(Ct);
    }

    [Fact]
    public async Task Kenney_pack_in_three_formats_is_one_asset()
    {
        await using var kit = await ImportKit.CreateAsync();
        KenneyPack(kit.Catalog.Dir, "Roads");

        await kit.CatalogAsync(new ImportRequest([Path.Combine(kit.Catalog.Dir.Path, "Roads")], Depth: AiDepth.None));

        var asset = Assert.Single(await ModelsAsync(kit));
        Assert.Equal("roadTile_242", asset.Name);
        Assert.Equal("Models/GLB format/roadTile_242.glb", asset.PrimaryFile!.RelativePath);
        var variants = asset.Files.Where(f => f.Role == FileRole.Variant).OrderBy(f => f.Extension).ToList();
        Assert.Equal([".fbx", ".obj"], variants.Select(f => f.Extension));
        Assert.All(variants, v => Assert.Equal((0, 0, 0), (v.AlignRotX, v.AlignRotY, v.AlignRotZ)));
        var mtl = Assert.Single(asset.Files, f => f.Extension == ".mtl");
        Assert.Equal(FileRole.Companion, mtl.Role);
        Assert.Equal(variants.Single(v => v.Extension == ".obj").Id, mtl.VariantOfFileId);
        Assert.False(mtl.OfPrimary);
    }

    [Fact]
    public async Task Same_name_with_different_geometry_stays_separate()
    {
        await using var kit = await ImportKit.CreateAsync();
        var dir = kit.Catalog.Dir;
        Write(dir, "Nature/Forest/Tree.fbx", Box(new BoxOptions { Size = new Vector3(1, 4, 1) }), "fbx");
        Write(dir, "Nature/Desert/Tree.obj", Box(new BoxOptions { Size = new Vector3(2, 1, 2) }), "obj");

        await kit.CatalogAsync(new ImportRequest([Path.Combine(dir.Path, "Nature")], Depth: AiDepth.None));

        var models = await ModelsAsync(kit);
        Assert.Equal(2, models.Count);
        Assert.All(models, m => Assert.DoesNotContain(m.Files, f => f.Role == FileRole.Variant));
    }

    [Fact]
    public async Task Variants_are_grouped_only_within_one_source()
    {
        await using var kit = await ImportKit.CreateAsync();
        KenneyPack(kit.Catalog.Dir, "PackA");
        KenneyPack(kit.Catalog.Dir, "PackB");

        await kit.CatalogAsync(new ImportRequest([Path.Combine(kit.Catalog.Dir.Path, "PackA"), Path.Combine(kit.Catalog.Dir.Path, "PackB")], Depth: AiDepth.None, IncludeDuplicates: true));

        var models = await ModelsAsync(kit);
        Assert.Equal(2, models.Count);
        Assert.NotEqual(models[0].SourceId, models[1].SourceId);
        Assert.All(models, m => Assert.Equal(2, m.Files.Count(f => f.Role == FileRole.Variant)));
    }

    /// <summary>Scenario "STL and FBX": the FBX represents the asset.</summary>
    [Fact]
    public async Task Fbx_is_the_primary_over_stl()
    {
        await using var kit = await ImportKit.CreateAsync();
        var dir = kit.Catalog.Dir;
        Write(dir, "Props/Crate.stl", Box(new BoxOptions { Size = new Vector3(1, 2, 3) }), "stl");
        Write(dir, "Props/Crate.fbx", Box(new BoxOptions { Size = new Vector3(1, 2, 3) }), "fbx");

        await kit.CatalogAsync(new ImportRequest([Path.Combine(dir.Path, "Props")], Depth: AiDepth.None));

        var asset = Assert.Single(await ModelsAsync(kit));
        Assert.Equal(".fbx", asset.PrimaryFile!.Extension);
        Assert.Equal(".stl", Assert.Single(asset.Files, f => f.Role == FileRole.Variant).Extension);
    }

    /// <summary>Spec "Variants and duplicates", scenario "Re-import the same pack": the group is skipped as one item.</summary>
    [Fact]
    public async Task Reimporting_the_same_pack_skips_the_groups()
    {
        await using var kit = await ImportKit.CreateAsync();
        KenneyPack(kit.Catalog.Dir, "Roads");
        KenneyPack(kit.Catalog.Dir, "Roads", "roadTile_250"); // a second model in the pack (same geometry, another name)
        var pack = Path.Combine(kit.Catalog.Dir.Path, "Roads");
        await kit.CatalogAsync(new ImportRequest([pack], Depth: AiDepth.None));
        Assert.Equal(2, (await ModelsAsync(kit)).Count);

        var second = await kit.CatalogAsync(new ImportRequest([pack], Depth: AiDepth.None));

        var models = await ModelsAsync(kit);
        Assert.Equal(2, models.Count); // nothing added, no stray variant became an asset
        Assert.All(models, m => Assert.Equal(2, m.Files.Count(f => f.Role == FileRole.Variant)));
        var results = (await kit.Results.LoadAsync(second, Ct))!;
        var skips = results.Sources.SelectMany(s => s.Skips).Where(s => s.Kind == SkipKind.Duplicate).Select(s => s.Path).Order().ToList();
        Assert.Equal(["Models/GLB format/roadTile_242.glb", "Models/GLB format/roadTile_250.glb"], skips);
    }

    /// <summary>Scenario "Z-up FBX and Y-up glTF": the FBX variant is aligned to the primary and shown that way.</summary>
    [Fact]
    public async Task Z_up_fbx_variant_aligns_to_the_y_up_gltf_primary()
    {
        await using var kit = await ImportKit.CreateAsync();
        // Exported Z-up: the tile's up (+Y) turned to +Z.
        KenneyPack(kit.Catalog.Dir, "Roads", fbxRoot: Matrix4x4.CreateRotationX(MathF.PI / 2));
        await kit.CatalogAsync(new ImportRequest([Path.Combine(kit.Catalog.Dir.Path, "Roads")], Depth: AiDepth.None));
        var asset = Assert.Single(await ModelsAsync(kit));
        var fbx = asset.Files.Single(f => f.Extension == ".fbx");
        var obj = asset.Files.Single(f => f.Extension == ".obj");
        Assert.Equal((0, 0, 0), (obj.AlignRotX, obj.AlignRotY, obj.AlignRotZ));
        var align = (fbx.AlignRotX, fbx.AlignRotY, fbx.AlignRotZ);
        Assert.NotEqual((0, 0, 0), align);

        var primary = await kit.Previews.ViewerRequestAsync(asset.Id, null, Ct);
        var shown = await kit.Previews.ViewerRequestAsync(asset.Id, fbx.Id, Ct);

        Assert.Equal(fbx.Id, shown.FileId);
        Assert.Equal(primary.Orientation, shown.Orientation); // the asset's orientation applies on top, to every variant
        Assert.Equal(["GLB", "FBX", "OBJ"], primary.Formats.Select(f => f.Format));
        Assert.True(primary.Formats[0].Primary);
        var (a, b) = (Shape(primary.Glb), Shape(shown.Glb));
        Assert.Equal(a.Triangles, b.Triangles);
        Assert.True(Vector3.Distance(a.Extents, b.Extents) < 0.01f, $"extents {a.Extents} vs {b.Extents}");
        Assert.True(Vector3.Distance(a.Offset, b.Offset) < 0.01f, $"centroid {a.Offset} vs {b.Offset}");
    }

    private static VariantGrouper.Shape Shape(byte[] glb)
    {
        using var dir = FixtureBuilder.TempDir();
        var path = Path.Combine(dir.Path, "m.glb");
        File.WriteAllBytes(path, glb);
        using var model = ModelAnalyzer.Load(path);
        return VariantGrouper.Measure(model.Scene)!;
    }
}
