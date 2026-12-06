using AssetManager.Core.Domain;
using AssetManager.Processing.Handlers;
using AssetManager.Processing.Import;
using AssetManager.Processing.Settings;
using AssetManager.Shared.Components;
using AssetManager.Tests.Import;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace AssetManager.Tests.Ui;

/// <summary>Spec model-variants "Choosing a variant in the viewer" (design D13).</summary>
public sealed class FormatVariantUiTests : BunitContext
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    public async Task Viewer_starts_with_the_primary_and_switches_to_another_format()
    {
        await using var kit = await ImportKit.CreateAsync();
        FormatVariantTests.KenneyPack(kit.Catalog.Dir, "Roads");
        await kit.CatalogAsync(new ImportRequest([Path.Combine(kit.Catalog.Dir.Path, "Roads")], Depth: AiDepth.None));
        Asset asset;
        await using (var db = kit.Catalog.Db()) asset = await db.Assets.Include(a => a.Files).SingleAsync(a => a.Type == AssetType.Model3D, Ct);
        var obj = asset.Files.Single(f => f.Extension == ".obj");
        Services.AddMudServices();
        Services.AddSingleton(kit.Store);
        Services.AddSingleton(kit.Previews);
        Services.AddLogging();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var renderer = JSInterop.SetupModule("./_content/AssetManager.Shared/js/modelRenderer.js");
        var viewerJs = renderer.SetupModule("createViewer", _ => true);
        viewerJs.SetupVoid("dispose", _ => true).SetVoidResult();
        var popovers = Render<MudPopoverProvider>();

        var viewer = Render<ModelViewer>(p => p.Add(x => x.AssetId, asset.Id));

        viewer.WaitForAssertion(() => Assert.Contains("GLB", viewer.Find("#viewer-format").TextContent), TimeSpan.FromSeconds(10));
        await viewer.InvokeAsync(() => viewer.FindComponents<MudMenu>().Single(m => m.Instance.UserAttributes.GetValueOrDefault("id") as string == "viewer-format")
            .Instance.OpenMenuAsync(new MouseEventArgs()));
        Assert.Equal(["GLB (primary)", "FBX", "OBJ"], popovers.FindAll("[id^=viewer-format-]").Select(i => i.TextContent.Trim()));
        popovers.Find($"#viewer-format-{obj.Id}").Click();

        viewer.WaitForAssertion(() => Assert.Contains("OBJ", viewer.Find("#viewer-format").TextContent), TimeSpan.FromSeconds(10));
        Assert.Equal(2, renderer.Invocations["createViewer"].Count);
        Assert.Single(viewerJs.Invocations["dispose"]); // the GLB's viewer was let go
        // The same orientation for both formats (the alignment is baked into the variant's model).
        Assert.Equal(renderer.Invocations["createViewer"][0].Arguments[3]!.ToString(), renderer.Invocations["createViewer"][1].Arguments[3]!.ToString());
    }
}
