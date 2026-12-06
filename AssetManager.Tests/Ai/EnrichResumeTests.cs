using System.Text.Json;
using AssetManager.AI.Import;
using AssetManager.Core.Domain;
using AssetManager.Core.Jobs;
using AssetManager.Data.Jobs;
using AssetManager.Processing.Import;
using AssetManager.Processing.Jobs;
using AssetManager.Tests.Import;
using Microsoft.EntityFrameworkCore;

namespace AssetManager.Tests.Ai;

/// <summary>Spec ai-enrichment "Background processing and progress": a resumed AI job continues with what is still pending (design D6).</summary>
public class EnrichResumeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Answer(int count) => JsonSerializer.Serialize(new
    {
        items = Enumerable.Range(1, count).Select(i => new
        {
            index = i, description = "Fresh AI description.", type = "audio", tags = new[] { "sound" }, colors = Array.Empty<string>(),
            style = Array.Empty<string>(), is_game_asset = true,
        }),
    });

    [Fact]
    public async Task A_resumed_job_enriches_only_the_pending_assets_and_counts_the_rest_as_done()
    {
        var chat = new FakeChatClient(Answer(AssetManager.AI.Enrichment.ItemPass.SheetSize));
        await using var kit = await ImportKit.CreateAsync(chat);
        long[] ids;
        await using (var db = kit.Catalog.Db())
        {
            // A re-enrichment of 20 assets that finished 12 (one of them failed) before the app was closed.
            var source = new Source { DisplayName = "SFX pack" };
            for (var i = 0; i < 20; i++)
                source.Assets.Add(new Asset
                {
                    Name = $"sound_{i:00}", Type = AssetType.Audio,
                    AiStatus = i < 11 ? AiStatus.Enriched : i == 11 ? AiStatus.Failed : AiStatus.Pending,
                    Description = i < 11 ? "Enriched before the restart." : null,
                });
            db.Add(source);
            await db.SaveChangesAsync(Ct);
            ids = source.Assets.Select(a => a.Id).ToArray();
            db.Jobs.Add(new Job
            {
                Type = JobTypes.Enrich, Title = "AI enrichment of 20 assets", State = JobState.Running, CreatedAt = DateTime.UtcNow,
                PayloadJson = JsonSerializer.Serialize(new EnrichPayload(ids), JobJson.Options), Done = 12, Total = 20, Errors = 1,
            });
            await db.SaveChangesAsync(Ct);
        }
        var jobId = await kit.Catalog.Db().Jobs.Where(j => j.Type == JobTypes.Enrich).Select(j => j.Id).SingleAsync(Ct);
        var hub = new ProgressHub();
        var progress = new List<(long Done, long Total)>();
        hub.Changed += s => { if (s.Id == jobId) lock (progress) progress.Add((s.Done, s.Total)); };

        // The next start: a fresh queue resumes the interrupted job.
        await using (var queue = new JobQueue(kit.Store, [new EnrichAssetsJob(kit.Enricher, kit.Store)], hub))
        {
            await queue.StartAsync(Ct);
            var done = await queue.WaitAsync(jobId, Ct);

            Assert.Equal(JobState.Completed, done.State);
            Assert.Equal((20L, 20L), (done.Done, done.Total));
        }

        // Only the 8 pending assets were sent to the AI, once each.
        var asked = chat.Requests.SelectMany(r => r.Messages).Select(m => m.Text).Where(t => t is not null).ToList();
        for (var i = 0; i < 20; i++)
        {
            var mentioned = asked.Count(t => t!.Contains($"sound_{i:00}"));
            Assert.Equal(i >= 12 ? 1 : 0, mentioned);
        }
        // The progress never went back to 0: the resumed job started at the 12 already processed.
        lock (progress) Assert.DoesNotContain(progress, p => p.Total == 20 && p.Done < 12);
        await using var read = kit.Catalog.Db();
        var assets = await read.Assets.OrderBy(a => a.Id).ToListAsync(Ct);
        Assert.All(assets.Take(11), a => Assert.Equal(("Enriched before the restart.", AiStatus.Enriched), (a.Description, a.AiStatus)));
        Assert.Equal(AiStatus.Failed, assets[11].AiStatus);
        Assert.All(assets.Skip(12), a => Assert.Equal(("Fresh AI description.", AiStatus.Enriched), (a.Description, a.AiStatus)));
    }

    [Fact]
    public async Task Retrying_failed_items_enriches_them_again()
    {
        var chat = new FakeChatClient(Answer(1));
        await using var kit = await ImportKit.CreateAsync(chat);
        long failedId;
        await using (var db = kit.Catalog.Db())
        {
            var source = new Source { DisplayName = "SFX pack" };
            source.Assets.Add(new Asset { Name = "ok_one", Type = AssetType.Audio, AiStatus = AiStatus.Enriched, Description = "kept" });
            source.Assets.Add(new Asset { Name = "broken_one", Type = AssetType.Audio, AiStatus = AiStatus.Failed });
            db.Add(source);
            await db.SaveChangesAsync(Ct);
            failedId = source.Assets[1].Id;
            var job = new Job
            {
                Type = JobTypes.Enrich, Title = "AI enrichment of 2 assets", State = JobState.Completed, CreatedAt = DateTime.UtcNow, FinishedAt = DateTime.UtcNow,
                PayloadJson = JsonSerializer.Serialize(new EnrichPayload(source.Assets.Select(a => a.Id).ToArray()), JobJson.Options),
            };
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            db.JobItemErrors.Add(new JobItemError { JobId = job.Id, ItemRef = failedId.ToString(), ItemName = "broken_one", Reason = "bad output" });
            await db.SaveChangesAsync(Ct);
        }
        var original = await kit.Catalog.Db().Jobs.Select(j => j.Id).SingleAsync(Ct);

        var retry = await kit.Jobs.RetryFailedAsync(original, Ct);
        var done = await kit.Jobs.WaitAsync(retry!.Value, Ct);

        Assert.Equal(JobState.Completed, done.State);
        await using var read = kit.Catalog.Db();
        Assert.Equal(AiStatus.Enriched, (await read.Assets.SingleAsync(a => a.Id == failedId, Ct)).AiStatus);
        Assert.Equal("kept", (await read.Assets.SingleAsync(a => a.Name == "ok_one", Ct)).Description);
    }
}
