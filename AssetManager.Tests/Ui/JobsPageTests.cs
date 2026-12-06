using System.Data.Common;
using AssetManager.AI.Enrichment;
using AssetManager.AI.Runtime;
using AssetManager.Core.Domain;
using AssetManager.Core.Jobs;
using AssetManager.Data;
using AssetManager.Data.Jobs;
using AssetManager.Tests.Data;
using Bunit;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace AssetManager.Tests.Ui;

/// <summary>The Jobs page against a real catalog whose AI status query can be held open.</summary>
public class JobsPageTests : BunitContext
{
    /// <summary>Holds every query on the assets' AI status until <see cref="Release"/>.</summary>
    private sealed class AiStatusGate : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Held;

        public void Release() => _open.TrySetResult();

        private async Task WaitAsync(DbCommand command, CancellationToken ct)
        {
            if (!command.CommandText.Contains("\"AiStatus\"")) return;
            Interlocked.Increment(ref Held);
            await _open.Task.WaitAsync(ct);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            await WaitAsync(command, ct);
            return result;
        }

        public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken ct = default)
        {
            await WaitAsync(command, ct);
            return result;
        }
    }

    [Fact]
    public async Task Job_clock_ticks_while_the_ai_status_is_slow()
    {
        await using var catalog = await TestCatalog.CreateAsync();
        var gate = new AiStatusGate();
        var store = new CatalogStore(interceptors: [gate]);
        await store.OpenAsync(catalog.Path, Xunit.TestContext.Current.CancellationToken);
        var hub = new ProgressHub();
        await using var queue = new JobQueue(store, [], hub);
        var settings = new AssetManager.Core.Settings.JsonAppSettingsStore(Path.Combine(catalog.Dir.Path, "settings.json"));
        var ai = new AiQueue(store, new AiRuntime(settings), queue, hub);

        Services.AddMudServices();
        Services.AddSingleton<IProgressHub>(hub);
        Services.AddSingleton(queue);
        Services.AddSingleton<IJobQueue>(queue);
        Services.AddSingleton(ai);
        Services.AddSingleton(new ReenrichService(store, queue, new AiRuntime(settings)));
        Services.AddSingleton(store);
        Services.AddScoped<AssetManager.Shared.Services.UiActions>();
        JSInterop.Mode = JSRuntimeMode.Loose;

        try
        {
            hub.Publish(new JobSnapshot(5, "import", "Import Forest", JobState.Running, "Scanning", 0, 6, 0, 0, "big.zip", 0, 0,
                DateTime.UtcNow.AddSeconds(-58.5), DateTime.UtcNow.AddSeconds(-58.5), null, null, null, null, null));
            var page = Render<AssetManager.Shared.Pages.Jobs>();

            page.WaitForAssertion(() => Assert.Contains("Elapsed 58 s", page.Find("#job-5 .job-times").TextContent));
            PageTitleAssert.TitleInAppBarOnly(page, "Jobs");
            page.WaitForAssertion(() => Assert.True(gate.Held > 0));
            // The AI status query is still held, and no job event arrives, yet the clock moves on.
            page.WaitForAssertion(() => Assert.Contains("Elapsed 1 min", page.Find("#job-5 .job-times").TextContent), TimeSpan.FromSeconds(5));
            Assert.Null(page.FindAll("#ai-pending").SingleOrDefault());
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed class IdleEnrich : IJobHandler
    {
        public string Type => AssetManager.Processing.Jobs.JobTypes.Enrich;
        public JobPool Pool => JobPool.Ai;
        public Task RunAsync(JobContext context, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
    }

    private (AiQueue Ai, JobQueue Jobs) Setup(TestCatalog catalog)
    {
        var hub = new ProgressHub();
        var queue = new JobQueue(catalog.Store, [new IdleEnrich()], hub); // never started: queued jobs stay pending
        var settings = new AssetManager.Core.Settings.JsonAppSettingsStore(Path.Combine(catalog.Dir.Path, "settings.json"));
        settings.Update(x => x.ChatModelPath = Path.Combine(catalog.Dir.Path, "model.gguf"));
        var runtime = new AiRuntime(settings);
        var ai = new AiQueue(catalog.Store, runtime, queue, hub);
        Services.AddMudServices();
        Services.AddSingleton<IProgressHub>(hub);
        Services.AddSingleton(queue);
        Services.AddSingleton<IJobQueue>(queue);
        Services.AddSingleton(ai);
        Services.AddSingleton(new ReenrichService(catalog.Store, queue, runtime));
        Services.AddSingleton(catalog.Store);
        Services.AddScoped<AssetManager.Shared.Services.UiActions>();
        JSInterop.Mode = JSRuntimeMode.Loose;
        return (ai, queue);
    }

    private static async Task PendingAssetsAsync(TestCatalog catalog, int count)
    {
        await using var db = catalog.Db();
        var source = new Source { DisplayName = "leftovers" };
        for (var i = 0; i < count; i++) source.Assets.Add(new Asset { Name = $"a{i}", AiStatus = AiStatus.Pending });
        source.Assets.Add(new Asset { Name = "done", AiStatus = AiStatus.Enriched });
        db.Add(source);
        await db.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
    }

    /// <summary>Spec "Leftover pending assets" and "Enrich now".</summary>
    [Fact]
    public async Task Enrich_now_starts_one_job_for_the_pending_assets_without_a_job()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var catalog = await TestCatalog.CreateAsync();
        await PendingAssetsAsync(catalog, 30);
        var (_, jobs) = Setup(catalog);
        await using var _ = jobs;

        var page = Render<AssetManager.Shared.Pages.Jobs>();
        page.WaitForAssertion(() => Assert.Equal("30", page.Find("#ai-without-job-count").TextContent));
        Assert.Contains("waiting without a job", page.Find("#ai-without-job").TextContent);

        page.Find("#ai-enrich-now").Click();

        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#ai-without-job")));
        page.WaitForAssertion(() => Assert.Equal("30", page.Find("#ai-pending").TextContent));
        var job = Assert.Single(await jobs.HistoryAsync(ct: ct));
        Assert.Equal(AssetManager.Processing.Jobs.JobTypes.Enrich, job.Type);
        Assert.Equal("AI enrichment of 30 assets", job.Title);
    }

    /// <summary>Spec "Clear".</summary>
    [Fact]
    public async Task Clear_marks_the_pending_assets_without_a_job_not_enriched()
    {
        var ct = Xunit.TestContext.Current.CancellationToken;
        await using var catalog = await TestCatalog.CreateAsync();
        await PendingAssetsAsync(catalog, 30);
        var (_, jobs) = Setup(catalog);
        await using var _ = jobs;

        var page = Render<AssetManager.Shared.Pages.Jobs>();
        page.WaitForAssertion(() => Assert.Equal("30", page.Find("#ai-pending").TextContent));
        page.Find("#ai-clear").Click();

        page.WaitForAssertion(() => Assert.Equal("0", page.Find("#ai-pending").TextContent));
        Assert.Empty(page.FindAll("#ai-without-job"));
        Assert.Empty(await jobs.HistoryAsync(ct: ct));
        await using var read = catalog.Db();
        Assert.Equal(30, await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(read.Assets, a => a.AiStatus == AiStatus.NotEnriched, ct));
    }
}
