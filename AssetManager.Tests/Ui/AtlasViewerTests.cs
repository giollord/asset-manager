using AssetManager.Core.Domain;
using AssetManager.Processing.Handlers;
using AssetManager.Processing.Import;
using AssetManager.Processing.Settings;
using AssetManager.Shared.Components;
using AssetManager.Tests.Import;
using AssetManager.Tests.Processing;
using Bunit;
using ImageMagick;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using static AssetManager.Tests.Fixtures.ModelFixtures;

namespace AssetManager.Tests.Ui;

/// <summary>Spec model-viewer "Switchable texture atlases" (design D12).</summary>
public sealed class AtlasViewerTests : BunitContext
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private const string Renderer = "./_content/AssetManager.Shared/js/modelRenderer.js";

    private static void Png(string path, string color)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var img = new MagickImage(new MagickColor(color), 64, 64);
        img.Write(path, MagickFormat.Png);
    }

    /// <summary>A Synty-style pack: a shop textured with atlas _01_A, next to _02_A and _03_A; the viewer is open on the shop.</summary>
    private async Task<(ImportKit Kit, TextureMatcherTests.CandidateRenderer Renders, long ShopId, IRenderedComponent<ModelViewer> Viewer,
        IRenderedComponent<MudPopoverProvider> Popovers, BunitJSModuleInterop ViewerJs)> SetUpAsync()
    {
        var kit = await ImportKit.CreateAsync();
        var pack = Path.Combine(kit.Catalog.Dir.Path, "PolygonCity");
        Write(kit.Catalog.Dir, "PolygonCity/Models/SM_Bld_Shop.fbx", Box(new BoxOptions { Material = "City", DiffuseTexture = "../Textures/PolygonCity_Texture_01_A.png" }), "fbx");
        Png(Path.Combine(pack, "Textures", "PolygonCity_Texture_01_A.png"), "#c04040");
        Png(Path.Combine(pack, "Textures", "PolygonCity_Texture_02_A.png"), "#40c040");
        Png(Path.Combine(pack, "Textures", "PolygonCity_Texture_03_A.png"), "#4040c0");
        await kit.CatalogAsync(new ImportRequest([pack], Depth: AiDepth.None));
        long shopId;
        await using (var db = kit.Catalog.Db()) shopId = await db.Assets.Where(a => a.Name == "SM_Bld_Shop").Select(a => a.Id).SingleAsync(Ct);

        var renders = new TextureMatcherTests.CandidateRenderer();
        var settings = new PreviewSettings(kit.Store);
        var previews = new PreviewService(kit.Store, kit.Processing.Resolver, new AssetProcessor(new HandlerRegistry([new ModelHandler(renders), new FallbackHandler()])), settings);
        Services.AddMudServices();
        Services.AddSingleton(kit.Store);
        Services.AddSingleton(previews);
        Services.AddSingleton(new ModelTextureService(kit.Store, kit.Processing.Resolver, previews, new TextureMatcher(kit.Store, kit.Processing.Resolver, settings)));
        Services.AddLogging();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var viewerJs = JSInterop.SetupModule(Renderer).SetupModule("createViewer", _ => true);
        viewerJs.SetupVoid("setTexture", _ => true).SetVoidResult();

        var popovers = Render<MudPopoverProvider>();
        var viewer = Render<ModelViewer>(p => p.Add(x => x.AssetId, shopId));
        viewer.WaitForAssertion(() => Assert.NotEmpty(viewer.FindAll(".viewer-modes")), TimeSpan.FromSeconds(10));
        return (kit, renders, shopId, viewer, popovers, viewerJs);
    }

    private static async Task PickAsync(IRenderedComponent<ModelViewer> viewer, IRenderedComponent<MudPopoverProvider> popovers, string name)
    {
        await viewer.InvokeAsync(() => viewer.FindComponents<MudMenu>().Single(m => m.Instance.UserAttributes.GetValueOrDefault("id") as string == "viewer-atlas-0")
            .Instance.OpenMenuAsync(new MouseEventArgs()));
        popovers.WaitForAssertion(() => Assert.Contains(popovers.FindAll("[id^=viewer-atlas-0-]"), i => i.TextContent.Contains(name)));
        popovers.FindAll("[id^=viewer-atlas-0-]").Single(i => i.TextContent.Contains(name)).Click();
    }

    [Fact]
    public async Task Switching_shows_another_atlas_without_changing_the_asset()
    {
        var (kit, renders, shopId, viewer, popovers, viewerJs) = await SetUpAsync();
        await using var _ = kit;
        Assert.Contains("PolygonCity_Texture_01_A.png", viewer.Find("#viewer-atlas-0").TextContent);
        Assert.Empty(viewer.FindAll("#viewer-atlas-use-0"));

        await PickAsync(viewer, popovers, "PolygonCity_Texture_02_A.png");

        viewer.WaitForAssertion(() => Assert.Single(viewerJs.Invocations["setTexture"]));
        var call = viewerJs.Invocations["setTexture"].Single();
        Assert.Equal(["City"], (IEnumerable<string>)call.Arguments[0]!);
        Assert.Equal("image/png", call.Arguments[2]);
        viewer.WaitForAssertion(() => Assert.Contains("PolygonCity_Texture_02_A.png", viewer.Find("#viewer-atlas-0").TextContent));
        Assert.NotNull(viewer.Find("#viewer-atlas-use-0"));
        // Nothing saved, nothing re-rendered.
        await using var db = kit.Catalog.Db();
        var shop = await db.Assets.Include(a => a.Files).SingleAsync(a => a.Id == shopId, Ct);
        Assert.False(shop.UserEdited.HasFlag(EditedFields.Textures));
        Assert.Contains(shop.Files, f => f.Role == FileRole.Companion && f.FileName == "PolygonCity_Texture_01_A.png");
        Assert.DoesNotContain(shop.Files, f => f.FileName == "PolygonCity_Texture_02_A.png");
        Assert.Empty(renders.Requests);
    }

    [Fact]
    public async Task Use_for_this_model_attaches_the_atlas_and_re_renders()
    {
        var (kit, renders, shopId, viewer, popovers, _) = await SetUpAsync();
        await using var _ = kit;
        await PickAsync(viewer, popovers, "PolygonCity_Texture_03_A.png");
        viewer.WaitForAssertion(() => Assert.NotNull(viewer.Find("#viewer-atlas-use-0")));

        viewer.Find("#viewer-atlas-use-0").Click();

        viewer.WaitForAssertion(() => Assert.Empty(viewer.FindAll("#viewer-atlas-use-0")), TimeSpan.FromSeconds(10));
        Assert.Empty(viewer.FindAll("#viewer-atlas-error"));
        await using var db = kit.Catalog.Db();
        var shop = await db.Assets.Include(a => a.Files).SingleAsync(a => a.Id == shopId, Ct);
        Assert.True(shop.UserEdited.HasFlag(EditedFields.Textures));
        var map = Assert.Single(shop.Files, f => f.Role == FileRole.Companion && f.Slot == "map");
        Assert.Equal(("PolygonCity_Texture_03_A.png", "City", CompanionOrigin.User), (map.FileName, map.Material, map.Origin));
        var rendered = Assert.Single(renders.Requests); // the previews were rendered again, with the new atlas
        Assert.Single(rendered.Textures, t => t.Material == "City" && t.Slot == "map");
    }
}
