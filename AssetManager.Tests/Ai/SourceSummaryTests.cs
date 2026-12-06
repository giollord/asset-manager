using AssetManager.AI.Enrichment;
using AssetManager.AI.Import;
using AssetManager.Core.Domain;
using AssetManager.Core.Jobs;
using AssetManager.Processing.Import;
using AssetManager.Tests.Data;
using AssetManager.Tests.Import;
using ImageMagick;
using Microsoft.EntityFrameworkCore;

namespace AssetManager.Tests.Ai;

/// <summary>Spec "Pack summaries after import" and "Pack summary job" (design D17).</summary>
[Collection(AiModelCollection.Name)]
public class SourceSummaryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string PackPrompt = "Summarize this game asset pack.";

    private static string Pack(ImportKit kit, string name, int count = 2)
    {
        string? first = null;
        for (var i = 0; i < count; i++)
        {
            var file = kit.Catalog.Dir.Write($"{name}/img{i}.png", ImportStagingTests.Png(new MagickColor((byte)(i * 40), 120, (byte)name.Length), 24));
            first ??= file;
        }
        return Path.GetDirectoryName(first)!;
    }

    private static async Task<long> SourceIdAsync(ImportKit kit, string name)
    {
        await using var db = kit.Catalog.Db();
        return await db.Sources.Where(s => s.DisplayName == name).Select(s => s.Id).SingleAsync(Ct);
    }

    [Fact]
    public async Task Summarizes_only_sources_without_a_description_and_leaves_the_assets_status()
    {
        var client = new SchemaAwareChatClient();
        await using var kit = await ImportKit.CreateAsync(client);
        await kit.CatalogAsync(new ImportRequest([Pack(kit, "Alpha"), Pack(kit, "Beta"), Pack(kit, "Gamma")], Depth: AiDepth.None));
        var gamma = await SourceIdAsync(kit, "Gamma");
        await using (var db = kit.Catalog.Db())
            await db.Sources.Where(s => s.Id == gamma).ExecuteUpdateAsync(u => u.SetProperty(s => s.Description, "Mine."), Ct);
        Assert.DoesNotContain(client.Prompts, p => p.Contains(PackPrompt));
        Assert.Equal(2, (await kit.Summaries.UnsummarizedAsync(ct: Ct)).Count);

        var jobId = await kit.Summaries.StartAsync(ct: Ct);
        var job = await kit.Jobs.WaitAsync(jobId!.Value, Ct);

        Assert.True(job.State == JobState.Completed, job.Error);
        Assert.Equal(SummarizeSourcesJob.JobType, job.Type);
        Assert.Equal(2, client.Prompts.Count(p => p.Contains(PackPrompt)));
        Assert.DoesNotContain(client.Prompts, p => p.Contains("Gamma") && p.Contains(PackPrompt));
        await using var check = kit.Catalog.Db();
        var sources = await check.Sources.ToDictionaryAsync(s => s.DisplayName, s => s.Description, Ct);
        Assert.Equal("A pack of test assets.", sources["Alpha"]);
        Assert.Equal("A pack of test assets.", sources["Beta"]);
        Assert.Equal("Mine.", sources["Gamma"]);
        var assets = await check.Assets.Include(a => a.Tags).ThenInclude(t => t.Tag).Include(a => a.Source).ToListAsync(Ct);
        Assert.All(assets, a => Assert.Equal(AiStatus.NotEnriched, a.AiStatus));
        Assert.All(assets.Where(a => a.Source.DisplayName != "Gamma"), a => Assert.Contains(a.Tags, t => t.Tag.Name == "pack-tag" && t.Origin == TagOrigin.Import));
        Assert.All(assets.Where(a => a.Source.DisplayName == "Gamma"), a => Assert.DoesNotContain(a.Tags, t => t.Tag.Name == "pack-tag"));
        Assert.Empty(await kit.Summaries.UnsummarizedAsync(ct: Ct));
        Assert.Null(await kit.Summaries.StartAsync(ct: Ct)); // nothing left
    }

    [Fact]
    public async Task Resumed_job_counts_summarized_sources_as_done_and_sends_requests_only_for_the_rest()
    {
        var client = new SchemaAwareChatClient();
        await using var kit = await ImportKit.CreateAsync(client);
        await kit.CatalogAsync(new ImportRequest([Pack(kit, "One"), Pack(kit, "Two"), Pack(kit, "Three")], Depth: AiDepth.None));
        var ids = new[] { await SourceIdAsync(kit, "One"), await SourceIdAsync(kit, "Two"), await SourceIdAsync(kit, "Three") };
        // "One" was summarized before the restart.
        await using (var db = kit.Catalog.Db())
            await db.Sources.Where(s => s.Id == ids[0]).ExecuteUpdateAsync(u => u.SetProperty(s => s.Description, "Done before."), Ct);

        var job = await kit.Jobs.WaitAsync(await kit.Jobs.EnqueueAsync(SummarizeSourcesJob.JobType, "Summaries", new SourcesPayload(ids), ct: Ct), Ct);

        Assert.True(job.State == JobState.Completed, job.Error);
        Assert.Equal((3L, 3L), (job.Done, job.Total));
        Assert.Equal(2, client.Prompts.Count(p => p.Contains(PackPrompt)));
        await using var check = kit.Catalog.Db();
        Assert.Equal("Done before.", await check.Sources.Where(s => s.Id == ids[0]).Select(s => s.Description).SingleAsync(Ct));
    }

    [Fact]
    public async Task A_source_and_its_nested_sources_only()
    {
        await using var c = await TestCatalog.CreateAsync();
        var archive = await TestData.SourceAsync(c, 1, s => s.DisplayName = "Archive");
        var nested = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Nested"; s.ParentSourceId = archive.Id; });
        var deeper = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Deeper"; s.ParentSourceId = nested.Id; s.Description = "Has one."; });
        var deepest = await TestData.SourceAsync(c, 1, s => { s.DisplayName = "Deepest"; s.ParentSourceId = deeper.Id; });
        var empty = await TestData.SourceAsync(c, 0, s => { s.DisplayName = "Empty"; s.ParentSourceId = archive.Id; });
        var other = await TestData.SourceAsync(c, 1, s => s.DisplayName = "Other");
        var service = new SourceSummaryService(c.Store, null!, null!) { IsAvailable = () => true };

        Assert.Equal([archive.Id, nested.Id, deepest.Id], await service.UnsummarizedAsync(archive.Id, Ct));
        Assert.Equal([deepest.Id], await service.UnsummarizedAsync(deeper.Id, Ct));
        Assert.Equal([archive.Id, nested.Id, deepest.Id, other.Id], await service.UnsummarizedAsync(ct: Ct));
        Assert.DoesNotContain(empty.Id, await service.UnsummarizedAsync(ct: Ct)); // nothing to summarize
    }

    [Fact]
    public async Task Does_not_start_without_a_model()
    {
        await using var kit = await ImportKit.CreateAsync(chat: null);
        await kit.CatalogAsync(new ImportRequest([Pack(kit, "Alpha")], Depth: AiDepth.None));

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Summaries.StartAsync(ct: Ct));

        Assert.Equal(SourceSummaryService.Unavailable, e.Message);
        await using var db = kit.Catalog.Db();
        Assert.False(await db.Jobs.AnyAsync(j => j.Type == SummarizeSourcesJob.JobType, Ct));
    }
}
