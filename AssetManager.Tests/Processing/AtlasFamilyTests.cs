using AssetManager.Core.Domain;
using AssetManager.Processing.Handlers;
using AssetManager.Processing.Import;
using AssetManager.Tests.Import;
using ImageMagick;
using Microsoft.EntityFrameworkCore;
using AssetManager.Tests.Fixtures;
using static AssetManager.Tests.Fixtures.ModelFixtures;

namespace AssetManager.Tests.Processing;

/// <summary>Design D12: which textures are interchangeable atlases of one family.</summary>
public class AtlasFamilyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("PolygonCity_Texture_01_A.png", "polygoncity_texture")]
    [InlineData("PolygonCity_Texture_02_A.png", "polygoncity_texture")]
    [InlineData("PolygonCity_Texture_03_B.png", "polygoncity_texture")]
    [InlineData("Textures/PolygonFantasy_Texture_1.png", "polygonfantasy_texture")]
    [InlineData("PolygonFantasy_Texture_2.tga", "polygonfantasy_texture")]
    [InlineData("Dungeon_Texture_A.png", "dungeon_texture")]
    [InlineData("T_Character_01_A_Albedo.png", "character")]
    [InlineData("Atlas2.png", "atlas")]
    public void Variant_names_share_a_family(string name, string family) => Assert.Equal(family, TextureNames.AtlasFamily(name));

    [Theory]
    [InlineData("Wall.png")]
    [InlineData("Brick_Wall.png")]
    [InlineData("01.png")]
    [InlineData("A.png")]
    [InlineData("Tile_8x8.png")]
    public void Names_without_a_variant_part_have_no_family(string name) => Assert.Null(TextureNames.AtlasFamily(name));

    [Fact]
    public void Different_packs_are_different_families() =>
        Assert.NotEqual(TextureNames.AtlasFamily("PolygonCity_Texture_01_A.png"), TextureNames.AtlasFamily("PolygonCity_Road_01_A.png"));

    private static void Png(string path, int size, string color)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var img = new MagickImage(new MagickColor(color), (uint)size, (uint)size);
        img.Write(path, MagickFormat.Png);
    }

    /// <summary>Scenarios "Synty colour variants" and "No variants": the viewer request lists same-size atlases of the family.</summary>
    [Fact]
    public async Task Viewer_request_lists_the_interchangeable_atlases()
    {
        await using var kit = await ImportKit.CreateAsync();
        var pack = Path.Combine(kit.Catalog.Dir.Path, "PolygonCity");
        Write(kit.Catalog.Dir, "PolygonCity/Models/SM_Bld_Shop.fbx", Box(new BoxOptions { Material = "City", DiffuseTexture = "../Textures/PolygonCity_Texture_01_A.png" }), "fbx");
        Write(kit.Catalog.Dir, "PolygonCity/Models/SM_Wall.fbx", Box(new BoxOptions { Material = "Wall", DiffuseTexture = "../Textures/Wall.png" }), "fbx");
        foreach (var (name, size) in new[] { ("PolygonCity_Texture_01_A", 64), ("PolygonCity_Texture_02_A", 64), ("PolygonCity_Texture_03_A", 64),
                     ("PolygonCity_Texture_04_A", 32), ("PolygonCity_Road_01_A", 64), ("Wall", 64), ("Wall_Painted", 64) })
            Png(Path.Combine(pack, "Textures", name + ".png"), size, "#a07040");
        await kit.CatalogAsync(new ImportRequest([pack], Depth: AiDepth.None));
        await using var db = kit.Catalog.Db();
        var shop = await db.Assets.SingleAsync(a => a.Name == "SM_Bld_Shop", Ct);
        var wall = await db.Assets.SingleAsync(a => a.Name == "SM_Wall", Ct);

        var request = await kit.Previews.ViewerRequestAsync(shop.Id, Ct);

        var set = Assert.Single(request.Atlases);
        Assert.Equal("City", set.Material);
        Assert.Equal(["PolygonCity_Texture_01_A.png", "PolygonCity_Texture_02_A.png", "PolygonCity_Texture_03_A.png"], set.Choices.Select(c => c.Name));
        Assert.Equal("PolygonCity_Texture_01_A.png", set.Choices.Single(c => c.FileId == set.CurrentFileId).Name);
        var (mime, bytes) = await kit.Previews.TextureAsync(set.Choices[1].FileId, Ct);
        Assert.Equal("image/png", mime);
        Assert.Equal((64u, 64u), (new MagickImageInfo(bytes).Width, new MagickImageInfo(bytes).Height));

        Assert.Empty((await kit.Previews.ViewerRequestAsync(wall.Id, Ct)).Atlases);
    }
}
