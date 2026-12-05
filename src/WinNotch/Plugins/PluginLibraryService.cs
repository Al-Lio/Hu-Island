using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace WinNotch.Plugins;

/// <summary>
/// Offline plugin library. WinNotch is a fully local build: the online catalog
/// and downloader are intentionally disabled. Only plugins already installed
/// under %AppData%\WinNotch\Plugins are visible.
/// </summary>
public class PluginLibraryService
{
    private readonly List<PluginManifest> _availablePlugins = new();

    public IReadOnlyList<PluginManifest> AvailablePlugins => _availablePlugins.AsReadOnly();

    public event Action? LibraryUpdated;

    public string? LastError { get; private set; }

    public PluginLibraryService()
    {
        LastError = "Offline build — the online plugin catalog is disabled.";
    }

    public PluginManifest? GetAvailablePlugin(string pluginId)
        => _availablePlugins.FirstOrDefault(plugin => plugin.Id == pluginId);

    public PluginManifest? ReadInstalledManifest(string pluginId, string targetDirectory)
    {
        var manifestPath = Path.Combine(
            targetDirectory,
            SanitizeFileName(pluginId),
            "manifest.json");

        if (!File.Exists(manifestPath))
            return null;

        try
        {
            var json = File.ReadAllText(manifestPath);
            return JsonSerializer.Deserialize<PluginManifest>(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// No-op in the offline build. Kept so the plugin manager can still show a
    /// clear message instead of crashing when its Refresh button is pressed.
    /// </summary>
    public Task<bool> RefreshLibraryAsync(string? customUrl = null)
    {
        LastError = "Offline build — the online plugin catalog is disabled.";
        LibraryUpdated?.Invoke();
        return Task.FromResult(false);
    }

    /// <summary>
    /// Downloads are disabled in the offline build.
    /// </summary>
    public Task<string?> DownloadPluginAsync(string pluginId, string targetDirectory, IProgress<double>? progress = null)
        => throw new InvalidOperationException("Plugin downloads are disabled in the offline build.");

    /// <summary>No remote versions exist in an offline build.</summary>
    public bool IsUpdateAvailable(string pluginId, string currentVersion) => false;

    public IEnumerable<PluginManifest> SearchPlugins(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return _availablePlugins;

        query = query.ToLowerInvariant();
        return _availablePlugins.Where(p =>
            p.Name.ToLowerInvariant().Contains(query) ||
            p.Description.ToLowerInvariant().Contains(query) ||
            p.Author.ToLowerInvariant().Contains(query));
    }

    public IEnumerable<PluginManifest> GetPluginsByCategory(PluginCategory category)
        => _availablePlugins.Where(p => p.Category == category);

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Join("_", name.Split(invalid, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.');
    }
}
