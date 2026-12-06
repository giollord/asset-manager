using AssetManager.Core.Platform;
using AssetManager.Processing.Export;
using Microsoft.Extensions.DependencyInjection;

namespace AssetManager.Shared.Services;

/// <summary>"Show in Explorer" and "Copy path" for an asset's primary file (specs "Show in Explorer", "Copy the full path", design D16).</summary>
public static class RevealActions
{
    /// <summary>The note shown when the file cannot be revealed.</summary>
    public const string DriveNotAttached = "The drive is not attached";

    /// <summary>What Explorer would select, or null when the drive is not attached (or there is no file explorer).</summary>
    public static async Task<string?> TargetAsync(IServiceProvider services, long assetId)
    {
        if (services.GetService<AssetExporter>() is not { } exporter || services.GetService<IShellService>() is not { } shell) return null;
        return await exporter.RevealTargetAsync(assetId, shell.CanBrowseInto);
    }

    public static Task RevealAsync(IServiceProvider services, string target) => services.GetRequiredService<IShellService>().RevealAsync(target);

    /// <summary>The full path with containers as folders, or null when its drive was never seen.</summary>
    public static async Task<string?> FullPathAsync(IServiceProvider services, long assetId) =>
        services.GetService<AssetExporter>() is { } exporter ? await exporter.FullPathAsync(assetId) : null;
}
