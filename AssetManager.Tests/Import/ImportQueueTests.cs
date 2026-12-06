using AssetManager.AI.Import;
using AssetManager.Core.Domain;
using AssetManager.Core.Jobs;
using AssetManager.Processing.Import;
using ImageMagick;
using Microsoft.EntityFrameworkCore;

namespace AssetManager.Tests.Import;

/// <summary>Spec "Queued imports reach the catalog in order" (design D18).</summary>
public class ImportQueueTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Folder(ImportKit kit, string name, int count = 4)
    {
        for (var i = 0; i < count; i++)
            kit.Catalog.Dir.Write($"{name}/img{i}.png", ImportStagingTests.Png(new MagickColor((byte)(i * 50), 80, (byte)(name.Length * 20)), 32));
        return Path.Combine(kit.Catalog.Dir.Path, name);
    }

    [Fact]
    public async Task Two_queued_imports_of_the_same_folder_add_the_files_once()
    {
        await using var kit = await ImportKit.CreateAsync();
        var folder = Folder(kit, "Pack");

        // Started back to back: the job queue could run both at once (two CPU workers).
        var first = await kit.Imports.StartAsync(new ImportRequest([folder], Depth: AiDepth.None), Ct);
        var second = await kit.Imports.StartAsync(new ImportRequest([folder], Depth: AiDepth.None), Ct);
        var jobs = await Task.WhenAll(kit.Jobs.WaitAsync(first.JobId!.Value, Ct), kit.Jobs.WaitAsync(second.JobId!.Value, Ct));

        Assert.All(jobs, j => Assert.True(j.State == JobState.Completed, j.Error));
        await using var db = kit.Catalog.Db();
        Assert.Equal(4, await db.Assets.CountAsync(Ct));
        Assert.Equal(4, await db.StagedSkips.CountAsync(s => s.SessionId == second.Id && s.Kind == SkipKind.Duplicate, Ct));
    }

    [Fact]
    public async Task An_import_waits_for_an_earlier_running_one_but_not_for_an_interrupted_one()
    {
        await using var kit = await ImportKit.CreateAsync();
        // An earlier import still before its commit, whose job is "running" (a row the queue does not run).
        var earlier = await kit.Stager.CreateSessionAsync(new ImportRequest([Folder(kit, "Earlier")], Depth: AiDepth.None), Ct);
        long fakeJob;
        await using (var db = kit.Catalog.Db())
        {
            var job = new Job { Type = ImportJob.JobType, Title = "Import Earlier", State = JobState.Running, CreatedAt = DateTime.UtcNow, PayloadJson = "{}" };
            db.Jobs.Add(job);
            await db.SaveChangesAsync(Ct);
            fakeJob = job.Id;
            await db.ImportSessions.Where(s => s.Id == earlier.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.JobId, fakeJob), Ct);
        }

        var later = await kit.Imports.StartAsync(new ImportRequest([Folder(kit, "Later")], Depth: AiDepth.None), Ct);

        await WaitUntilAsync(() => kit.Hub.Get(later.JobId!.Value)?.CurrentItem == ImportJob.WaitingText);
        await Task.Delay(700, Ct); // still waiting a poll later
        Assert.Equal(ImportJob.WaitingText, kit.Hub.Get(later.JobId!.Value)?.CurrentItem);
        await using (var db = kit.Catalog.Db())
            Assert.Equal(0, await db.Assets.CountAsync(Ct));

        // The earlier import stops (an error, or closing the app): the later one no longer waits.
        await using (var db = kit.Catalog.Db())
            await db.Jobs.Where(j => j.Id == fakeJob).ExecuteUpdateAsync(u => u.SetProperty(j => j.State, JobState.Failed), Ct);
        var done = await kit.Jobs.WaitAsync(later.JobId!.Value, Ct);

        Assert.True(done.State == JobState.Completed, done.Error);
        await using (var db = kit.Catalog.Db())
            Assert.Equal(4, await db.Assets.CountAsync(Ct));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException();
            await Task.Delay(25, Ct);
        }
    }
}
