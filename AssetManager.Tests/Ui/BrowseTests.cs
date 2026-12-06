using AssetManager.AI.Enrichment;
using AssetManager.Core.Domain;
using AssetManager.Core.Jobs;
using AssetManager.Core.Platform;
using AssetManager.Data.Jobs;
using AssetManager.Core.Search;
using AssetManager.Data.Search;
using AssetManager.Data.Services;
using AssetManager.Shared.Components;
using AssetManager.Shared.Pages;
using AssetManager.Shared.Services;
using AssetManager.Tests.Data;
using AssetManager.Tests.Processing;
using AssetManager.Processing.Handlers;
using AssetManager.Processing.Models;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace AssetManager.Tests.Ui;

/// <summary>The Browse page against a real catalog: filters, URL sync, selection and inline audio.</summary>
public class BrowseTests : BunitContext
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private void Use(TestCatalog c)
    {
        var words = new AssetSearchService(c.Store);
        var index = new InMemoryVectorIndex(c.Store);
        Services.AddMudServices();
        Services.AddSingleton(c.Store);
        Services.AddSingleton(words);
        Services.AddSingleton(ImageQueries);
        Services.AddSingleton(new CatalogSearch(c.Store, words, new EmbeddingService(c.Store, index, () => null), index, ImageQueries));
        Services.AddSingleton(new ImageQueryService(new EmbeddingService(c.Store, index, () => null), ImageQueries));
        Services.AddSingleton<ICatalogStatsService>(new CatalogStatsService(c.Store, words) { ComputeOnThreadPool = false });
        Services.AddSingleton(new PreviewQueries(c.Store));
        Services.AddSingleton(new AssetManager.Processing.Settings.PreviewSettings(c.Store));
        Services.AddScoped<PreviewCache>();
        Services.AddSingleton(new AssetDetailsService(c.Store));
        Services.AddSingleton(new MetadataEditService(c.Store));
        Services.AddSingleton(new TagService(c.Store));
        var jobs = new JobQueue(c.Store, [], new ProgressHub());
        Services.AddSingleton<IJobQueue>(jobs);
        Services.AddSingleton(new DeletionService(c.Store));
        Services.AddSingleton(new AssetManager.Processing.Import.ReimportService(jobs));
        Services.AddSingleton(new AssetManager.AI.Enrichment.ReenrichService(c.Store, jobs, new AssetManager.AI.Runtime.AiRuntime(new AssetManager.Core.Settings.JsonAppSettingsStore(Path.Combine(c.Dir.Path, "settings.json")))));
        Services.AddSingleton<IShellService>(Shell);
        Services.AddSingleton<IDragOutService>(new NoDragOut());
        Services.AddSingleton(new DragOutState());
        Services.AddScoped<UiActions>();
        Services.AddLogging();
        JSInterop.Mode = JSRuntimeMode.Loose;
        // The grid measures its width in JS; pretend 4 cards fit per row.
        JSInterop.SetupModule("./_content/AssetManager.Shared/js/browse.js").Setup<int>("observeWidth", _ => true).SetResult(4);
    }

    private sealed class RecordingShell : IShellService
    {
        public List<string> Opened { get; } = [];

        public Task OpenAsync(string path, CancellationToken ct = default)
        {
            Opened.Add(path);
            return Task.CompletedTask;
        }

        public List<string> Revealed { get; } = [];

        public Task RevealAsync(string path, CancellationToken ct = default)
        {
            Revealed.Add(path);
            return Task.CompletedTask;
        }
    }

    private RecordingShell Shell { get; } = new();

    private sealed class NoDragOut : IDragOutService
    {
        public bool IsSupported => false;
    }

    private ImageQueryCache ImageQueries { get; } = new();

    private static async Task SeedAsync(TestCatalog c)
    {
        var src = await TestData.SourceAsync(c, 12, make: i => new Asset { Name = $"a{i:00}", Type = i < 8 ? AssetType.Model3D : AssetType.Audio });
        await using var db = c.Db();
        db.Previews.Add(new PreviewBlob { AssetId = src.Assets[8].Id, Kind = PreviewKind.AudioClip, Mime = "audio/ogg", Bytes = [1, 2, 3] });
        await db.SaveChangesAsync(Ct);
    }

    private IRenderedComponent<Browse> RenderAt(SearchQuery query)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("browse?q=" + query.ToToken());
        return Render<Browse>();
    }

    private IReadOnlyList<IRenderedComponent<AssetCard>> Cards(IRenderedComponent<Browse> page) => page.FindComponents<AssetCard>();

    /// <summary>
    /// Spec "Source filter shows where each source is": sources with the same name (a "Unity Sample" in each of two
    /// Kenney packs) are told apart by their path, and picking one filters by exactly that source.
    /// </summary>
    [Fact]
    public async Task Same_named_sources_are_labelled_by_path_and_each_filters_by_itself()
    {
        await using var c = await TestCatalog.CreateAsync();
        var farm = await TestData.SourceAsync(c, 1, s => s.DisplayName = "kenney_farm");
        var library = await TestData.SourceAsync(c, 1, s => s.DisplayName = "kenney_library");
        var farmSample = await TestData.SourceAsync(c, 2, s => { s.DisplayName = "Unity Sample"; s.ParentSourceId = farm.Id; },
            make: i => new Asset { Name = $"farm_tile{i}", Type = AssetType.Image });
        var librarySample = await TestData.SourceAsync(c, 2, s => { s.DisplayName = "Unity Sample"; s.ParentSourceId = library.Id; },
            make: i => new Asset { Name = $"library_tile{i}", Type = AssetType.Image });
        Use(c);
        var popovers = Render<MudBlazor.MudPopoverProvider>();
        var page = Render<Browse>();
        page.WaitForAssertion(() => Assert.Equal("6 assets", page.Find("#result-count").TextContent));
        var nav = Services.GetRequiredService<NavigationManager>();
        SearchQuery Query() => SearchQuery.FromToken(System.Web.HttpUtility.ParseQueryString(new Uri(nav.Uri).Query)["q"]);
        var select = page.FindComponents<MudBlazor.MudSelect<long?>>()
            .Single(x => x.Instance.UserAttributes.TryGetValue("id", out var id) && (string?)id == "source-filter");

        // Both samples hold the same number of assets, as in the live catalog, so only the path can tell them apart.
        List<AngleSharp.Dom.IElement> SampleItems()
        {
            page.InvokeAsync(() => select.Instance.OpenMenu()).Wait(Ct);
            popovers.WaitForAssertion(() => Assert.NotEmpty(popovers.FindAll(".mud-list-item")));
            return popovers.FindAll(".mud-list-item").Where(e => e.TextContent.Contains("Unity Sample")).ToList();
        }

        var labels = SampleItems().Select(e => e.TextContent.Trim()).ToList();
        Assert.Equal(2, labels.Distinct().Count());
        Assert.Contains(labels, l => l.Contains("kenney_farm › Unity Sample"));
        Assert.Contains(labels, l => l.Contains("kenney_library › Unity Sample"));

        // Tree order: the farm pack's sample is listed first.
        SampleItems()[0].Click();
        page.WaitForAssertion(() => Assert.Equal(farmSample.Id, Query().SourceId));
        page.WaitForAssertion(() => Assert.All(Cards(page), card => Assert.StartsWith("farm_tile", card.Instance.Name)));

        SampleItems()[1].Click();
        page.WaitForAssertion(() => Assert.Equal(librarySample.Id, Query().SourceId));
        page.WaitForAssertion(() => Assert.All(Cards(page), card => Assert.StartsWith("library_tile", card.Instance.Name)));
        Assert.Equal(2, Cards(page).Count);
        Assert.Equal("kenney_library › Unity Sample", page.Find("#source-filter").GetAttribute("value"));
    }

    /// <summary>Spec scenario "Filter from the Sources page": the source in the URL shows in the filter with its path.</summary>
    [Fact]
    public async Task A_source_from_the_url_is_shown_with_its_path()
    {
        await using var c = await TestCatalog.CreateAsync();
        var pack = await TestData.SourceAsync(c, 1, s => s.DisplayName = "kenney_farm");
        var sample = await TestData.SourceAsync(c, 2, s => { s.DisplayName = "Unity Sample"; s.ParentSourceId = pack.Id; });
        Use(c);

        var page = RenderAt(new SearchQuery { SourceId = sample.Id });

        page.WaitForAssertion(() => Assert.Equal("2 assets", page.Find("#result-count").TextContent));
        page.WaitForAssertion(() => Assert.Equal("kenney_farm › Unity Sample", page.Find("#source-filter").GetAttribute("value")));
    }

    [Fact]
    public async Task Filters_show_the_total_and_follow_the_url()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);

        var page = Render<Browse>();
        page.WaitForAssertion(() => Assert.Equal("12 assets", page.Find("#result-count").TextContent));
        PageTitleAssert.TitleInAppBarOnly(page, "Browse");

        page.Find("[data-type=Audio]").Click();
        page.WaitForAssertion(() => Assert.Equal("4 assets", page.Find("#result-count").TextContent));
        page.WaitForAssertion(() => Assert.All(Cards(page), card => Assert.Equal(AssetType.Audio, card.Instance.Type)));

        var uri = new Uri(Services.GetRequiredService<NavigationManager>().Uri);
        var token = System.Web.HttpUtility.ParseQueryString(uri.Query)["q"];
        Assert.Equal([AssetType.Audio], SearchQuery.FromToken(token).Types);

        // Opening that URL (e.g. a dashboard drill-down) restores the same filter.
        var again = RenderAt(new SearchQuery { Types = [AssetType.Model3D] });
        again.WaitForAssertion(() => Assert.Equal("8 assets", again.Find("#result-count").TextContent));
    }

    [Fact]
    public async Task Click_ctrl_shift_and_select_all()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));
        void Click(int i, bool ctrl = false, bool shift = false) =>
            page.FindAll(".asset-card-preview")[i].Click(new MouseEventArgs { CtrlKey = ctrl, ShiftKey = shift });
        IEnumerable<string> Selected() => page.Instance.Selected.Select(id => Cards(page).Single(card => card.Instance.AssetId == id).Instance.Name).Order();

        Click(2);
        Click(5, shift: true);
        page.WaitForAssertion(() => Assert.Equal(["a02", "a03", "a04", "a05"], Selected()));
        Click(9, ctrl: true);
        Click(3, ctrl: true);
        page.WaitForAssertion(() => Assert.Equal(["a02", "a04", "a05", "a09"], Selected()));
        Assert.Equal("4 selected", page.Find("#selected-count").TextContent.Trim());

        Click(7); // a plain click selects only that card
        page.WaitForAssertion(() => Assert.Equal(["a07"], Selected()));

        page.Find("#select-all").Click();
        page.WaitForAssertion(() => Assert.Equal(12, page.Instance.Selected.Count));

        // Escape clears; Ctrl+A on the page (reported by browse.js) selects every asset again.
        await page.InvokeAsync(() => page.Instance.OnShortcut("Escape"));
        page.WaitForAssertion(() => Assert.Empty(page.Instance.Selected));
        await page.InvokeAsync(() => page.Instance.SelectAllFromKeyboard());
        page.WaitForAssertion(() => Assert.Equal(12, page.Instance.Selected.Count));
    }

    /// <summary>Spec "Click on the name", "Ctrl-click on the type line" (design D16): the whole card is the click target.</summary>
    [Fact]
    public async Task Clicks_anywhere_on_a_card_select_it()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));
        IEnumerable<string> Selected() => page.Instance.Selected.Select(id => Cards(page).Single(card => card.Instance.AssetId == id).Instance.Name).Order();

        page.FindAll(".asset-card-preview")[1].Click();
        page.WaitForAssertion(() => Assert.Equal(["a01"], Selected()));
        page.FindAll(".asset-card-preview")[2].Click(new MouseEventArgs { CtrlKey = true });
        page.WaitForAssertion(() => Assert.Equal(["a01", "a02"], Selected()));

        // A click on the name selects only that card, as a click on the preview does.
        page.FindAll(".asset-card-name")[4].Click();
        page.WaitForAssertion(() => Assert.Equal(["a04"], Selected()));

        // Ctrl-click on the type line adds to the selection.
        page.FindAll(".asset-card-preview")[1].Click(new MouseEventArgs { CtrlKey = true });
        page.WaitForAssertion(() => Assert.Equal(["a01", "a04"], Selected()));
        page.FindAll(".asset-card-type")[6].Click(new MouseEventArgs { CtrlKey = true });
        page.WaitForAssertion(() => Assert.Equal(["a01", "a04", "a06"], Selected()));

        // The checkbox toggles that card without also making it the only selected one.
        page.FindAll(".asset-select input")[8].Change(true);
        page.WaitForAssertion(() => Assert.Equal(["a01", "a04", "a06", "a08"], Selected()));
        page.FindAll(".asset-select input")[4].Change(false);
        page.WaitForAssertion(() => Assert.Equal(["a01", "a06", "a08"], Selected()));
        // The checkbox's click stops at the checkbox: bUnit finds no click handler on its way up to the card.
        Assert.Throws<MissingEventHandlerException>(() => page.FindAll(".asset-select input")[8].Click());
        Assert.Equal(["a01", "a06", "a08"], Selected());

        // A double click on the name opens the details.
        page.FindAll(".asset-card-name")[3].DoubleClick();
        page.WaitForAssertion(() => Assert.Equal("a03", page.Find("#details-name").TextContent));
        Assert.Contains("selectable", page.Find("#details-name").ClassList); // the drawer's name stays copyable

        // Spec "Card text not selectable": nothing on a card opts into text selection.
        Assert.Empty(page.FindAll(".asset-card .selectable"));
    }

    [Fact]
    public async Task Select_all_takes_only_the_text_matches()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var page = RenderAt(new SearchQuery { Text = "a0", Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.Equal("10 assets", page.Find("#result-count").TextContent));

        page.Find("#select-all").Click();

        page.WaitForAssertion(() => Assert.Equal("10 selected", page.Find("#selected-count").TextContent.Trim()));
        await using var db = c.Db();
        var names = await db.Assets.Where(a => page.Instance.Selected.Contains(a.Id)).Select(a => a.Name).ToListAsync(Ct);
        Assert.All(names, n => Assert.StartsWith("a0", n));
    }

    [Fact]
    public async Task Audio_card_plays_its_preview_clip_inline()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var module = JSInterop.SetupModule("./_content/AssetManager.Shared/js/browse.js");
        module.Setup<bool>("play", _ => true).SetResult(true);
        var page = RenderAt(new SearchQuery { Types = [AssetType.Audio], Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll(".play-audio").Count));

        page.FindAll(".play-audio")[0].Click();

        var play = JSInterop.Invocations["play"].Single();
        Assert.Equal("data:audio/ogg;base64,AQID", play.Arguments[0]);
        page.WaitForAssertion(() => Assert.Equal("Stop", page.FindAll(".play-audio")[0].GetAttribute("title")));
        await page.InvokeAsync(() => page.Instance.PlaybackEnded());
        page.WaitForAssertion(() => Assert.Equal("Play", page.FindAll(".play-audio")[0].GetAttribute("title")));
    }

    [Fact]
    public async Task Details_edit_persists_as_user_edited_and_tags_can_be_added()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));

        page.FindAll(".asset-card-preview")[0].DoubleClick();
        page.WaitForAssertion(() => Assert.Equal("a00", page.Find("#details-name").TextContent));
        page.Find("#details-edit").Click();
        page.Find("textarea#details-edit-description").Change("A crate with iron bands");
        page.Find("#details-edit-save").Click();
        page.WaitForAssertion(() => Assert.Contains("edited", page.Find("#details-description").TextContent));
        // Spec "Selectable text": the name and description can be copied; UI chrome cannot.
        Assert.Contains("selectable", page.Find("#details-name").ClassList);
        Assert.Contains("selectable", page.Find("#details-description").ClassList);

        var tagInput = page.Find("#asset-details .tag-input input");
        tagInput.Input("wooden");
        tagInput.KeyDown(new KeyboardEventArgs { Key = "Enter" });

        await using var db = c.Db();
        var asset = await db.Assets.Include(a => a.Tags).ThenInclude(t => t.Tag).SingleAsync(a => a.Name == "a00", Ct);
        Assert.Equal("A crate with iron bands", asset.Description);
        Assert.True(asset.UserEdited.HasFlag(EditedFields.Description));
        Assert.Contains(asset.Tags, t => t.Tag.Name == "wooden" && t.Origin == TagOrigin.User);
    }

    [Fact]
    public async Task Details_set_favourite_rating_and_notes()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));

        page.FindAll(".asset-card-preview")[0].DoubleClick();
        page.WaitForAssertion(() => Assert.Equal("a00", page.Find("#details-name").TextContent));
        page.Find("#details-favorite").Click();
        page.FindAll("#details-rating .mud-rating-item")[3].Click(); // the 4th star
        page.Find("textarea#details-notes").Input("use for level 2 rocks");
        page.WaitForElement("#details-notes-save").Click();

        await page.WaitForAssertionAsync(async () =>
        {
            await using var db = c.Db();
            var a = await db.Assets.SingleAsync(x => x.Name == "a00", Ct);
            Assert.Equal((true, 4, "use for level 2 rocks"), (a.Favorite, a.Rating, a.Notes));
        });
        // The card shows the favourite and the rating.
        page.WaitForAssertion(() =>
        {
            var card = Cards(page).Single(x => x.Instance.Name == "a00");
            Assert.True(card.Instance.Favorite);
            Assert.Equal(4, card.Instance.Rating);
        });
    }

    /// <summary>Spec "Fix cell size": a detected 32×32 grid changed to 32×48 is used by the overlay, frame count and viewer, and kept.</summary>
    // ---- Spec model-viewer "Details switch to the live 3D view" (design D15) ----

    /// <summary>A viewer source whose loads finish when the test says so (or fail as "original unavailable").</summary>
    private sealed class GatedViewerSource : AssetManager.Processing.Handlers.IViewerRequestSource
    {
        public Dictionary<long, TaskCompletionSource<ModelRenderRequest>> Loads { get; } = [];
        public List<long> Cancelled { get; } = [];

        public async Task<ModelRenderRequest> ViewerRequestAsync(long assetId, long? fileId, CancellationToken ct = default)
        {
            TaskCompletionSource<ModelRenderRequest> load;
            lock (Loads)
                if (!Loads.TryGetValue(assetId, out load!)) Loads[assetId] = load = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try { return await load.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { lock (Cancelled) Cancelled.Add(assetId); throw; }
        }

        public Task<(string Mime, byte[] Bytes)> TextureAsync(long fileId, CancellationToken ct = default) => Task.FromResult(("image/png", new byte[] { 1 }));

        public void Finish(long assetId) => Loads[assetId].SetResult(
            new ModelRenderRequest([1, 2, 3], [], new ModelOrientation(), 256, [20], 8, 80));

        public void Fail(long assetId) => Loads[assetId].SetException(new OriginalUnavailableException("E:/gone.glb"));
    }

    private readonly List<IDisposable> _disposables = [];

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) foreach (var d in _disposables) d.Dispose();
    }

    private GatedViewerSource UseViewer(TestCatalog c)
    {
        Use(c);
        var kit = new ProcessingKit(c.Store);
        _disposables.Add(kit);
        var previewSettings = new AssetManager.Processing.Settings.PreviewSettings(c.Store);
        var previews = new PreviewService(c.Store, kit.Resolver, new AssetProcessor(new HandlerRegistry([new FallbackHandler()])), previewSettings);
        Services.AddSingleton(new ModelTextureService(c.Store, kit.Resolver, previews, new TextureMatcher(c.Store, kit.Resolver, previewSettings)));
        var source = new GatedViewerSource();
        Services.AddSingleton<AssetManager.Processing.Handlers.IViewerRequestSource>(source);
        JSInterop.SetupModule("./_content/AssetManager.Shared/js/modelRenderer.js").SetupModule("createViewer", _ => true);
        return source;
    }

    private static bool Shown(IRenderedComponent<Browse> page, string id) =>
        page.FindAll(id).SingleOrDefault() is { } e && !(e.GetAttribute("style") ?? "").Contains("display: none");

    [Fact]
    public async Task Details_show_the_renders_then_switch_to_the_loaded_model()
    {
        await using var c = await TestCatalog.CreateAsync();
        var id = await ModelTurntableUiTests.DetachedModelAsync(c);
        var source = UseViewer(c);
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Single(Cards(page)));

        page.Find(".asset-card-preview").DoubleClick();

        // The renders at once, the model loading out of sight.
        page.WaitForAssertion(() => Assert.True(Shown(page, "#details-renders")));
        page.WaitForAssertion(() => Assert.True(source.Loads.ContainsKey(id)));
        Assert.False(Shown(page, "#details-live"));
        Assert.True(page.Find("#details-3d").HasAttribute("disabled"));
        Assert.Equal("Loading the 3D model…", page.Find("#details-3d").GetAttribute("title"));

        source.Finish(id);

        page.WaitForAssertion(() => Assert.True(Shown(page, "#details-live")));
        Assert.False(Shown(page, "#details-renders"));
        Assert.Equal("Renders", page.Find("#details-3d").TextContent.Trim());
    }

    [Fact]
    public async Task Turning_the_renders_first_keeps_them_and_enables_the_3d_button()
    {
        await using var c = await TestCatalog.CreateAsync();
        var id = await ModelTurntableUiTests.DetachedModelAsync(c);
        var source = UseViewer(c);
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Single(Cards(page)));
        page.Find(".asset-card-preview").DoubleClick();
        page.WaitForAssertion(() => Assert.True(source.Loads.ContainsKey(id)));

        page.Find("#details-renders").TriggerEvent("onpointerdown", new PointerEventArgs());
        source.Finish(id);

        page.WaitForAssertion(() => Assert.False(page.Find("#details-3d").HasAttribute("disabled")));
        Assert.True(Shown(page, "#details-renders"));
        Assert.False(Shown(page, "#details-live"));
        Assert.Equal("3D view", page.Find("#details-3d").TextContent.Trim());
        page.Find("#details-3d").Click();
        page.WaitForAssertion(() => Assert.True(Shown(page, "#details-live")));
    }

    [Fact]
    public async Task Unavailable_original_leaves_the_renders_without_an_error()
    {
        await using var c = await TestCatalog.CreateAsync();
        var id = await ModelTurntableUiTests.DetachedModelAsync(c);
        var source = UseViewer(c);
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Single(Cards(page)));
        page.Find(".asset-card-preview").DoubleClick();
        page.WaitForAssertion(() => Assert.True(source.Loads.ContainsKey(id)));

        source.Fail(id);

        page.WaitForAssertion(() => Assert.Equal("The original is not available", page.Find("#details-3d").GetAttribute("title")));
        Assert.True(Shown(page, "#details-renders"));
        Assert.Empty(page.FindAll("#details-live"));
        Assert.Empty(page.FindAll(".model-viewer"));
        Assert.True(page.Find("#details-3d").HasAttribute("disabled"));
    }

    [Fact]
    public async Task A_model_opened_earlier_does_not_replace_the_new_assets_preview()
    {
        await using var c = await TestCatalog.CreateAsync();
        var first = await ModelTurntableUiTests.DetachedModelAsync(c, name: "first");
        var second = await ModelTurntableUiTests.DetachedModelAsync(c, name: "second");
        var source = UseViewer(c);
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Equal(2, Cards(page).Count));

        Cards(page).Single(card => card.Instance.AssetId == first).Find(".asset-card-preview").DoubleClick();
        page.WaitForAssertion(() => Assert.True(source.Loads.ContainsKey(first)));
        Cards(page).Single(card => card.Instance.AssetId == second).Find(".asset-card-preview").DoubleClick();
        page.WaitForAssertion(() => Assert.Equal("second", page.Find("#details-name").TextContent));
        page.WaitForAssertion(() => Assert.True(source.Loads.ContainsKey(second)));

        // The first model's load was abandoned; the second asset still shows its renders while its own model loads.
        page.WaitForAssertion(() => Assert.Contains(first, source.Cancelled));
        Assert.True(Shown(page, "#details-renders"));
        Assert.False(Shown(page, "#details-live"));
        source.Finish(second);
        page.WaitForAssertion(() => Assert.True(Shown(page, "#details-live")));
        Assert.Equal("second", page.Find("#details-name").TextContent);
    }

    /// <summary>Spec model-variants "One set of metadata": one asset, its formats listed, each variant's files labelled.</summary>
    [Fact]
    public async Task Details_list_the_formats_of_a_multi_format_model()
    {
        await using var c = await TestCatalog.CreateAsync();
        var id = await ModelTurntableUiTests.DetachedModelAsync(c, name: "house_type10");
        await using (var db = c.Db())
        {
            var asset = await db.Assets.Include(a => a.Files).SingleAsync(a => a.Id == id, Ct);
            var obj = new AssetFile { Role = FileRole.Variant, RelativePath = "OBJ format/house_type10.obj", FileName = "house_type10.obj", Extension = ".obj", Location = asset.Files[0].Location };
            asset.Files.Add(obj);
            asset.Files.Add(new AssetFile { Role = FileRole.Variant, RelativePath = "FBX format/house_type10.fbx", FileName = "house_type10.fbx", Extension = ".fbx", Location = asset.Files[0].Location });
            asset.Files.Add(new AssetFile { Role = FileRole.Companion, RelativePath = "OBJ format/house_type10.mtl", FileName = "house_type10.mtl", Extension = ".mtl", VariantOf = obj, Location = asset.Files[0].Location });
            await db.SaveChangesAsync(Ct);
        }
        UseViewer(c);
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Single(Cards(page)));

        page.Find(".asset-card-preview").DoubleClick();

        page.WaitForAssertion(() => Assert.Equal("Formats: GLB (shown) · OBJ · FBX", page.Find("#details-formats").TextContent.Trim()));
        var roles = page.FindAll("#details-files .details-file").Select(r => r.QuerySelectorAll("td")[1].TextContent.Trim()).ToList();
        Assert.Equal(["Primary", "Variant (OBJ)", "Companion of OBJ", "Variant (FBX)"], roles);
    }

    /// <summary>Spec model-viewer "Axes indicator while editing orientation": coloured buttons, indicator turned with the model.</summary>
    [Fact]
    public async Task Orientation_buttons_are_axis_coloured_and_turn_the_indicator()
    {
        await using var c = await TestCatalog.CreateAsync();
        await ModelTurntableUiTests.DetachedModelAsync(c);
        Use(c);
        using var kit = new ProcessingKit(c.Store);
        var previewSettings = new AssetManager.Processing.Settings.PreviewSettings(c.Store);
        var previews = new PreviewService(c.Store, kit.Resolver, new AssetProcessor(new HandlerRegistry([new FallbackHandler()])), previewSettings);
        Services.AddSingleton(previews);
        Services.AddSingleton(new ModelTextureService(c.Store, kit.Resolver, previews, new TextureMatcher(c.Store, kit.Resolver, previewSettings)));
        var axes = JSInterop.SetupModule("./_content/AssetManager.Shared/js/axesIndicator.js");
        var indicator = axes.SetupModule("create", _ => true);
        indicator.SetupVoid("setRotation", _ => true).SetVoidResult();
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Single(Cards(page)));

        page.Find(".asset-card-preview").DoubleClick();

        page.WaitForAssertion(() => Assert.NotNull(page.Find("#details-orientation #axes-indicator")));
        foreach (var (axis, color) in new[] { ("X", "#e53935"), ("Y", "#43a047"), ("Z", "#1e88e5") })
            foreach (var dir in new[] { "minus", "plus" })
                Assert.Contains($"color: {color}", page.Find($".rotate-{axis}-{dir}").GetAttribute("style"));
        // The indicator starts from the primary render's viewpoint (ring 1 = 20°, azimuth 1 of 8 = 45°), unrotated.
        page.WaitForAssertion(() => Assert.Single(axes.Invocations["create"]));
        var start = axes.Invocations["create"].Single().Arguments[1]!.ToString()!;
        Assert.Contains("rotation = { rotX = 0, rotY = 0, rotZ = 0 }", start);
        Assert.Contains("elevation = 20", start);
        Assert.Contains("azimuth = 45", start);

        page.Find(".rotate-X-plus").Click();

        page.WaitForAssertion(() => Assert.Equal("{ rotX = 90, rotY = 0, rotZ = 0 }", indicator.Invocations["setRotation"].Last().Arguments[0]!.ToString()));
    }

    [Fact]
    public async Task Sprite_grid_fix_cell_size()
    {
        await using var c = await TestCatalog.CreateAsync();
        var detected = SpriteSheetMetadata.FromGrid(new SpriteGrid { CellW = 32, CellH = 32, Columns = 8, Rows = 3 }, null, GridDetectedBy.Algorithm, 0.9);
        var src = await TestData.SourceAsync(c, 1, make: _ => new Asset
        {
            Name = "walk", Type = AssetType.SpriteSheet, Image = new ImageMetadata { Width = 256, Height = 96, IsPixelArt = true }, SpriteSheet = detected,
        });
        await using (var db = c.Db())
        {
            using var img = new ImageMagick.MagickImage(ImageMagick.MagickColors.Orange, 256, 96);
            db.Previews.Add(new PreviewBlob { AssetId = src.Assets[0].Id, Kind = PreviewKind.Thumbnail, Mime = "image/png", Bytes = img.ToByteArray(ImageMagick.MagickFormat.Png) });
            await db.SaveChangesAsync(Ct);
        }
        Use(c);
        var viewer = JSInterop.SetupModule("./_content/AssetManager.Shared/js/spriteViewer.js");
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Single(Cards(page)));
        page.Find(".asset-card-preview").DoubleClick();
        page.WaitForAssertion(() => Assert.Contains("24 frames of 32 × 32 (8 × 3)", page.Find("#sprite-summary").TextContent));
        page.WaitForAssertion(() => Assert.Equal(24, ((IEnumerable<SpriteFrame>)viewer.Invocations["overlay"].Last().Arguments[2]!).Count()));

        page.Find("input#sprite-cell-h").Change("48");
        // Live: two rows of 48 now fit; the overlay shows 16 frames of 32×48.
        page.WaitForAssertion(() =>
        {
            Assert.Equal("2", page.Find("input#sprite-rows").GetAttribute("value"));
            Assert.Equal("16", page.Find("input#sprite-frame-count").GetAttribute("value"));
            var frames = ((IEnumerable<SpriteFrame>)viewer.Invocations["overlay"].Last().Arguments[2]!).ToList();
            Assert.Equal(16, frames.Count);
            Assert.All(frames, f => Assert.Equal((32, 48), (f.W, f.H)));
        });
        page.Find("#sprite-grid-save").Click();

        Asset saved = null!;
        await page.WaitForAssertionAsync(async () =>
        {
            await using var db = c.Db();
            saved = await db.Assets.SingleAsync(Ct);
            Assert.Equal((32, 48, 8, 2), (saved.SpriteSheet!.Grid!.CellW, saved.SpriteSheet.Grid.CellH, saved.SpriteSheet.Grid.Columns, saved.SpriteSheet.Grid.Rows));
        });
        Assert.Equal((16, GridDetectedBy.User), (saved.SpriteSheet!.FrameCount, saved.SpriteSheet.DetectedBy));
        Assert.True(saved.UserEdited.HasFlag(EditedFields.Grid));

        // The viewer plays row 2 with 32×48 frames.
        page.WaitForAssertion(() => Assert.Contains("16 frames of 32 × 48", page.Find("#sprite-summary").TextContent));
        page.Find("#sprite-play").Click();
        page.WaitForAssertion(() =>
        {
            var played = ((IEnumerable<SpriteFrame>)viewer.Invocations["play"].Last().Arguments[2]!).ToList();
            Assert.Equal(8, played.Count);
            Assert.All(played, f => Assert.Equal((0, 32, 48), (f.Y, f.W, f.H)));
        });

        // Re-detection and re-enrichment keep the user's grid.
        AssetManager.Processing.Sprites.SpriteSheetClassifier.Decide(saved, null, AssetManager.Processing.Sprites.GridResult.None);
        ItemPass.Apply(new ItemOutcome(saved, new ItemResult { Index = 1, Description = "Walk.", Type = AssetType.Image }, AiInputMode.Visual));
        Assert.Equal((AssetType.SpriteSheet, 48), (saved.Type, saved.SpriteSheet!.Grid!.CellH));
    }

    /// <summary>Design D18: a model's details show its renders as a turntable, not an image with a strip of thumbnails.</summary>
    [Fact]
    public async Task Details_of_a_model_show_the_turntable()
    {
        await using var c = await TestCatalog.CreateAsync();
        using var kit = new AssetManager.Tests.Processing.ProcessingKit(c.Store);
        await ModelTurntableUiTests.DetachedModelAsync(c, name: "boulder");
        await TestData.SourceAsync(c, 1, make: _ => new Asset { Name = "photo", Type = AssetType.Image });
        Use(c);
        var previews = new AssetManager.Processing.Handlers.PreviewService(c.Store, kit.Resolver,
            new AssetManager.Processing.Handlers.AssetProcessor(new AssetManager.Processing.Handlers.HandlerRegistry([new AssetManager.Processing.Handlers.FallbackHandler()])),
            new AssetManager.Processing.Settings.PreviewSettings(c.Store));
        Services.AddSingleton(previews);
        Services.AddSingleton(new AssetManager.Processing.Handlers.ModelTextureService(c.Store, kit.Resolver, previews,
            new AssetManager.Processing.Handlers.TextureMatcher(c.Store, kit.Resolver, new AssetManager.Processing.Settings.PreviewSettings(c.Store))));
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.Equal(2, Cards(page).Count));

        page.FindAll(".asset-card-name").Single(n => n.TextContent == "boulder").DoubleClick();

        page.WaitForAssertion(() => Assert.Equal(24, page.FindAll("#details-turntable .turntable-view").Count));
        Assert.Empty(page.FindAll("#details-views"));
        Assert.Empty(page.FindAll("#details-preview"));
        page.WaitForAssertion(() => Assert.NotNull(page.Find("#details-textures #textures-none"))); // its textures (none here)

        // With the drive detached the details stay on the turntable and "3D view" is unavailable (design D15).
        page.WaitForAssertion(() => Assert.Equal("The original is not available", page.Find("#details-3d").GetAttribute("title")));
        Assert.True(page.Find("#details-3d").HasAttribute("disabled"));
        Assert.Empty(page.FindAll(".viewer-fallback-note"));
    }

    // ---- card context menu (spec "Asset card context menu", "Context menu scope", design D17) ----

    private static AngleSharp.Dom.IElement CardBody(IRenderedComponent<Browse> page, string name) =>
        page.FindAll(".asset-card").Single(card => card.QuerySelector(".asset-card-name")!.TextContent == name).QuerySelector(".asset-card-body")!;

    /// <summary>Scenario "Find similar from the menu"; the cards no longer have a find-similar button.</summary>
    [Fact]
    public async Task Find_similar_from_the_menu()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var index = new InMemoryVectorIndex(c.Store);
        long rock;
        await using (var db = c.Db())
        {
            rock = await db.Assets.Where(a => a.Name == "a03").Select(a => a.Id).SingleAsync(Ct);
            await db.Assets.ExecuteUpdateAsync(u => u.SetProperty(a => a.AiStatus, AiStatus.Enriched), Ct);
            var v = new float[256];
            v[0] = 1;
            foreach (var id in await db.Assets.Select(a => a.Id).ToListAsync(Ct)) await index.UpsertAsync(id, v, "one", Ct);
        }
        var embeddings = new EmbeddingService(c.Store, index, () => new EmbeddingModel(new OneVector(), "one"));
        Services.AddSingleton(new CatalogSearch(c.Store, new AssetSearchService(c.Store), embeddings, index, ImageQueries));
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));
        Assert.Empty(page.FindAll(".find-similar"));

        CardBody(page, "a03").ContextMenu(new MouseEventArgs { ClientX = 300, ClientY = 240 });

        page.WaitForAssertion(() => Assert.Single(page.FindAll("#asset-menu")));
        var items = page.FindAll("#asset-menu .asset-menu-item");
        Assert.Equal(["Open details", "Find similar", "Copy name", "Show in Explorer", "Copy path"],
            items.Select(i => i.QuerySelector("span")!.ChildNodes[0].TextContent.Trim()));
        Assert.All(items, i => Assert.NotNull(i.QuerySelector("svg"))); // every item has an icon
        Assert.Contains("left: min(300px", page.Find("#asset-menu").GetAttribute("style"));
        Assert.False(page.Find(".asset-menu-similar").HasAttribute("disabled"));

        page.Find(".asset-menu-similar").Click();

        page.WaitForAssertion(() => Assert.Contains("Similar to a03", page.Find("#similar-chip").TextContent));
        Assert.Equal(rock, SearchQuery.FromToken(System.Web.HttpUtility.ParseQueryString(new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query)["q"]).SimilarTo);
        Assert.Empty(page.FindAll("#asset-menu"));
    }

    /// <summary>Scenario "Not enriched yet".</summary>
    [Fact]
    public async Task Find_similar_needs_enrichment()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));

        CardBody(page, "a01").ContextMenu(new MouseEventArgs { ClientX = 10, ClientY = 10 });

        page.WaitForAssertion(() => Assert.True(page.Find(".asset-menu-similar").HasAttribute("disabled")));
        Assert.Contains("Needs AI enrichment first", page.Find(".asset-menu-similar").TextContent);

        // Esc closes the menu; so does a click outside it.
        page.Find("#asset-menu").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#asset-menu")));
        CardBody(page, "a01").ContextMenu();
        page.WaitForAssertion(() => page.Find(".asset-menu-backdrop").Click());
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#asset-menu")));
    }

    /// <summary>Scenario "Menu on an unselected card", and "Copy a name from the grid".</summary>
    [Fact]
    public async Task Menu_on_an_unselected_card_keeps_the_selection()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var module = JSInterop.SetupModule("./_content/AssetManager.Shared/js/browse.js");
        module.Setup<bool>("copyText", _ => true).SetResult(true);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));
        IEnumerable<string> Selected() => page.Instance.Selected.Select(id => Cards(page).Single(card => card.Instance.AssetId == id).Instance.Name).Order();
        page.FindAll(".asset-card-preview")[1].Click();
        page.WaitForAssertion(() => Assert.Equal(["a01"], Selected()));
        page.FindAll(".asset-card-preview")[2].Click(new MouseEventArgs { CtrlKey = true });
        page.WaitForAssertion(() => Assert.Equal(["a01", "a02"], Selected()));

        CardBody(page, "a05").ContextMenu();
        page.WaitForAssertion(() => page.Find(".asset-menu-copy").Click());

        page.WaitForAssertion(() => Assert.Equal("a05", module.Invocations["copyText"].Single().Arguments[0]));
        Assert.Equal(["a01", "a02"], Selected());

        CardBody(page, "a05").ContextMenu();
        page.WaitForAssertion(() => page.Find(".asset-menu-open").Click());

        page.WaitForAssertion(() => Assert.Equal("a05", page.Find("#details-name").TextContent));
        Assert.Equal(["a01", "a02"], Selected());
    }

    /// <summary>Specs "Show in Explorer" (scenarios "From the grid", "Drive detached") and "Copy the full path" (design D16).</summary>
    [Fact]
    public async Task Menu_shows_in_explorer_and_copies_the_path()
    {
        await using var c = await TestCatalog.CreateAsync();
        using var kit = new ProcessingKit(c.Store);
        kit.Volumes.Mount("VOL00001", "Assets", kit.Dir.Path);
        var zip = Path.Combine(kit.Dir.Path, "Packs", "Pack.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        await File.WriteAllBytesAsync(zip, [0x50, 0x4b, 5, 6], Ct);
        await TestData.SourceAsync(c, 1, s => s.Location = new AssetManager.Core.Domain.Location("VOL00001", @"Packs\Pack.zip"), _ => new Asset
        {
            Name = "tree", Type = AssetType.Model3D,
            Files = [new AssetFile { Role = FileRole.Primary, FileName = "tree.fbx", Extension = ".fbx", RelativePath = "Models/tree.fbx",
                Location = new AssetManager.Core.Domain.Location("VOL00001", @"Packs\Pack.zip", ["Models/tree.fbx"]) }],
        });
        await ModelTurntableUiTests.DetachedModelAsync(c, name: "rock");
        Use(c);
        Services.AddSingleton(new AssetManager.Processing.Export.AssetExporter(c.Store, kit.Resolver));
        var module = JSInterop.SetupModule("./_content/AssetManager.Shared/js/browse.js");
        module.Setup<bool>("copyText", _ => true).SetResult(true);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.Equal(2, Cards(page).Count));

        CardBody(page, "tree").ContextMenu();
        page.WaitForAssertion(() => Assert.False(page.Find(".asset-menu-reveal").HasAttribute("disabled")));
        page.Find(".asset-menu-reveal").Click();
        Assert.Equal([Path.Combine(zip, "Models", "tree.fbx")], Shell.Revealed); // inside the zip, the file selected
        Assert.Empty(page.Instance.Selected); // the selection is unchanged

        CardBody(page, "tree").ContextMenu();
        page.WaitForAssertion(() => page.Find(".asset-menu-copy-path").Click());
        page.WaitForAssertion(() => Assert.Equal(Path.Combine(zip, "Models", "tree.fbx"), module.Invocations["copyText"].Single().Arguments[0]));

        CardBody(page, "rock").ContextMenu();
        page.WaitForAssertion(() => Assert.Contains("The drive is not attached", page.Find(".asset-menu-reveal").TextContent));
        Assert.True(page.Find(".asset-menu-reveal").HasAttribute("disabled"));
    }

    /// <summary>Details: "Show in Explorer" and "Copy path", the former disabled with a note for a detached drive.</summary>
    [Fact]
    public async Task Details_show_in_explorer_unless_the_drive_is_detached()
    {
        await using var c = await TestCatalog.CreateAsync();
        using var kit = new ProcessingKit(c.Store);
        await ModelTurntableUiTests.DetachedModelAsync(c, name: "rock");
        await using (var db = c.Db())
        {
            db.Volumes.Add(new Volume { Id = "DEAD0001", Label = "Backup", LastRoot = @"F:\" });
            await db.SaveChangesAsync(Ct);
        }
        UseViewer(c);
        Services.AddSingleton(new AssetManager.Processing.Export.AssetExporter(c.Store, kit.Resolver));
        var module = JSInterop.SetupModule("./_content/AssetManager.Shared/js/browse.js");
        module.Setup<bool>("copyText", _ => true).SetResult(true);
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Single(Cards(page)));

        page.Find(".asset-card-preview").DoubleClick();

        page.WaitForAssertion(() => Assert.Equal("The drive is not attached", page.Find("#details-reveal-note").TextContent));
        Assert.True(page.Find("#details-reveal").HasAttribute("disabled"));
        page.Find("#details-copy-path").Click();
        page.WaitForAssertion(() => Assert.Equal(@"F:\Packs\Rocks\rock.glb", module.Invocations["copyText"].Single().Arguments[0])); // where it was last seen
    }

    /// <summary>Scenario "Keyboard": the menu key and Shift+F10 open the focused card's menu with its first item focused.</summary>
    [Fact]
    public async Task Keyboard_opens_the_menu_of_the_focused_card()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var module = JSInterop.SetupModule("./_content/AssetManager.Shared/js/browse.js");
        module.Setup<double[]?>("cardPoint", _ => true).SetResult([40, 64]);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));
        await page.InvokeAsync(() => page.Instance.OnShortcut("ArrowRight"));
        await page.InvokeAsync(() => page.Instance.OnShortcut("ArrowRight"));
        var focused = page.Instance.Selected.Single();

        await page.InvokeAsync(() => page.Instance.OnShortcut("Shift+F10"));

        page.WaitForAssertion(() => Assert.Equal(focused, page.Instance.Menu!.AssetId));
        Assert.Contains("left: min(40px", page.Find("#asset-menu").GetAttribute("style"));
        page.WaitForAssertion(() => Assert.Equal(0, module.Invocations["focusMenu"].Last().Arguments[0]));
        page.Find("#asset-menu").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        page.WaitForAssertion(() => Assert.False(page.Instance.Menu!.IsOpen));

        await page.InvokeAsync(() => page.Instance.OnShortcut("ContextMenu"));
        page.WaitForAssertion(() => Assert.Equal(focused, page.Instance.Menu!.AssetId));
        Assert.Equal([focused], page.Instance.Selected);
    }

    /// <summary>Every text embeds to the same unit vector (enough to rank a one-asset catalog).</summary>
    private sealed class OneVector : Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>
    {
        public Task<Microsoft.Extensions.AI.GeneratedEmbeddings<Microsoft.Extensions.AI.Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            Microsoft.Extensions.AI.EmbeddingGenerationOptions? options = null, CancellationToken ct = default)
        {
            var v = new float[256];
            v[0] = 1;
            return Task.FromResult(new Microsoft.Extensions.AI.GeneratedEmbeddings<Microsoft.Extensions.AI.Embedding<float>>(
                values.Select(_ => new Microsoft.Extensions.AI.Embedding<float>(v))));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    [Fact]
    public async Task Image_query_chip_remove_and_expired()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        ImageQueries.Add(new ImageQuery("q1", new float[256], [], "A red mushroom.", ["mushroom"], "data:image/webp;base64,AAAA"));
        var page = RenderAt(new SearchQuery { ImageQueryId = "q1" });

        page.WaitForAssertion(() => Assert.Contains("Like this image", page.Find("#image-query-chip").TextContent));
        Assert.Equal("data:image/webp;base64,AAAA", page.Find("#image-query-chip img").GetAttribute("src"));
        Assert.Contains("needs the AI model", page.Find("#image-search-unavailable").TextContent); // no model in this setup

        page.Find("#image-query-chip .mud-chip-close-button").Click();
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#image-query-chip")));
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12)); // back to the plain search

        // After a restart the id is no longer in memory.
        var expired = RenderAt(new SearchQuery { ImageQueryId = "from-before-restart" });
        expired.WaitForAssertion(() => Assert.Contains("expired", expired.Find("#image-query-expired").TextContent));
        expired.WaitForAssertion(() => Assert.Contains("expired", expired.Find("#browse-error").TextContent));
    }

    [Fact]
    public async Task Dropped_image_searches_by_it()
    {
        await using var c = await TestCatalog.CreateAsync();
        var src = await TestData.SourceAsync(c, 1, make: _ => new Asset { Name = "mushroom", Type = AssetType.Image });
        Use(c);
        var index = new InMemoryVectorIndex(c.Store);
        var v = new float[256];
        v[0] = 1;
        await index.UpsertAsync(src.Assets[0].Id, v, "one", Ct);
        var embeddings = new EmbeddingService(c.Store, index, () => new EmbeddingModel(new OneVector(), "one"));
        Services.AddSingleton(new CatalogSearch(c.Store, new AssetSearchService(c.Store), embeddings, index, ImageQueries));
        var chat = new AssetManager.Tests.Ai.FakeChatClient(
            """{"items":[{"index":1,"description":"A red mushroom.","type":"image","tags":["mushroom"],"colors":["red"],"style":[],"is_game_asset":true}]}""");
        Services.AddSingleton(new ImageQueryService(embeddings, ImageQueries) { Chat = () => chat, Modalities = () => new AssetManager.AI.Runtime.AiModalities(true, false) });
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Contains("Drop or paste an image", page.Find("#image-drop-zone").TextContent));
        using var img = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 32, 32);

        await page.InvokeAsync(() => page.Instance.OnImageDropped(Convert.ToBase64String(img.ToByteArray(ImageMagick.MagickFormat.Png))));

        page.WaitForAssertion(() => Assert.Single(page.FindAll("#image-query-chip")));
        page.WaitForAssertion(() => Assert.Equal(["mushroom"], Cards(page).Select(x => x.Instance.Name)));
        Assert.Single(chat.Requests);
        Assert.Contains("?q=", Services.GetRequiredService<NavigationManager>().Uri); // the query id is in the URL token
    }

    [Fact]
    public async Task Grid_uncertain_filter()
    {
        await using var c = await TestCatalog.CreateAsync();
        await TestData.SourceAsync(c, 4, make: i => new Asset { Name = $"g{i}", Type = AssetType.Image, GridUncertain = i == 2 });
        Use(c);
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Equal(4, Cards(page).Count));

        page.Find("input#grid-uncertain-filter").Change(true);

        page.WaitForAssertion(() => Assert.Equal(["g2"], Cards(page).Select(x => x.Instance.Name)));
    }

    [Fact]
    public async Task Sprite_sheet_toggle_off_makes_an_image()
    {
        await using var c = await TestCatalog.CreateAsync();
        await TestData.SourceAsync(c, 1, make: _ => new Asset
        {
            Name = "tiles", Type = AssetType.SpriteSheet, Image = new ImageMetadata { Width = 64, Height = 64 },
            SpriteSheet = SpriteSheetMetadata.FromGrid(new SpriteGrid { CellW = 32, CellH = 32, Columns = 2, Rows = 2 }, null, GridDetectedBy.Algorithm),
        });
        Use(c);
        var page = RenderAt(new SearchQuery());
        page.WaitForAssertion(() => Assert.Single(Cards(page)));
        page.Find(".asset-card-preview").DoubleClick();
        page.WaitForElement("input#sprite-is-sheet").Change(false);

        await page.WaitForAssertionAsync(async () =>
        {
            await using var db = c.Db();
            var a = await db.Assets.SingleAsync(Ct);
            Assert.Equal((AssetType.Image, (SpriteSheetMetadata?)null), (a.Type, a.SpriteSheet));
            Assert.True(a.UserEdited.HasFlag(EditedFields.Grid));
        });
    }

    [Fact]
    public async Task Favourites_with_a_minimum_rating()
    {
        await using var c = await TestCatalog.CreateAsync();
        await TestData.SourceAsync(c, 6, make: i => new Asset
        {
            Name = $"r{i}", Favorite = i % 2 == 0, Rating = i, // favourites: r0 (0★), r2 (2★), r4 (4★)
            Notes = i == 5 ? "for the swamp level" : null,
        });
        Use(c);
        Render<MudBlazor.MudPopoverProvider>();
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.Equal("6 assets", page.Find("#result-count").TextContent));

        page.Find("input#favorites-filter, #favorites-filter input").Change(true);
        page.WaitForAssertion(() => Assert.Equal("3 assets", page.Find("#result-count").TextContent));
        await page.InvokeAsync(() => page.FindComponents<MudBlazor.MudSelect<int>>().Single().Instance.ValueChanged.InvokeAsync(4));
        page.WaitForAssertion(() => Assert.Equal("1 asset", page.Find("#result-count").TextContent));
        page.WaitForAssertion(() => Assert.Equal(["r4"], Cards(page).Select(x => x.Instance.Name)));
        var token = System.Web.HttpUtility.ParseQueryString(new Uri(Services.GetRequiredService<NavigationManager>().Uri).Query)["q"];
        Assert.Equal((true, 4), (SearchQuery.FromToken(token).FavoritesOnly, SearchQuery.FromToken(token).MinRating));

        var notes = RenderAt(new SearchQuery { HasNotes = true });
        notes.WaitForAssertion(() => Assert.Equal("1 asset", notes.Find("#result-count").TextContent));
    }

    [Fact]
    public async Task Keyboard_moves_focus_rates_favourites_opens_and_deletes()
    {
        await using var c = await TestCatalog.CreateAsync();
        await SeedAsync(c);
        Use(c);
        var dialogs = Render<MudBlazor.MudDialogProvider>();
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.True(Cards(page).Count >= 12));
        Task Key(string key) => page.InvokeAsync(() => page.Instance.OnShortcut(key));
        string Focused() => Cards(page).Single(x => x.Instance.Focused).Instance.Name;
        async Task<Asset> AssetAsync(string name)
        {
            await using var db = c.Db();
            return await db.Assets.SingleAsync(a => a.Name == name, Ct);
        }

        // Arrows move the focus (4 cards per row) and select the focused card; Shift extends.
        await Key("ArrowRight");
        page.WaitForAssertion(() => Assert.Equal("a00", Focused()));
        await Key("ArrowRight");
        await Key("ArrowDown");
        page.WaitForAssertion(() => Assert.Equal("a05", Focused()));
        Assert.Single(page.Instance.Selected);
        await Key("Shift+ArrowRight");
        page.WaitForAssertion(() => Assert.Equal(2, page.Instance.Selected.Count));
        await Key("ArrowLeft");

        // Spec "Rate with the keyboard" and F for favourite.
        await Key("4");
        await page.WaitForAssertionAsync(async () => Assert.Equal(4, (await AssetAsync("a05")).Rating));
        await Key("f");
        await page.WaitForAssertionAsync(async () => Assert.True((await AssetAsync("a05")).Favorite));
        await Key("f");
        await page.WaitForAssertionAsync(async () => Assert.False((await AssetAsync("a05")).Favorite));

        // Enter opens the details, Esc closes them.
        await Key("Enter");
        page.WaitForAssertion(() => Assert.Equal("a05", page.Find("#details-name").TextContent));
        await Key("Escape");
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#details-name")));
        Assert.Single(page.Instance.Selected); // the first Esc only closed the details

        // Delete asks first; cancelling keeps the asset.
        var delete = Key("Delete"); // completes when the confirmation closes
        dialogs.WaitForAssertion(() => Assert.Contains("Delete 1 asset from the catalog?", dialogs.Markup));
        dialogs.FindAll("button").Single(b => b.TextContent.Trim().Equals("Cancel", StringComparison.OrdinalIgnoreCase)).Click();
        await delete;
        await using (var db = c.Db()) Assert.Equal(12, await db.Assets.CountAsync(Ct));

        // ? lists the same shortcuts the handler uses.
        _ = Key("?");
        dialogs.WaitForAssertion(() => Assert.Contains("Keyboard shortcuts", dialogs.Markup));
        foreach (var s in BrowseShortcuts.All) Assert.Contains(s.Description, dialogs.Markup);
    }

    [Fact]
    public async Task Details_show_source_tags_with_their_origin()
    {
        await using var c = await TestCatalog.CreateAsync();
        var src = await TestData.SourceAsync(c, 2, make: i => new Asset { Name = $"s{i}" });
        await new SourceTagService(c.Store).AddAsync(src.Id, ["pixel art"], ct: Ct);
        Use(c);
        var page = RenderAt(new SearchQuery { Sort = SearchSort.Name });
        page.WaitForAssertion(() => Assert.Equal(2, Cards(page).Count));

        page.FindAll(".asset-card-preview")[0].DoubleClick();
        page.WaitForAssertion(() =>
        {
            var chip = page.Find("#asset-details .mud-chip[data-origin=Source]");
            Assert.Contains("pixel art", chip.TextContent);
            Assert.Contains("From the source", chip.GetAttribute("title"));
        });
    }
}
