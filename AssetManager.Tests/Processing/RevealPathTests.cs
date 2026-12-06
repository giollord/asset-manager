using AssetManager.Core.Domain;
using AssetManager.Tests.Data;

namespace AssetManager.Tests.Processing;

/// <summary>Specs "Show in Explorer" and "Copy the full path" (design D16).</summary>
public class RevealPathTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool ZipOnly(string extension) => extension == ".zip";

    [Fact]
    public void Plain_file_is_selected_itself()
    {
        Assert.Equal(@"E:\Packs\tree.fbx", LocationPaths.RevealTarget(@"E:\Packs\tree.fbx", [], ZipOnly));
        Assert.Equal(@"E:\Packs\tree.fbx", LocationPaths.Full(@"E:\Packs\tree.fbx", []));
    }

    [Fact]
    public void File_inside_a_zip_is_selected_inside_it()
    {
        Assert.Equal(@"E:\Packs\Pack.zip\Models\tree.fbx", LocationPaths.RevealTarget(@"E:\Packs\Pack.zip", ["Models/tree.fbx"], ZipOnly));
        // A format Explorer does not browse (no shell folder registered): the archive itself.
        Assert.Equal(@"E:\Packs\Pack.7z", LocationPaths.RevealTarget(@"E:\Packs\Pack.7z", ["Models/tree.fbx"], ZipOnly));
        Assert.Equal(@"E:\Packs\Pack.7z\Models\tree.fbx", LocationPaths.RevealTarget(@"E:\Packs\Pack.7z", ["Models/tree.fbx"], e => e is ".zip" or ".7z"));
    }

    [Fact]
    public void Package_inside_a_zip_is_selected_in_the_zip()
    {
        string[] inner = ["Unity package/roadPack_unity.unitypackage", "Assets/3D Road Tiles/roadTile_242.obj"];

        Assert.Equal(@"E:\Kenney\road-tiles.zip\Unity package\roadPack_unity.unitypackage", LocationPaths.RevealTarget(@"E:\Kenney\road-tiles.zip", inner, ZipOnly));
        Assert.Equal(@"E:\Kenney\road-tiles.zip\Unity package\roadPack_unity.unitypackage\Assets\3D Road Tiles\roadTile_242.obj",
            LocationPaths.Full(@"E:\Kenney\road-tiles.zip", inner));
        // A zip inside the zip cannot be opened by Explorer either: the inner zip is selected.
        Assert.Equal(@"E:\a.zip\b.zip", LocationPaths.RevealTarget(@"E:\a.zip", ["b.zip", "c.png"], ZipOnly));
    }

    [Fact]
    public async Task Detached_drive_cannot_be_revealed_but_its_path_is_known()
    {
        await using var c = await TestCatalog.CreateAsync();
        using var kit = new ProcessingKit(c.Store);
        var zip = Path.Combine(kit.Dir.Path, "Packs", "Pack.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        await File.WriteAllBytesAsync(zip, [0x50, 0x4b, 5, 6], Ct);
        kit.Volumes.Mount("VOL00001", "Assets", kit.Dir.Path);
        var location = new Location("VOL00001", @"Packs\Pack.zip", ["Models/tree.fbx"]);
        await using (var db = c.Db())
        {
            db.Volumes.Add(new Volume { Id = "VOL00001", Label = "Assets", LastRoot = kit.Dir.Path + "\\" });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(Path.Combine(zip, "Models", "tree.fbx"), ((ILocationResolver)kit.Resolver).RevealTarget(location, ZipOnly));
        Assert.Equal(Path.Combine(zip, "Models", "tree.fbx"), await kit.Resolver.FullPathAsync(location, Ct));

        kit.Volumes.Detach("VOL00001");

        Assert.Null(((ILocationResolver)kit.Resolver).RevealTarget(location, ZipOnly));
        Assert.Equal(Path.Combine(zip, "Models", "tree.fbx"), await kit.Resolver.FullPathAsync(location, Ct)); // where it was last seen
        Assert.Null(await kit.Resolver.FullPathAsync(new Location("NEVERSEEN", @"x.zip", ["y.png"]), Ct));
    }
}
