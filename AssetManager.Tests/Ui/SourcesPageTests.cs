using AssetManager.Core.Domain;
using AssetManager.Core.Platform;
using AssetManager.Core.Search;
using Microsoft.AspNetCore.Components;
using AssetManager.Data.Search;
using AssetManager.Data.Services;
using AssetManager.Shared.Pages;
using AssetManager.Shared.Services;
using AssetManager.Tests.Data;
using AssetManager.Tests.Processing;
using Bunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace AssetManager.Tests.Ui;

public class SourcesPageTests : BunitContext
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private readonly RecordingQueue _queue = new();
    private bool _modelAvailable = true;

    private void Use(TestCatalog c)
    {
        Services.AddSingleton(new AssetManager.AI.Enrichment.SourceSummaryService(c.Store, _queue, null!) { IsAvailable = () => _modelAvailable });
        var search = new AssetSearchService(c.Store);
        Services.AddMudServices();
        Services.AddSingleton(c.Store);
        Services.AddSingleton<ICatalogStatsService>(new CatalogStatsService(c.Store, search) { ComputeOnThreadPool = false });
        Services.AddSingleton(new SourceService(c.Store));
        Services.AddSingleton(new MetadataEditService(c.Store));
        Services.AddSingleton(new SourceTagService(c.Store));
        Services.AddSingleton<AssetManager.Core.Jobs.IJobQueue>(new AssetManager.Data.Jobs.JobQueue(c.Store, [], new AssetManager.Data.Jobs.ProgressHub()));
        Services.AddSingleton(new DeletionService(c.Store));
        Services.AddSingleton<IShellService>(new NoShell());
        Services.AddSingleton<IVolumeService>(new FakeVolumeService());
        Services.AddScoped<UiActions>();
        Services.AddLogging();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    private sealed class RecordingQueue : AssetManager.Core.Jobs.IJobQueue
    {
        public List<(string Type, string Title, object Payload)> Enqueued { get; } = [];
        public Task<long> EnqueueAsync(string type, string title, object payload, long? parentJobId = null, CancellationToken ct = default)
        {
            Enqueued.Add((type, title, payload));
            return Task.FromResult((long)Enqueued.Count);
        }
        public Task CancelAsync(long jobId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<long?> RetryFailedAsync(long jobId, CancellationToken ct = default) => Task.FromResult<long?>(null);
        public Task<AssetManager.Core.Jobs.JobSnapshot> WaitAsync(long jobId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>Spec "Pack summaries after import": all sources without a summary, or one source with its nested ones.</summary>
    [Fact]
    public async Task Summarize_actions_queue_the_pack_pass_for_sources_without_a_summary()
    {
        await using var c = await TestCatalog.CreateAsync();
        var archive = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Archive"; s.Location = new(null, @"C:\packs\a.zip"); });
        var nested = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Nested"; s.ParentSourceId = archive.Id; s.Location = new(null, @"C:\packs\a.zip\n.unitypackage"); });
        var other = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Other"; s.Location = new(null, @"C:\packs\o"); });
        var done = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Done"; s.Description = "Summarized."; s.Location = new(null, @"C:\packs\d"); });
        Use(c);

        var page = Render<Sources>(p => p.Add(x => x.Id, archive.Id));
        page.WaitForAssertion(() => Assert.Contains("Summarize 3 sources with AI", page.Find("#sources-summarize").TextContent));
        page.WaitForAssertion(() => Assert.Contains("Summarize 2 sources with AI", page.Find("#source-summarize").TextContent));

        page.Find("#source-summarize").Click();
        page.WaitForAssertion(() => Assert.Single(_queue.Enqueued));
        var (type, _, payload) = _queue.Enqueued[0];
        Assert.Equal(AssetManager.AI.Import.SummarizeSourcesJob.JobType, type);
        Assert.Equal([archive.Id, nested.Id], ((AssetManager.AI.Import.SourcesPayload)payload).SourceIds);

        page.Find("#sources-summarize").Click();
        page.WaitForAssertion(() => Assert.Equal(2, _queue.Enqueued.Count));
        Assert.Equal([archive.Id, nested.Id, other.Id], ((AssetManager.AI.Import.SourcesPayload)_queue.Enqueued[1].Payload).SourceIds);

        // A source that has its summary (and no nested ones without) offers nothing.
        page.Render(p => p.Add(x => x.Id, done.Id));
        page.WaitForAssertion(() => Assert.Equal("Done", page.Find("#source-name").TextContent));
        Assert.Empty(page.FindAll("#source-summarize"));
    }

    [Fact]
    public async Task Summarize_actions_are_hidden_when_every_source_has_a_summary_and_refuse_without_a_model()
    {
        await using var c = await TestCatalog.CreateAsync();
        var a = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "A"; s.Description = "Has one."; s.Location = new(null, @"C:\packs\a"); });
        Use(c);
        var page = Render<Sources>(p => p.Add(x => x.Id, a.Id));
        page.WaitForAssertion(() => Assert.Equal("A", page.Find("#source-name").TextContent));
        Assert.Empty(page.FindAll("#sources-summarize"));
        Assert.Empty(page.FindAll("#source-summarize"));

        await using (var db = c.Db())
            await db.Sources.Where(s => s.Id == a.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Description, (string?)null), Ct);
        _modelAvailable = false;
        c.Store.NotifyContentChanged();
        page.WaitForAssertion(() => Assert.Single(page.FindAll("#sources-summarize")));
        Assert.Equal(AssetManager.AI.Enrichment.SourceSummaryService.Unavailable, page.Find("#sources-summarize").GetAttribute("title"));
        page.Find("#sources-summarize").Click();
        Assert.Empty(_queue.Enqueued); // the app says why instead (the snackbar)
    }

    private sealed class NoShell : IShellService
    {
        public Task OpenAsync(string path, CancellationToken ct = default) => Task.CompletedTask;

        public Task RevealAsync(string path, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Only_the_chosen_source_is_selected()
    {
        await using var c = await TestCatalog.CreateAsync();
        var ids = new List<long>();
        foreach (var name in new[] { "Alpha", "Beta", "Gamma" })
            ids.Add((await TestData.SourceAsync(c, 1, s => { s.DisplayName = name; s.Location = new(null, $@"C:\packs\{name}"); })).Id);
        Use(c);

        var page = Render<Sources>(p => p.Add(x => x.Id, ids[0]));
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll(".source-row").Count));
        PageTitleAssert.TitleInAppBarOnly(page, "Sources");
        // Spec "Sources tree scrolls on its own": the pane is the sticky, self-scrolling one (app.css), not sized inline.
        Assert.Contains("sources-tree-pane", page.Find("#source-list").ClassList);
        Assert.DoesNotContain("max-height", page.Find("#source-list").GetAttribute("style") ?? "");
        Assert.Equal([ids[0].ToString()], Selected(page));

        page.FindAll(".source-row")[1].Click();
        page.Render(p => p.Add(x => x.Id, ids[1]));
        page.WaitForAssertion(() => Assert.Equal([ids[1].ToString()], Selected(page)));

        // Spec "Selectable text": the source's name and path can be copied.
        page.WaitForAssertion(() => Assert.Equal("Beta", page.Find("#source-name").TextContent));
        Assert.Contains("selectable", page.Find("#source-name").ClassList);
        Assert.Contains(@"C:\packs\Beta", page.Find("#source-location").TextContent);
        Assert.Contains("selectable", page.Find("#source-location").ClassList);
    }

    [Fact]
    public async Task Nested_sources_are_not_selected()
    {
        await using var c = await TestCatalog.CreateAsync();
        var parent = await TestData.SourceAsync(c, 1, s => s.DisplayName = "Parent");
        await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Child A"; s.ParentSourceId = parent.Id; });
        await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Child B"; s.ParentSourceId = parent.Id; });
        Use(c);

        var page = Render<Sources>(p => p.Add(x => x.Id, parent.Id));
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".source-child").Count));
        Assert.Empty(page.FindAll(".source-child.mud-selected-item"));
    }

    private static string[] Rows(IRenderedComponent<Sources> page) =>
        page.FindAll("#source-tree .source-row").Select(r => r.QuerySelector(".source-row-name")!.TextContent).ToArray();

    /// <summary>Spec "Sources as a tree": nested sources show under their parent, which expands and collapses.</summary>
    [Fact]
    public async Task Nested_sources_show_under_their_parent_and_collapse()
    {
        await using var c = await TestCatalog.CreateAsync();
        var zip = await TestData.SourceAsync(c, 2, s => s.DisplayName = "kenney_3d-road-tiles");
        var package = await TestData.SourceAsync(c, 3, s => { s.DisplayName = "roadPack_unity"; s.ParentSourceId = zip.Id; });
        await TestData.SourceAsync(c, 1, s => s.DisplayName = "Another pack");
        Use(c);

        var page = Render<Sources>();
        // Top-level sources start collapsed.
        page.WaitForAssertion(() => Assert.Equal(["Another pack", "kenney_3d-road-tiles"], Rows(page)));
        var zipRow = page.FindAll(".source-row").Single(r => r.GetAttribute("data-id") == zip.Id.ToString());
        Assert.Contains("5", zipRow.QuerySelector(".source-count")!.TextContent); // with its nested source

        zipRow.QuerySelector(".source-toggle")!.Click();
        page.WaitForAssertion(() => Assert.Equal(["Another pack", "kenney_3d-road-tiles", "roadPack_unity"], Rows(page)));
        var nested = page.FindAll(".source-row").Single(r => r.GetAttribute("data-id") == package.Id.ToString());
        Assert.Equal("1", nested.GetAttribute("data-depth"));
        Assert.Contains("3", nested.QuerySelector(".source-count")!.TextContent);
        Assert.Empty(Selected(page)); // the toggle does not select

        page.FindAll(".source-row").Single(r => r.GetAttribute("data-id") == zip.Id.ToString()).QuerySelector(".source-toggle")!.Click();
        page.WaitForAssertion(() => Assert.Equal(["Another pack", "kenney_3d-road-tiles"], Rows(page)));
    }

    [Fact]
    public async Task Filter_keeps_matching_sources_under_their_ancestors()
    {
        await using var c = await TestCatalog.CreateAsync();
        foreach (var pack in new[] { "kenney_farm", "kenney_library", "plain_pack" })
        {
            var p = await TestData.SourceAsync(c, 1, s => s.DisplayName = pack);
            var mid = await TestData.SourceAsync(c, 1, s => { s.DisplayName = pack + "_inner"; s.ParentSourceId = p.Id; });
            if (pack != "plain_pack") await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Unity Sample"; s.ParentSourceId = mid.Id; });
        }
        Use(c);

        var page = Render<Sources>();
        page.WaitForAssertion(() => Assert.Equal(3, Rows(page).Length));
        page.Find("#source-list input").Input("unity sample");

        page.WaitForAssertion(() => Assert.Equal(
            ["kenney_farm", "kenney_farm_inner", "Unity Sample", "kenney_library", "kenney_library_inner", "Unity Sample"], Rows(page)));
        // Each match tells where it is.
        Assert.Equal(["kenney_farm › kenney_farm_inner › Unity Sample", "kenney_library › kenney_library_inner › Unity Sample"],
            page.FindAll(".source-row-name").Where(e => e.TextContent == "Unity Sample").Select(e => e.GetAttribute("title")));

        page.Find("#source-list input").Input("");
        page.WaitForAssertion(() => Assert.Equal(3, Rows(page).Length));
    }

    [Fact]
    public async Task A_deep_link_expands_the_path_to_a_nested_source()
    {
        await using var c = await TestCatalog.CreateAsync();
        var outer = await TestData.SourceAsync(c, 1, s => s.DisplayName = "Outer");
        var middle = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Middle"; s.ParentSourceId = outer.Id; });
        var inner = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Inner"; s.ParentSourceId = middle.Id; });
        Use(c);
        var scroll = JSInterop.SetupModule("./_content/AssetManager.Shared/js/layout.js").SetupVoid("scrollSelectedIntoView", _ => true);

        var page = Render<Sources>(p => p.Add(x => x.Id, inner.Id));

        page.WaitForAssertion(() => Assert.Equal(["Outer", "Middle", "Inner"], Rows(page)));
        Assert.Equal([inner.Id.ToString()], Selected(page));
        page.WaitForAssertion(() => Assert.NotEmpty(scroll.Invocations));
    }

    private static string[] Selected(IRenderedComponent<Sources> page) =>
        page.FindAll(".source-row.mud-selected-item").Select(e => e.GetAttribute("data-id")!).ToArray();

    [Fact]
    public async Task Adding_a_source_tag_updates_a_collection_requiring_it()
    {
        await using var c = await TestCatalog.CreateAsync();
        var src = await TestData.SourceAsync(c, 7, s => s.DisplayName = "Pixel Pack");
        await TestData.SourceAsync(c, 2, s => s.DisplayName = "Other");
        var collections = new CollectionService(c.Store);
        var collection = await collections.SaveAsync(new Collection { Name = "Pixel", IncludeTags = ["pixel art"] }, Ct);
        Assert.Equal(0, await collections.CountAsync(collection, Ct));
        Use(c);

        var page = Render<Sources>(p => p.Add(x => x.Id, src.Id));
        page.WaitForAssertion(() => Assert.Equal("Pixel Pack", page.Find("#source-name").TextContent));
        var input = page.Find("#source-tags .tag-input input");
        input.Input("Pixel Art");
        input.KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });

        page.WaitForAssertion(() => Assert.Contains("pixel art", page.Find("#source-tags").TextContent));
        Assert.Equal(7, await collections.CountAsync(collection, Ct));

        // Removing it on the Sources page removes it from the assets again.
        page.Find("#source-tags .mud-chip-close-button").Click();
        page.WaitForAssertion(() => Assert.DoesNotContain("pixel art", page.Find("#source-tags").TextContent));
        Assert.Equal(0, await collections.CountAsync(collection, Ct));
    }

    [Fact]
    public async Task License_audit_list_filters_and_drills_down()
    {
        await using var c = await TestCatalog.CreateAsync();
        var ids = new Dictionary<string, long>();
        foreach (var (name, n) in new[] { ("Old pack", 4), ("Freebies", 2), ("Misc", 1) })
            ids[name] = (await TestData.SourceAsync(c, n, s => { s.DisplayName = name; s.License = new LicenseInfo(); })).Id;
        ids["Credit me"] = (await TestData.SourceAsync(c, 2, s =>
        {
            s.DisplayName = "Credit me";
            s.License = new LicenseInfo { Kind = "CC-BY", Commercial = TriState.Yes, Attribution = TriState.Yes };
        })).Id;
        Use(c);
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("sources?audit=UnknownLicense");

        var page = Render<Sources>();

        // Filtered to the three unknown-license sources, most assets first.
        page.WaitForAssertion(() => Assert.Equal(["Old pack", "Freebies", "Misc"], page.FindAll(".audit-row").Select(r => r.QuerySelector(".audit-name")!.TextContent)));
        Assert.Contains("Unknown license: 3 sources, 7 assets", page.Find(".audit-problem").TextContent);

        // Browse filtered to its affected assets.
        page.FindAll(".audit-row")[0].QuerySelector(".audit-browse")!.Click();
        var browse = new Uri(nav.Uri);
        Assert.Equal("/browse", browse.AbsolutePath);
        Assert.Equal(new SearchQuery { SourceId = ids["Old pack"], LicenseProblem = LicenseProblem.UnknownLicense },
            SearchQuery.FromToken(System.Web.HttpUtility.ParseQueryString(browse.Query)["q"]));

        // Edit the source: the license editor opens, the audit stays on the left.
        nav.NavigateTo("sources?audit=UnknownLicense");
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll(".audit-row").Count));
        page.FindAll(".audit-row")[1].QuerySelector(".audit-edit")!.Click();
        Assert.EndsWith($"sources/{ids["Freebies"]}?audit=UnknownLicense&edit=true", nav.Uri);
        var edited = Render<Sources>(p => p.Add(x => x.Id, ids["Freebies"]));
        edited.WaitForAssertion(() => Assert.NotNull(edited.Find("#source-notes-edit")));
        Assert.NotEmpty(edited.FindAll(".audit-row"));

        // All problems: the attribution problem is listed too.
        nav.NavigateTo("sources?audit=all");
        var all = Render<Sources>();
        all.WaitForAssertion(() => Assert.Contains(all.FindAll(".audit-row"), r => r.GetAttribute("data-problem") == "AttributionMissing" && r.TextContent.Contains("Credit me")));
    }
}
