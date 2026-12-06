using AssetManager.Core.Domain;
using AssetManager.Core.Settings;
using AssetManager.Data.Services;
using AssetManager.Processing.Handlers;
using AssetManager.Processing.Settings;
using AssetManager.Shared.Components;
using AssetManager.Tests.Data;
using AssetManager.Tests.Processing;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace AssetManager.Tests.Ui;

/// <summary>Spec model-viewer "Geometry/Colour/Face side view mode" and "View modes persist" (design D11).</summary>
public sealed class ModelViewerModeTests : BunitContext
{
    private const string Renderer = "./_content/AssetManager.Shared/js/modelRenderer.js";

    /// <summary>A model whose original (a Kenney tile) is on an attached drive.</summary>
    private static async Task<long> AttachedModelAsync(TestCatalog c, ProcessingKit kit)
    {
        kit.Volumes.Mount("VOL00001", "Assets", kit.Dir.Path);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Kenney", "roadTile_242.gltf"), Path.Combine(kit.Dir.Path, "roadTile_242.gltf"));
        var src = await TestData.SourceAsync(c, 1, s => s.Location = new Location("VOL00001", ""),
            _ => new Asset { Name = "roadTile_242", Type = AssetType.Model3D, Model = new ModelMetadata() });
        var id = src.Assets[0].Id;
        await using var db = c.Db();
        db.AssetFiles.Add(new AssetFile
        {
            AssetId = id, Role = FileRole.Primary, Location = new Location("VOL00001", "roadTile_242.gltf"),
            RelativePath = "roadTile_242.gltf", FileName = "roadTile_242.gltf", Extension = ".gltf", Size = 22550,
        });
        await db.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        return id;
    }

    [Fact]
    public async Task Modes_from_the_settings_are_used_and_a_change_is_applied_and_kept()
    {
        await using var c = await TestCatalog.CreateAsync();
        using var kit = new ProcessingKit(c.Store);
        var id = await AttachedModelAsync(c, kit);
        var settings = new JsonAppSettingsStore(Path.Combine(c.Dir.Path, "settings.json"));
        settings.Update(s => (s.ViewerGeometry, s.ViewerColor) = (ViewerGeometry.Wireframe, ViewerColor.Gray)); // chosen in an earlier session
        var previewSettings = new PreviewSettings(c.Store);
        Services.AddMudServices();
        Services.AddSingleton<IAppSettingsStore>(settings);
        Services.AddSingleton(c.Store);
        Services.AddSingleton(new PreviewQueries(c.Store));
        Services.AddSingleton(previewSettings);
        Services.AddSingleton(new PreviewService(c.Store, kit.Resolver, new AssetProcessor(new HandlerRegistry([new FallbackHandler()])), previewSettings));
        JSInterop.Mode = JSRuntimeMode.Loose;
        var renderer = JSInterop.SetupModule(Renderer);
        var viewerJs = renderer.SetupModule("createViewer", _ => true);
        viewerJs.SetupVoid("setViewMode", _ => true).SetVoidResult();

        var popovers = Render<MudPopoverProvider>();
        var viewer = Render<ModelViewer>(p => p.Add(x => x.AssetId, id));

        viewer.WaitForAssertion(() => Assert.NotEmpty(viewer.FindAll(".viewer-modes")), TimeSpan.FromSeconds(10));
        var created = renderer.Invocations["createViewer"].Single();
        Assert.Contains("geometry = Wireframe, color = Gray, faces = Both", created.Arguments[3]!.ToString());

        // "Back faces in magenta" from the faces menu.
        await viewer.InvokeAsync(() => viewer.FindComponents<MudMenu>().Single(m => m.Instance.UserAttributes.GetValueOrDefault("id") as string == "viewer-faces")
            .Instance.OpenMenuAsync(new MouseEventArgs()));
        popovers.WaitForElement("#viewer-faces-FrontWithBackChecker").Click();

        viewer.WaitForAssertion(() => Assert.Contains("faces = FrontWithBackChecker", viewerJs.Invocations["setViewMode"].Single().Arguments[0]!.ToString()));
        Assert.Contains("geometry = Wireframe, color = Gray", viewerJs.Invocations["setViewMode"].Single().Arguments[0]!.ToString());
        var kept = new JsonAppSettingsStore(Path.Combine(c.Dir.Path, "settings.json")).Current; // after a restart
        Assert.Equal((ViewerGeometry.Wireframe, ViewerColor.Gray, ViewerFaces.FrontWithBackChecker), (kept.ViewerGeometry, kept.ViewerColor, kept.ViewerFaces));
    }
}
