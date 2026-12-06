using AssetManager.AI.Import;
using AssetManager.AI.Runtime;
using AssetManager.Core.Jobs;
using AssetManager.Data;
using Microsoft.EntityFrameworkCore;

namespace AssetManager.AI.Enrichment;

/// <summary>
/// Pack summaries after import (spec "Pack summaries after import", design D17): finds the catalog sources without a
/// pack summary (no description) that have assets, and queues the AI pack pass for them. It refuses to start without a
/// usable model.
/// </summary>
public sealed class SourceSummaryService(CatalogStore catalog, IJobQueue jobs, AiRuntime runtime)
{
    public const string Unavailable = "No AI model is available. Install or start a model in Settings to summarize sources.";

    /// <summary>A chat model is configured and did not fail to start (it may still be loading). Tests replace it.</summary>
    public Func<bool> IsAvailable { get; init; } = () => runtime.ChatConfigured && !runtime.ChatFailed;

    public bool Available => IsAvailable();

    /// <summary>
    /// The sources without a summary: all of them, or <paramref name="rootId"/> and the sources nested in it. Only sources
    /// with assets count (the pack pass skips the others). Parents come before their nested sources.
    /// </summary>
    public async Task<IReadOnlyList<long>> UnsummarizedAsync(long? rootId = null, CancellationToken ct = default)
    {
        await using var db = catalog.CreateDbContext();
        var rows = await db.Sources.AsNoTracking()
            .Select(s => new { s.Id, s.ParentSourceId, Open = s.Description == null && db.Assets.Any(a => a.SourceId == s.Id) })
            .OrderBy(s => s.Id).ToListAsync(ct);
        IEnumerable<long> scope;
        if (rootId is { } root)
        {
            var children = rows.Where(r => r.ParentSourceId is not null).ToLookup(r => r.ParentSourceId!.Value, r => r.Id);
            var subtree = new List<long>();
            var stack = new Stack<long>();
            if (rows.Any(r => r.Id == root)) stack.Push(root);
            while (stack.Count > 0)
            {
                var id = stack.Pop();
                subtree.Add(id);
                foreach (var child in children[id].Reverse()) stack.Push(child);
            }
            scope = subtree;
        }
        else scope = rows.Select(r => r.Id);
        var open = rows.Where(r => r.Open).Select(r => r.Id).ToHashSet();
        return scope.Where(open.Contains).ToList();
    }

    /// <summary>Queues the pack pass for the sources without a summary (all, or a source and its nested sources).</summary>
    /// <returns>The job id, or null when nothing is left to summarize.</returns>
    public async Task<long?> StartAsync(long? rootId = null, CancellationToken ct = default)
    {
        if (!Available) throw new InvalidOperationException(Unavailable);
        var ids = await UnsummarizedAsync(rootId, ct);
        if (ids.Count == 0) return null;
        string title;
        if (ids.Count == 1)
        {
            await using var db = catalog.CreateDbContext();
            var name = await db.Sources.Where(s => s.Id == ids[0]).Select(s => s.DisplayName).FirstAsync(ct);
            title = $"AI pack summary of {name}";
        }
        else title = $"AI pack summaries of {ids.Count} sources";
        return await jobs.EnqueueAsync(SummarizeSourcesJob.JobType, title, new SourcesPayload([.. ids]), ct: ct);
    }
}
