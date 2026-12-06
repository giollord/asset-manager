using AssetManager.Core.Domain;
using AssetManager.Shared.Components;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor.Services;

namespace AssetManager.Tests.Ui;

/// <summary>Design D10: a model card hands its primary ring to cardTurntable.js on the first pointer entry.</summary>
public class CardTurntableTests : BunitContext
{
    private const string Module = "./_content/AssetManager.Shared/js/cardTurntable.js";
    private static readonly string[] Ring = [.. Enumerable.Range(0, 8).Select(i => $"data:image/webp;base64,view{i}")];

    private IRenderedComponent<AssetCard> Card(AssetType type, Func<long, Task<IReadOnlyList<string>>> views, bool spin = false)
    {
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;
        return Render<AssetCard>(p => p
            .Add(c => c.AssetId, 7).Add(c => c.Name, "crate").Add(c => c.Type, type)
            .Add(c => c.PreviewUrl, _ => Task.FromResult<string?>("data:image/webp;base64,thumb"))
            .Add(c => c.ModelViews, views)
            .Add(c => c.Spin, spin));
    }

    [Fact]
    public void First_entry_attaches_the_ring_once_and_later_entries_do_not_reload_it()
    {
        var module = JSInterop.SetupModule(Module);
        module.SetupVoid("attach", _ => true).SetVoidResult();
        var loads = 0;
        var card = Card(AssetType.Model3D, _ => { loads++; return Task.FromResult<IReadOnlyList<string>>(Ring); });

        card.Find(".asset-card-body").TriggerEvent("onmouseenter", new MouseEventArgs());
        card.Find(".asset-card-body").TriggerEvent("onmouseleave", new MouseEventArgs());
        card.Find(".asset-card-body").TriggerEvent("onmouseenter", new MouseEventArgs());

        var attach = module.VerifyInvoke("attach"); // exactly once
        Assert.Equal(Ring, Assert.IsAssignableFrom<IEnumerable<string>>(attach.Arguments[2]));
        Assert.Equal(700, attach.Arguments[3]);
        Assert.Equal(1, loads);
        // The card keeps rendering its thumbnail: the JS swaps the image's source itself.
        Assert.Equal("data:image/webp;base64,thumb", card.Find(".asset-card-image").GetAttribute("src"));
    }

    [Fact]
    public void Space_spin_cycles_the_ring_and_stops()
    {
        var module = JSInterop.SetupModule(Module);
        module.SetupVoid("attach", _ => true).SetVoidResult();
        module.SetupVoid("spin", _ => true).SetVoidResult();
        var card = Card(AssetType.Model3D, _ => Task.FromResult<IReadOnlyList<string>>(Ring));

        card.Render(p => p.Add(c => c.Spin, true));
        card.Render(p => p.Add(c => c.Spin, false));

        module.VerifyInvoke("attach");
        Assert.Equal([true, false], module.Invocations["spin"].Select(i => (bool)i.Arguments[1]!));
    }

    [Fact]
    public void Animation_clip_shows_its_animated_preview_while_the_pointer_is_on_the_card()
    {
        var card = Card(AssetType.Animation, _ => Task.FromResult<IReadOnlyList<string>>(["data:image/webp;base64,anim"]));

        card.Find(".asset-card-body").TriggerEvent("onmouseenter", new MouseEventArgs());
        Assert.Equal("data:image/webp;base64,anim", card.Find(".asset-card-animation").GetAttribute("src"));

        card.Find(".asset-card-body").TriggerEvent("onmouseleave", new MouseEventArgs());
        Assert.Empty(card.FindAll(".asset-card-animation"));
    }

    [Fact]
    public void A_single_render_is_not_a_turntable()
    {
        var module = JSInterop.SetupModule(Module);
        var card = Card(AssetType.Model3D, _ => Task.FromResult<IReadOnlyList<string>>([Ring[0]]));

        card.Find(".asset-card-body").TriggerEvent("onmouseenter", new MouseEventArgs());

        Assert.Empty(module.Invocations["attach"]);
    }
}
