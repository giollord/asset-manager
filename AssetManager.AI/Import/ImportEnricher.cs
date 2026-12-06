using AssetManager.AI.Enrichment;
using AssetManager.AI.Runtime;
using AssetManager.Core.Domain;
using AssetManager.Core.Jobs;
using AssetManager.Data;
using AssetManager.Data.Services;
using AssetManager.Processing.Handlers;
using AssetManager.Processing.Locations;
using AssetManager.Processing.Settings;
using AssetManager.Processing.Sprites;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AssetManager.AI.Import;

/// <summary>
/// The AI stages of an import (design D7/D8): the pack pass once per source, then the item pass for every asset
/// still pending. Results are written as they arrive, so the import preview fills in live; a failed request marks
/// only its items failed. All requests go through <see cref="AiQueue.Chat"/>, so pausing the queue pauses imports.
/// </summary>
public sealed class ImportEnricher(
    CatalogStore catalog,
    AiQueue queue,
    AiRuntime runtime,
    ILocationResolver resolver,
    HandlerRegistry handlers,
    ClassificationSettings classification,
    PreviewSettings previewSettings,
    IPreviewRerenderer rerenderer,
    ILogger<ImportEnricher>? logger = null,
    ITextureMatcher? textures = null)
{
    private readonly ILogger _log = logger ?? (ILogger)NullLogger.Instance;

    /// <summary>The chat client to use; null when no model is ready. Tests replace it.</summary>
    public Func<Microsoft.Extensions.AI.IChatClient?> Chat { get; init; } = () => queue.Chat;

    /// <summary>Loads the configured chat model when it is not running (design D16; tests replace it).</summary>
    public Func<CancellationToken, Task> LoadModel { get; init; } = ct => runtime.EnsureChatAsync(ct);

    /// <summary>How many AI requests to run at once: the chat server's slots. Tests replace it.</summary>
    public Func<int> Parallelism { get; init; } = () => runtime.Chat.Parallel;

    /// <summary>Input modalities of the running model. Tests replace it.</summary>
    public Func<AiModalities> Modalities { get; init; } = () => runtime.Chat.Modalities;

    /// <summary>The app settings (consensus thresholds). Tests replace it.</summary>
    public Func<Core.Settings.AppSettings> Settings { get; init; } = () => runtime.Settings;

    /// <summary>
    /// <see cref="ImportSession.StagedThrough"/> once the pack pass (4) or the item pass (5) is done. Stored values,
    /// independent of the stage numbers the job shows (the commit now comes before the AI stages).
    /// </summary>
    public const int PackPassDone = 4, ItemPassDone = 5;

    public async Task PackPassAsync(long sessionId, IJobProgress progress, int stage, int stageCount, CancellationToken ct)
    {
        var session = await SessionAsync(sessionId, ct);
        var sourceIds = await SourceIdsAsync(sessionId, ct);
        progress.SetStage(PackStage, stage, stageCount, sourceIds.Count);
        if (session.AiDepth != AiDepth.None && session.StagedThrough < PackPassDone) await WaitForModelAsync(progress, ct);
        if (session.AiDepth == AiDepth.None || session.StagedThrough >= PackPassDone || Chat() is not { } client)
        {
            // Only when this pass actually needed the model: a resumed job skips a finished pass without waiting for it.
            if (session.AiDepth != AiDepth.None && session.StagedThrough < PackPassDone && Chat() is null) await NotEnrichedAsync(sessionId, progress, ct);
            progress.Advance(sourceIds.Count);
            await MarkStageAsync(sessionId, PackPassDone, ct);
            return;
        }
        var chat = new StructuredChat(client, _log);
        var classifier = new FileClassifier(await classification.GetAsync(ct));

        // Sources are picked one at a time: the list can change while the pass runs (a commit queued by an earlier
        // version can replace a staged source with an existing one, which then needs the pass instead).
        var attempted = new HashSet<long>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var current = await SourceIdsAsync(sessionId, ct);
            if (current.FirstOrDefault(id => !attempted.Contains(id)) is not (var sourceId and not 0)) break;
            attempted.Add(sourceId);
            if (attempted.Count > sourceIds.Count) progress.SetTotal(attempted.Count);
            await SummarizeSourceAsync(chat, classifier, sourceId, session.Instruction, session.AiDepth == AiDepth.PackOnly, progress, ct);
        }
        await MarkStageAsync(sessionId, PackPassDone, ct);
        catalog.NotifyContentChanged();
    }

    /// <summary>
    /// The pack pass for one source (import and "pack summaries after import", design D17). Skips a source that already
    /// has a description (done before a restart) or has nothing to summarize. <paramref name="packDepth"/>: pending
    /// assets count as enriched at pack depth ("Pack summary only" imports).
    /// </summary>
    private async Task SummarizeSourceAsync(StructuredChat chat, FileClassifier classifier, long sourceId, string? instruction, bool packDepth,
        IJobProgress progress, CancellationToken ct)
    {
        await using var db = catalog.CreateDbContext();
        var source = await db.AllSources.FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (source is null) { progress.Advance(1); return; }
        if (source.Description is not null) { progress.Advance(1, source.DisplayName); return; } // done before a restart
        // Tags too: the assets can already have a pack tag (a shared tag of the import, AI tags copied from an identical asset).
        var assets = await db.AllAssets.Include(a => a.Files).Include(a => a.Tags).Where(a => a.SourceId == sourceId).ToListAsync(ct);
        var skips = await db.StagedSkips.AsNoTracking().Where(s => s.SourceId == sourceId).ToListAsync(ct);
        if (assets.Count == 0 && !skips.Any(s => s.Kind is SkipKind.Noted or SkipKind.Document)) { progress.Advance(1); return; }
        progress.SetCurrentItem(source.DisplayName);
        try
        {
            var input = await PackInputAsync(db, source, assets, skips, classifier, instruction, ct);
            var result = await PackPass.RunAsync(chat, input, Modalities().Vision, ct);
            var defaults = PackPass.Apply(source, input, result);
            var tags = await TagService.GetOrCreateAsync(db, defaults.Tags, ct);
            foreach (var asset in assets)
            {
                // Pack defaults are inherited at import (origin Import), so the item pass's own AI tags add to them.
                foreach (var tag in tags.Where(t => !asset.Tags.Any(x => x.TagId == t.Id && t.Id != 0) && !asset.Tags.Any(x => ReferenceEquals(x.Tag, t))))
                    asset.Tags.Add(new AssetTag { Tag = tag, Origin = TagOrigin.Import });
                if (asset.Style.Count == 0 && !asset.UserEdited.HasFlag(EditedFields.Style)) asset.Style = [.. defaults.Style];
                if (packDepth && asset.AiStatus == AiStatus.Pending)
                {
                    asset.AiStatus = AiStatus.Enriched;
                    asset.AiInputMode = AiInputMode.None;
                }
            }
            await SaveSurvivingAsync(db, ct);
        }
        catch (AiOutputException e)
        {
            progress.Fail($"source:{sourceId}", source.DisplayName, e.Message);
        }
        progress.Advance(1, source.DisplayName);
    }

    /// <summary>
    /// Pack summaries after import (spec "Pack summaries after import", design D17): the pack pass for the given sources
    /// that still have no description. The assets' AI status is left alone. A resumed job counts the summarized ones as done.
    /// </summary>
    public async Task SummarizeSourcesAsync(IReadOnlyList<long> sourceIds, IJobProgress progress, CancellationToken ct)
    {
        List<long> left;
        await using (var db = catalog.CreateDbContext())
        {
            var open = new HashSet<long>();
            foreach (var chunk in sourceIds.Chunk(500))
                open.UnionWith(await db.Sources.Where(s => chunk.Contains(s.Id) && s.Description == null).Select(s => s.Id).ToListAsync(ct));
            left = sourceIds.Where(open.Contains).ToList();
        }
        progress.ResumeStage(PackStage, 0, 1, sourceIds.Count, sourceIds.Count - left.Count);
        if (left.Count == 0) return;
        await WaitForModelAsync(progress, ct);
        if (Chat() is not { } client) throw new InvalidOperationException(SourceSummaryService.Unavailable);
        var chat = new StructuredChat(client, _log);
        var classifier = new FileClassifier(await classification.GetAsync(ct));
        foreach (var sourceId in left)
        {
            ct.ThrowIfCancellationRequested();
            await SummarizeSourceAsync(chat, classifier, sourceId, null, packDepth: false, progress, ct);
            catalog.NotifyContentChanged();
        }
    }

    /// <summary>The stage name of pack summaries.</summary>
    public const string PackStage = "AI pack pass";

    public async Task ItemPassAsync(long sessionId, IJobProgress progress, int stage, int stageCount, CancellationToken ct)
    {
        var session = await SessionAsync(sessionId, ct);
        var sourceIds = await SourceIdsAsync(sessionId, ct);
        List<long> pending;
        await using (var db = catalog.CreateDbContext())
            pending = await db.AllAssets.Where(a => sourceIds.Contains(a.SourceId) && a.AiStatus == AiStatus.Pending).OrderBy(a => a.SourceId).ThenBy(a => a.Id)
                .Select(a => a.Id).ToListAsync(ct);
        // A resumed pass counts the session's assets it already enriched (or failed) as done (design D6).
        int processed;
        await using (var db = catalog.CreateDbContext())
            processed = session.AiDepth == AiDepth.Full
                ? await db.AllAssets.CountAsync(a => sourceIds.Contains(a.SourceId) && (a.AiStatus == AiStatus.Enriched || a.AiStatus == AiStatus.Failed), ct)
                : 0;
        progress.ResumeStage(AiQueue.ItemStage, stage, stageCount, processed + pending.Count, processed);
        if (session.AiDepth == AiDepth.Full && pending.Count > 0) await WaitForModelAsync(progress, ct);
        if (session.AiDepth != AiDepth.Full || pending.Count == 0 || Chat() is not { } client)
        {
            if (pending.Count > 0 && session.AiDepth == AiDepth.Full && Chat() is null) await NotEnrichedAsync(sessionId, progress, ct);
            progress.Advance(pending.Count);
            await MarkStageAsync(sessionId, ItemPassDone, ct);
            return;
        }
        var chat = new StructuredChat(client, _log);
        var attempted = new HashSet<long>();
        while (pending.Count > 0)
        {
            attempted.UnionWith(pending);
            await EnrichAssetsAsync(chat, pending, session.Instruction, null, progress, ct);
            // A commit during this pass (queued by an earlier version) can turn assets of a replaced version pending again.
            sourceIds = await SourceIdsAsync(sessionId, ct);
            await using var db = catalog.CreateDbContext();
            pending = (await db.AllAssets.Where(a => sourceIds.Contains(a.SourceId) && a.AiStatus == AiStatus.Pending).OrderBy(a => a.Id)
                .Select(a => a.Id).ToListAsync(ct)).Where(id => !attempted.Contains(id)).ToList();
            if (pending.Count > 0) progress.SetTotal(processed + attempted.Count + pending.Count);
        }
        await ConsensusAsync(chat, await SourceIdsAsync(sessionId, ct), progress, ct);
        await PackTexturesAsync(await SourceIdsAsync(sessionId, ct), progress, ct);
        await MarkStageAsync(sessionId, ItemPassDone, ct);
    }

    /// <summary>
    /// The tag consensus step (design D2) for each source: shared tags and styles the AI accepts become source tags.
    /// A failed request only leaves a warning; the assets keep their own tags.
    /// </summary>
    public async Task ConsensusAsync(StructuredChat chat, IReadOnlyList<long> sourceIds, IJobProgress progress, CancellationToken ct)
    {
        var settings = Settings();
        if (!settings.ConsensusEnabled) return;
        foreach (var sourceId in sourceIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var accepted = await ConsensusPass.RunForSourceAsync(catalog, chat, sourceId, settings, Modalities().Vision, ct);
                if (accepted.Count > 0)
                {
                    _log.LogInformation("Source {Source}: consensus added source tags {Tags}", sourceId, string.Join(", ", accepted));
                    catalog.NotifyContentChanged();
                }
            }
            catch (Exception e) when (e is AiOutputException or HttpRequestException or System.ClientModel.ClientResultException or InvalidOperationException)
            {
                _log.LogWarning("Tag consensus for source {Source} failed: {Error}", sourceId, e.Message);
                progress.Warn($"consensus:{sourceId}", null, $"Source tags could not be suggested: {e.Message}");
            }
        }
    }

    /// <summary>"Suggest source tags" on the Sources page: the consensus step for the given sources.</summary>
    public async Task ConsensusForSourcesAsync(IReadOnlyList<long> sourceIds, IJobProgress progress, CancellationToken ct)
    {
        progress.SetStage("Suggesting source tags", 0, 1, sourceIds.Count);
        await WaitForModelAsync(progress, ct);
        if (Chat() is not { } client) throw new InvalidOperationException("No AI model is installed: source tags cannot be suggested.");
        var chat = new StructuredChat(client, _log);
        var settings = Settings();
        foreach (var sourceId in sourceIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Asked for explicitly: runs even when the automatic step is turned off.
                var accepted = await ConsensusPass.RunForSourceAsync(catalog, chat, sourceId, settings, Modalities().Vision, ct, force: true);
                if (accepted.Count > 0) catalog.NotifyContentChanged();
                progress.Advance(1, accepted.Count > 0 ? $"added {string.Join(", ", accepted)}" : null);
            }
            catch (AiOutputException e)
            {
                progress.Fail($"source:{sourceId}", null, e.Message);
                progress.Advance(1);
            }
        }
    }

    /// <summary>
    /// Runs the item pass for the given assets, grouped by source. Also used for AI corrections on a selection, where
    /// <paramref name="correction"/> is added to the instruction.
    /// </summary>
    public async Task EnrichAssetsAsync(StructuredChat chat, IReadOnlyList<long> assetIds, string? instruction, string? correction,
        IJobProgress progress, CancellationToken ct)
    {
        var options = await previewSettings.GetAsync(ct);
        var modalities = Modalities();
        var bySource = new List<(long SourceId, List<long> Ids)>();
        await using (var db = catalog.CreateDbContext())
        {
            var rows = await db.AllAssets.Where(a => assetIds.Contains(a.Id)).Select(a => new { a.Id, a.SourceId, a.Type }).ToListAsync(ct);
            bySource = rows.GroupBy(r => r.SourceId).Select(g => (g.Key, g.OrderBy(r => r.Type == AssetType.Model3D).ThenBy(r => r.Id).Select(r => r.Id).ToList())).ToList();
        }
        var fullInstruction = string.Join(" ", new[] { instruction, correction is null ? null : $"Correction from the user for these items: {correction}" }.Where(s => s is not null));
        var suggested = await new CatalogSettingsService(catalog).GetSuggestedTagsAsync(ct);

        // Work units: chunks of one source. Up to Parallelism() of them talk to the model at once (the server has that
        // many slots); applying and saving results is serialized, so new tags are not created twice.
        var units = new List<(long SourceId, ItemContext Context, long[] Chunk)>();
        var remaining = new Dictionary<long, int>();
        foreach (var (sourceId, ids) in bySource)
        {
            await using var db = catalog.CreateDbContext();
            var source = await db.AllSources.AsNoTracking().FirstAsync(s => s.Id == sourceId, ct);
            var context = new ItemContext(source.DisplayName, source.Description, fullInstruction.Length > 0 ? fullInstruction : null, suggested);
            foreach (var chunk in ids.Chunk(ItemPass.SheetSize)) units.Add((sourceId, context, chunk));
            remaining[sourceId] = (ids.Count + ItemPass.SheetSize - 1) / ItemPass.SheetSize;
        }
        using var save = new SemaphoreSlim(1, 1);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Parallelism()), CancellationToken = ct };
        await Parallel.ForEachAsync(units, parallel, async (unit, ct) =>
        {
            var (sourceId, context, chunk) = unit;
            await using var db = catalog.CreateDbContext();
            var assets = await db.AllAssets.Include(a => a.Files).Include(a => a.Tags).ThenInclude(t => t.Tag).Include(a => a.Source)
                .Where(a => chunk.Contains(a.Id)).ToListAsync(ct);
            var previews = (await db.Previews.AsNoTracking().Where(p => chunk.Contains(p.AssetId)).ToListAsync(ct)).ToLookup(p => p.AssetId);
            var inputs = assets.OrderBy(a => Array.IndexOf(chunk, a.Id))
                .Select(a => new ItemInput(a, handlers.For(a.Type).BuildAiInput(a, previews[a.Id].ToList()).Text, previews[a.Id].ToList())).ToList();
            progress.SetCurrentItem(string.Join(", ", inputs.Take(3).Select(i => i.Asset.Name)) + (inputs.Count > 3 ? ", ..." : ""));

            var requests = new List<(IReadOnlyList<ItemInput> Items, Func<Task<IReadOnlyList<ItemOutcome>>> Run)>();
            foreach (var model in inputs.Where(i => i.Asset.Type == AssetType.Model3D))
                requests.Add(([model], async () =>
                {
                    var r = await ModelEnrichment.EnrichAsync(chat, model, context, modalities, options, rerenderer, ct: ct,
                        textures: textures, textureOptions: TextureMatchOptions.From(Settings()));
                    foreach (var t in r.Textures)
                        _log.LogInformation("Texture for {Asset} / {Material}: {Choice} ({Confidence:0.00}) {Outcome}: {Reason}", model.Asset.Name, t.Material,
                            t.Chosen?.RelativePath ?? "none", t.Confidence, t.Attached ? "attached" : t.Suggested ? "suggested" : "not used", t.Reason);
                    return [r.Item];
                }));
            foreach (var request in ItemPass.Plan(inputs.Where(i => i.Asset.Type != AssetType.Model3D).ToList(), modalities))
                requests.Add((request.Items.Select(i => i.Input).ToList(), () => ItemPass.RunAsync(chat, request, context, options, ct)));

            foreach (var (items, run) in requests)
            {
                IReadOnlyList<ItemOutcome>? outcomes = null;
                Exception? error = null;
                try
                {
                    outcomes = await run();
                    // The AI thinks it is a sprite sheet: let the detector check, with the AI's counts as a candidate (design D3).
                    foreach (var o in outcomes)
                        if (ItemPass.SpriteHint(o.Result) is { } hint)
                            await SpriteSheetClassifier.RedetectWithHintAsync(resolver, o.Asset, hint, options, ct);
                }
                catch (Exception e) when (e is AiOutputException or HttpRequestException or System.ClientModel.ClientResultException
                                               or InvalidOperationException or IOException or InvalidDataException or AggregateException)
                {
                    error = e;
                }
                await save.WaitAsync(ct);
                try
                {
                    if (outcomes is not null)
                        foreach (var outcome in outcomes)
                        {
                            ItemPass.Apply(outcome);
                            await TagService.ReplaceOriginTagsAsync(db, outcome.Asset, outcome.Tags, TagOrigin.AI, ct);
                            queue.RecordItem(true);
                        }
                    else
                    {
                        // One item's failure (bad AI output, a failed re-render) fails only that item, not the import.
                        if (error is InvalidOperationException or IOException or InvalidDataException) _log.LogError(error, "AI item failed");
                        else _log.LogWarning("AI item request failed: {Error}", error!.Message);
                        ItemPass.MarkFailed(items.Select(i => i.Asset), error!.Message);
                        foreach (var i in items)
                        {
                            progress.Fail(i.Asset.Id.ToString(), i.Asset.Name, error.Message);
                            queue.RecordItem(false);
                        }
                    }
                    await SaveSurvivingAsync(db, ct);
                }
                finally
                {
                    save.Release();
                }
                progress.Advance(items.Count);
            }
            bool sourceDone;
            lock (remaining) sourceDone = --remaining[sourceId] == 0;
            if (sourceDone)
            {
                // Replacing the AI tags may have dropped an AI-origin row of a tag that is also a source tag (design D1).
                await save.WaitAsync(ct);
                try
                {
                    await using var apply = catalog.CreateDbContext();
                    await SourceTagService.ApplyAsync(apply, sourceId, ct);
                }
                finally
                {
                    save.Release();
                }
                catalog.NotifyContentChanged();
            }
        });
    }

    private async Task<PackInput> PackInputAsync(CatalogDbContext db, Source source, List<Asset> assets, List<StagedSkip> skips,
        FileClassifier classifier, string? instruction, CancellationToken ct)
    {
        var files = assets.Where(a => a.PrimaryFile is not null)
            .Select(a => new PackFile(a.PrimaryFile!.RelativePath, FileKind.Asset, a.Type))
            .Concat(skips.Where(s => s.Kind == SkipKind.Noted).Select(s => new PackFile(s.Path, FileKind.Noted, AssetType.Other)))
            .ToList();

        var docs = new List<SourceDocument>();
        foreach (var skip in skips.Where(s => s.Kind == SkipKind.Document && s.Location is not null).Take(12))
        {
            try
            {
                using var file = await resolver.ResolveAsync(skip.Location!, ct);
                docs.Add(DocumentExtractor.Extract(file.Path, skip.Path));
            }
            catch (Exception e) when (e is OriginalUnavailableException or IOException)
            {
                _log.LogDebug("Document {Path} unavailable: {Error}", skip.Path, e.Message);
            }
        }
        // Documents next to an archive or package on disk (pack.zip + license.txt).
        if (source.Kind != SourceKind.Folder && !source.Location.IsInContainer && resolver.GetOuterPath(source.Location) is { } outer)
            docs.AddRange(DocumentExtractor.FindNear(outer, classifier).Where(d => docs.All(x => x.Name != d.Name)));

        var ids = assets.Select(a => a.Id).ToList();
        var thumbs = await db.Previews.AsNoTracking()
            .Where(p => ids.Contains(p.AssetId) && (p.Kind == PreviewKind.Thumbnail || p.Kind == PreviewKind.UnityPreview) && p.Mime.StartsWith("image/"))
            .Select(p => new { p.AssetId, p.Kind, p.Mime, p.Bytes }).ToListAsync(ct);
        var samples = new List<AiImage>();
        var folders = new HashSet<string>();
        foreach (var asset in assets.OrderBy(a => a.Id))
        {
            if (samples.Count >= PackPass.MaxSamples) break;
            var folder = Path.GetDirectoryName(asset.PrimaryFile?.RelativePath ?? "") ?? "";
            if (!folders.Add(folder)) continue;
            var thumb = thumbs.FirstOrDefault(t => t.AssetId == asset.Id && t.Kind == PreviewKind.Thumbnail) ?? thumbs.FirstOrDefault(t => t.AssetId == asset.Id);
            if (thumb is not null) samples.Add(new AiImage(thumb.Mime, thumb.Bytes, asset.PrimaryFile?.RelativePath ?? asset.Name));
        }
        var suggested = await new CatalogSettingsService(catalog).GetSuggestedTagsAsync(ct);
        return new PackInput(source.DisplayName, source.Kind, files, docs, samples, source.Store.StoreId is null ? null : source.Store, instruction, suggested);
    }

    /// <summary>How long the AI stages wait for a configured model that is still loading.</summary>
    public TimeSpan ModelStartTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Loads the configured chat model if it is not running yet (models load when first needed, design D16) and waits
    /// for it, so a job does not take "no chat client" for "no model installed". Returns at once without a configured
    /// model, and when the model failed to load.
    /// </summary>
    public async Task WaitForModelAsync(IJobProgress progress, CancellationToken ct)
    {
        if (Chat() is not null || !runtime.ChatConfigured) return;
        progress.SetCurrentItem("Loading the AI model...");
        await LoadModel(ct);
        var deadline = DateTime.UtcNow + ModelStartTimeout;
        while (Chat() is null && runtime.ChatConfigured && !runtime.ChatFailed && DateTime.UtcNow < deadline)
            await Task.Delay(250, ct);
    }

    /// <summary>
    /// Saves AI results, leaving out rows the commit removed meanwhile: a new package version replaces staged assets
    /// and sources with the existing ones, which the passes then pick up as pending.
    /// </summary>
    private async Task SaveSurvivingAsync(CatalogDbContext db, CancellationToken ct)
    {
        var assetIds = db.ChangeTracker.Entries<Asset>().Where(e => e.State != EntityState.Added).Select(e => e.Entity.Id).ToList();
        var sourceIds = db.ChangeTracker.Entries<Source>().Where(e => e.State != EntityState.Added).Select(e => e.Entity.Id).ToList();
        var aliveAssets = (await db.AllAssets.Where(a => assetIds.Contains(a.Id)).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
        var aliveSources = (await db.AllSources.Where(s => sourceIds.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            var gone = entry.Entity switch
            {
                Asset a => entry.State != EntityState.Added && !aliveAssets.Contains(a.Id),
                AssetTag t => assetIds.Contains(t.AssetId) && !aliveAssets.Contains(t.AssetId),
                Source src => entry.State != EntityState.Added && !aliveSources.Contains(src.Id),
                _ => false,
            };
            if (gone)
                entry.State = EntityState.Detached;
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException e)
        {
            _log.LogInformation("AI results for rows removed by the commit were dropped: {Error}", e.Message);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>The assets of <paramref name="assetIds"/> still waiting for enrichment, in the given order.</summary>
    private async Task<List<long>> PendingAsync(IReadOnlyList<long> assetIds, CancellationToken ct)
    {
        var pending = new HashSet<long>();
        await using var db = catalog.CreateDbContext();
        foreach (var chunk in assetIds.Chunk(500))
            pending.UnionWith(await db.AllAssets.Where(a => chunk.Contains(a.Id) && a.AiStatus == AiStatus.Pending).Select(a => a.Id).ToListAsync(ct));
        return assetIds.Where(pending.Contains).ToList();
    }

    /// <summary>
    /// Enriches a selection outside an import (re-import with re-enrichment, AI corrections): the "ai.enrich" job.
    /// Without a model the pending assets become "not enriched" with one warning.
    /// </summary>
    public async Task EnrichSelectionAsync(IReadOnlyList<long> assetIds, string? instruction, string? correction, IJobProgress progress, CancellationToken ct)
    {
        // The callers mark the selection pending before queueing it, and each enriched (or failed) asset leaves that state,
        // so a resumed job continues with what is still pending, and counts the rest as done (spec "Background processing
        // and progress", design D6).
        var pending = await PendingAsync(assetIds, ct);
        progress.ResumeStage(AiQueue.ItemStage, 0, 1, assetIds.Count, assetIds.Count - pending.Count);
        if (pending.Count > 0) await WaitForModelAsync(progress, ct);
        if (pending.Count == 0 || Chat() is not { } client)
        {
            await using var db = catalog.CreateDbContext();
            var n = 0;
            foreach (var chunk in pending.Chunk(500))
                n += await db.AllAssets.Where(a => chunk.Contains(a.Id) && a.AiStatus == AiStatus.Pending)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.AiStatus, AiStatus.NotEnriched), ct);
            if (n > 0) progress.Warn("ai", null, "No AI model is installed: assets are cataloged without AI enrichment (\"not enriched\").");
            progress.Advance(pending.Count);
            return;
        }
        var chat = new StructuredChat(client, _log);
        await EnrichAssetsAsync(chat, pending, instruction, correction, progress, ct);
        await ConsensusAsync(chat, await WholeSourcesAsync(assetIds, ct), progress, ct);
        await using (var db = catalog.CreateDbContext())
        {
            var sources = new List<long>();
            foreach (var chunk in assetIds.Chunk(500))
                sources.AddRange(await db.AllAssets.Where(a => chunk.Contains(a.Id)).Select(a => a.SourceId).Distinct().ToListAsync(ct));
            await PackTexturesAsync(sources.Distinct().ToList(), progress, ct);
        }
    }

    /// <summary>
    /// Pack texture suggestions (spec "Pack texture suggestions", design D20) after the AI item pass: no AI request, only
    /// what the source's models already use. A failure only leaves a warning.
    /// </summary>
    public async Task PackTexturesAsync(IReadOnlyList<long> sourceIds, IJobProgress progress, CancellationToken ct)
    {
        if (textures is null || !Settings().TextureMatchEnabled) return;
        foreach (var sourceId in sourceIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var made = await textures.SuggestFromPackAsync(sourceId, ct);
                if (made == 0) continue;
                _log.LogInformation("Source {Source}: {Count} pack texture suggestions", sourceId, made);
                catalog.NotifyContentChanged();
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or DbUpdateException)
            {
                _log.LogWarning("Pack texture suggestions for source {Source} failed: {Error}", sourceId, e.Message);
                progress.Warn($"pack-textures:{sourceId}", null, $"Pack textures could not be suggested: {e.Message}");
            }
        }
    }

    /// <summary>The sources all of whose assets are in <paramref name="assetIds"/> (re-enriching a whole source runs the consensus step).</summary>
    private async Task<List<long>> WholeSourcesAsync(IReadOnlyList<long> assetIds, CancellationToken ct)
    {
        await using var db = catalog.CreateDbContext();
        var selected = new Dictionary<long, int>();
        foreach (var chunk in assetIds.Distinct().Chunk(500))
            foreach (var g in await db.AllAssets.Where(a => chunk.Contains(a.Id)).GroupBy(a => a.SourceId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct))
                selected[g.Key] = selected.GetValueOrDefault(g.Key) + g.Count;
        var whole = new List<long>();
        foreach (var (sourceId, count) in selected)
            if (await db.AllAssets.CountAsync(a => a.SourceId == sourceId && a.Included, ct) == count) whole.Add(sourceId);
        return whole;
    }

    private async Task NotEnrichedAsync(long sessionId, IJobProgress progress, CancellationToken ct)
    {
        var sourceIds = await SourceIdsAsync(sessionId, ct);
        await using var db = catalog.CreateDbContext();
        var n = await db.AllAssets.Where(a => sourceIds.Contains(a.SourceId) && a.AiStatus == AiStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.AiStatus, AiStatus.NotEnriched), ct);
        if (n > 0) progress.Warn("ai", null, "No AI model is installed: assets are cataloged without AI enrichment (\"not enriched\").");
    }

    private async Task<ImportSession> SessionAsync(long sessionId, CancellationToken ct)
    {
        await using var db = catalog.CreateDbContext();
        return await db.ImportSessions.AsNoTracking().FirstAsync(s => s.Id == sessionId, ct);
    }

    /// <summary>The session's sources: staged ones, or (after the commit) the committed sources it created or imported into.</summary>
    private async Task<List<long>> SourceIdsAsync(long sessionId, CancellationToken ct)
    {
        await using var db = catalog.CreateDbContext();
        return await SessionSourceIdsAsync(db, sessionId, ct);
    }

    /// <summary>The sources an import session enriches: staged, committed, or the existing source it imports into.</summary>
    public static async Task<List<long>> SessionSourceIdsAsync(CatalogDbContext db, long sessionId, CancellationToken ct)
    {
        // Files imported into an existing source are committed into it before the AI stages run.
        var into = await db.ImportSessions.Where(s => s.Id == sessionId).Select(s => s.IntoSourceId).FirstOrDefaultAsync(ct);
        return await db.AllSources.Where(s => s.ImportSessionId == sessionId || s.CommittedFromSessionId == sessionId || s.Id == into)
            .OrderBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
    }

    private async Task MarkStageAsync(long sessionId, int through, CancellationToken ct)
    {
        await using var db = catalog.CreateDbContext();
        await db.ImportSessions.Where(s => s.Id == sessionId && s.StagedThrough < through).ExecuteUpdateAsync(u => u.SetProperty(s => s.StagedThrough, through), ct);
    }
}
