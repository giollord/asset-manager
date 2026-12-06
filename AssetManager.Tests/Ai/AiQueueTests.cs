using AssetManager.AI.Enrichment;
using AssetManager.AI.Runtime;
using AssetManager.Core.Domain;
using AssetManager.Core.Jobs;
using AssetManager.Core.Settings;
using AssetManager.Data.Jobs;
using AssetManager.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace AssetManager.Tests.Ai;

public class AiQueueTests
{
    private static (AiQueue Queue, JobQueue Jobs, AiRuntime Runtime) Create(TestCatalog c, TimeProvider? time = null, params IJobHandler[] handlers)
    {
        var hub = new ProgressHub();
        var jobs = new JobQueue(c.Store, handlers, hub);
        var runtime = new AiRuntime(new JsonAppSettingsStore(Path.Combine(c.Dir.Path, "settings.json")));
        return (new AiQueue(c.Store, runtime, jobs, hub, time), jobs, runtime);
    }

    [Fact]
    public async Task Pause_and_resume()
    {
        await using var c = await TestCatalog.CreateAsync();
        var (queue, jobs, runtime) = Create(c);
        await using var _ = jobs;
        await using var __ = runtime;
        var fake = new FakeChatClient("""{"description":"ok"}""");
        var gated = new GatedChatClient(fake, queue);

        queue.Pause();
        var work = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
                await new StructuredChat(gated).AskAsync<CollectionDescriptionResult>([new ChatMessage(ChatRole.User, $"item {i}")], ct: TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.True(queue.IsPaused);
        Assert.Empty(fake.Requests); // nothing reaches the model while paused
        Assert.False(work.IsCompleted);

        queue.Resume();
        await work.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(3, fake.Requests.Count);
        Assert.Equal(["item 0", "item 1", "item 2"], fake.Requests.Select(r => r.Messages[^1].Text));
    }

    [Fact]
    public async Task Queue_overview()
    {
        await using var c = await TestCatalog.CreateAsync();
        await using (var db = c.Db())
        {
            var source = new Source { DisplayName = "big pack" };
            for (var i = 0; i < 5000; i++) source.Assets.Add(new Asset { Name = $"a{i}", AiStatus = AiStatus.Pending });
            source.Assets.Add(new Asset { Name = "done", AiStatus = AiStatus.Enriched });
            db.Add(source);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var (queue, jobs, runtime) = Create(c, time);
        await using var _ = jobs;
        await using var __ = runtime;

        var empty = await queue.StatusAsync(TestContext.Current.CancellationToken);
        Assert.Equal((5000, 0d, (TimeSpan?)null), (empty.Pending, empty.ItemsPerMinute, empty.TimeToDrain)); // no rate yet: no estimate

        // 8 minutes at 10 items per minute (one every 6 s), 1 in 20 failing.
        for (var i = 0; i < 80; i++)
        {
            time.Now += TimeSpan.FromSeconds(6);
            queue.RecordItem(success: i % 20 != 0);
        }
        var status = await queue.StatusAsync(TestContext.Current.CancellationToken);

        Assert.Equal(5000, status.Pending);
        Assert.InRange(status.ItemsPerMinute, 9.9, 10.1); // measured over the last 5 minutes only
        Assert.InRange(status.TimeToDrain!.Value.TotalMinutes, 495, 505);
        Assert.Equal(5000, status.WithoutJob); // no AI job covers them

        queue.ResetRun();
        Assert.Equal(0d, queue.ItemsPerMinute);
    }

    private static Job EnrichJob(long[] ids, JobState state, long done, long total, int errors, string? stage = AiQueue.ItemStage) => new()
    {
        Type = AssetManager.Processing.Jobs.JobTypes.Enrich, Title = $"AI enrichment of {ids.Length} assets", State = state,
        CreatedAt = DateTime.UtcNow.AddHours(-2), StartedAt = state == JobState.Pending ? null : DateTime.UtcNow.AddHours(-2),
        FinishedAt = state is JobState.Pending or JobState.Running ? null : DateTime.UtcNow.AddMinutes(-1),
        PayloadJson = System.Text.Json.JsonSerializer.Serialize(new AssetManager.Processing.Import.EnrichPayload(ids), JobJson.Options),
        Stage = stage, StageCount = 1, Done = done, Total = total, Errors = errors,
    };

    /// <summary>Spec job-progress "Queue matches the job" and "Numbers after a restart" (design D7), scaled down 100×.</summary>
    [Fact]
    public async Task Queue_matches_the_job_and_survives_a_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var c = await TestCatalog.CreateAsync();
        long[] ids;
        await using (var db = c.Db())
        {
            // A job of 573 assets with 385 done and 2 failed: 383 enriched, 2 failed, 188 still pending.
            var source = new Source { DisplayName = "big pack" };
            for (var i = 0; i < 573; i++)
                source.Assets.Add(new Asset { Name = $"a{i}", AiStatus = i < 383 ? AiStatus.Enriched : i < 385 ? AiStatus.Failed : AiStatus.Pending });
            db.Add(source);
            await db.SaveChangesAsync(ct);
            ids = source.Assets.Select(a => a.Id).ToArray();
            db.Jobs.Add(EnrichJob(ids, JobState.Running, 385, 573, 2));
            await db.SaveChangesAsync(ct);
        }

        // Read from the persisted job, as right after a restart (no live progress yet).
        var (queue, jobs, runtime) = Create(c);
        await using var _ = jobs;
        await using var __ = runtime;
        var status = await queue.StatusAsync(ct);

        Assert.Equal((188, 383, 2, 0), (status.Pending, status.Completed, status.Failed, status.WithoutJob));
        var job = Assert.Single(await jobs.HistoryAsync(ct: ct));
        Assert.Equal((385L, 573L), (job.Done, job.Total)); // the Jobs page counts the failed ones as processed
        Assert.Equal(job.Total - job.Done, status.Pending);
    }

    /// <summary>Spec "Leftover pending assets", "Clear"; a queued job covers its own assets.</summary>
    [Fact]
    public async Task Pending_assets_without_a_job_are_counted_and_cleared()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var c = await TestCatalog.CreateAsync();
        long[] queued;
        await using (var db = c.Db())
        {
            var source = new Source { DisplayName = "p" };
            for (var i = 0; i < 40; i++) source.Assets.Add(new Asset { Name = $"a{i}", AiStatus = AiStatus.Pending });
            db.Add(source);
            await db.SaveChangesAsync(ct);
            queued = source.Assets.Take(10).Select(a => a.Id).ToArray();
            db.Jobs.Add(EnrichJob(queued, JobState.Pending, 0, 0, 0, stage: null));
            // An old finished job does not cover anything any more.
            db.Jobs.Add(EnrichJob(source.Assets.Skip(10).Select(a => a.Id).ToArray(), JobState.Cancelled, 0, 30, 0));
            await db.SaveChangesAsync(ct);
        }
        var (queue, jobs, runtime) = Create(c);
        await using var _ = jobs;
        await using var __ = runtime;

        var status = await queue.StatusAsync(ct);
        Assert.Equal((40, 30), (status.Pending, status.WithoutJob));
        Assert.Equal(30, (await queue.WithoutJobAsync(ct)).Count);
        Assert.DoesNotContain(queued[0], await queue.WithoutJobAsync(ct));

        Assert.Equal(30, await queue.ClearWithoutJobAsync(ct));

        status = await queue.StatusAsync(ct);
        Assert.Equal((10, 0), (status.Pending, status.WithoutJob));
        await using var read = c.Db();
        Assert.Equal(30, await read.Assets.CountAsync(a => a.AiStatus == AiStatus.NotEnriched, ct));
    }

    [Fact]
    public async Task Cancel_stops_ai_jobs_and_empties_the_queue()
    {
        await using var c = await TestCatalog.CreateAsync();
        await using (var db = c.Db())
        {
            var source = new Source { DisplayName = "p" };
            for (var i = 0; i < 10; i++) source.Assets.Add(new Asset { Name = $"a{i}", AiStatus = AiStatus.Pending });
            db.Add(source);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var slow = new CountingHandler("ai.enrich", JobPool.Ai);
        var (queue, jobs, runtime) = Create(c, null, slow);
        await using var _ = jobs;
        await using var __ = runtime;
        await jobs.StartAsync(TestContext.Current.CancellationToken);
        var id = await jobs.EnqueueAsync("ai.enrich", "Enrich", new CountingHandler.Payload(1000, [], 20), ct: TestContext.Current.CancellationToken);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        queue.Pause();

        await queue.CancelAsync(TestContext.Current.CancellationToken);

        Assert.Equal(JobState.Cancelled, (await jobs.WaitAsync(id, TestContext.Current.CancellationToken)).State);
        Assert.Equal(0, await queue.PendingCountAsync(TestContext.Current.CancellationToken));
        Assert.False(queue.IsPaused);
        await using var read = c.Db();
        Assert.Equal(10, await read.Assets.CountAsync(a => a.AiStatus == AiStatus.NotEnriched, TestContext.Current.CancellationToken));
    }
}
