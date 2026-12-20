using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Data;

/// <summary>
/// Remembers the network cards of every overflow server that has been reached, across restarts:
/// a sleeping server cannot be asked for them.
/// </summary>
public sealed class OverflowServerStore
{
    private const string DataFileName = "overflow-servers.json";

    private readonly IApplicationPaths _appPaths;
    private readonly ILogger<OverflowServerStore> _logger;
    private readonly object _lock = new();
    private readonly Dictionary<string, string[]> _macAddresses = new(StringComparer.OrdinalIgnoreCase);
    private bool _isLoaded;

    public OverflowServerStore(IApplicationPaths applicationPaths, ILogger<OverflowServerStore> logger)
    {
        _appPaths = applicationPaths;
        _logger = logger;
    }

    /// <summary>
    /// Gets a server's network cards.
    /// </summary>
    /// <param name="address">The server's stats address.</param>
    /// <returns>Their MAC addresses; empty for a server never reached.</returns>
    internal IReadOnlyList<string> Recall(string address)
    {
        lock (_lock)
        {
            Load();
            return _macAddresses.GetValueOrDefault(address) ?? Array.Empty<string>();
        }
    }

    /// <summary>
    /// Keeps a server's network cards. Writes only what changed.
    /// </summary>
    /// <param name="address">The server's stats address.</param>
    /// <param name="macAddresses">Their MAC addresses, as it just reported them.</param>
    internal void Remember(string address, IReadOnlyList<string> macAddresses)
    {
        if (macAddresses.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            Load();
            if (_macAddresses.TryGetValue(address, out var known) && known.SequenceEqual(macAddresses, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            _macAddresses[address] = macAddresses.ToArray();
            try
            {
                var path = GetDataFilePath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(_macAddresses));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still known until the next restart.
                _logger.LogError(ex, "Could not save the network address of overflow server {Address}", address);
            }
        }
    }

    private string GetDataFilePath()
        => Path.GetFullPath(Path.Join(_appPaths.DataPath, "plugins", "data", "TranscodeGuard", DataFileName));

    private void Load()
    {
        if (_isLoaded)
        {
            return;
        }

        _isLoaded = true;
        try
        {
            var path = GetDataFilePath();
            if (!File.Exists(path))
            {
                return;
            }

            foreach (var (address, macAddresses) in JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path)) ?? new())
            {
                _macAddresses[address] = macAddresses;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Learned again the next time the server answers.
            _logger.LogError(ex, "Could not read the saved overflow servers");
        }
    }
}
