using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Browser;

/// <summary>
/// Keeps each browser script registered with JavaScript Injector while the setting it belongs to
/// is switched on.
/// </summary>
/// <remarks>
/// Registration happens at startup and when a setting changes, never per playback. Shutdown
/// leaves the registrations in place so the injector's configuration is not rewritten on every
/// restart.
/// </remarks>
public sealed class BrowserScriptRegistrar : IHostedService
{
    internal const string ScriptResourceName = "Jellyfin.Plugin.TranscodeGuard.Browser.TranscodeGuardBrowser.js";
    internal const string ShimScriptResourceName = "Jellyfin.Plugin.TranscodeGuard.Browser.TranscodeGuardMpvShim.js";
    internal const string ScriptName = "Transcode Guard Browser Install Warning";
    internal const string ShimScriptName = "Transcode Guard MPV Shim Auto-Select";

    private readonly JavaScriptInjectorBridge _bridge;
    private readonly Func<string, string> _scriptLoader;
    private readonly ILogger<BrowserScriptRegistrar> _logger;
    private readonly object _lock = new();
    private readonly HashSet<string> _registered = new(StringComparer.Ordinal);

    private readonly BrowserScript _warning = new(
        ScriptId,
        ScriptName,
        ScriptResourceName,
        RequiresAuthentication: true,
        "Browser install warning",
        "Jellyfin Web sessions get the normal Transcode Guard message instead.");

    // Public, so it is in place before Jellyfin Web starts. A script that requires authentication is
    // only fetched after sign-in, when the playback manager it needs has already been handed out.
    private readonly BrowserScript _shim = new(
        ShimScriptId,
        ShimScriptName,
        ShimScriptResourceName,
        RequiresAuthentication: false,
        "MPV Shim auto-select",
        "Viewers have to pick their MPV Shim in the cast menu themselves.");

    private Plugin? _plugin;

    public BrowserScriptRegistrar(ILogger<BrowserScriptRegistrar> logger)
        : this(new JavaScriptInjectorBridge(), LoadScript, logger)
    {
    }

    internal BrowserScriptRegistrar(
        JavaScriptInjectorBridge bridge,
        Func<string, string> scriptLoader,
        ILogger<BrowserScriptRegistrar> logger)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _scriptLoader = scriptLoader ?? throw new ArgumentNullException(nameof(scriptLoader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Gets the install warning script's ID in JavaScript Injector. Stable across restarts, so
    /// registering again replaces the stored script instead of adding a copy.
    /// </summary>
    internal static string ScriptId { get; } = Plugin.PluginId.ToString("D") + "-browser-client";

    /// <summary>
    /// Gets the MPV Shim script's ID in JavaScript Injector, stable for the same reason.
    /// </summary>
    internal static string ShimScriptId { get; } = Plugin.PluginId.ToString("D") + "-mpv-shim";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _plugin = Plugin.Instance;
        if (_plugin == null)
        {
            return Task.CompletedTask;
        }

        _plugin.ConfigurationChanged += OnConfigurationChanged;
        Apply(_plugin.Configuration);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_plugin != null)
        {
            _plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Registers each script when its setting is on and it is not yet registered, and removes it
    /// when the setting is switched off. A failed registration is retried on the next
    /// configuration change.
    /// </summary>
    /// <param name="config">The current configuration.</param>
    internal void Apply(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_lock)
        {
            if (config.EnableBrowserInstallNag
                && !string.IsNullOrWhiteSpace(config.BrowserInstallUrl)
                && BrowserNagRules.NormalizeInstallUrl(config.BrowserInstallUrl) == null)
            {
                _logger.LogWarning(
                    "Browser install warning URL {InstallUrl} is not an absolute http or https link, so the warning is shown without an install button",
                    config.BrowserInstallUrl);
            }

            Apply(_warning, config.EnableBrowserInstallNag);
            Apply(_shim, config.EnableMpvShimAutoSelect);
        }
    }

    private void Apply(BrowserScript script, bool enabled)
    {
        if (enabled == _registered.Contains(script.Id))
        {
            return;
        }

        if (!enabled)
        {
            _bridge.Unregister(script.Id);
            _registered.Remove(script.Id);
            _logger.LogInformation("{Feature} switched off; removed its script from JavaScript Injector", script.Feature);
            return;
        }

        // Registering at every startup also replaces the stored script after a plugin upgrade.
        var result = Register(script);
        switch (result.Status)
        {
            case InjectorRegistrationStatus.Registered:
                _registered.Add(script.Id);
                _logger.LogInformation(
                    "JavaScript Injector detected; registered the script for {Feature} ({ScriptId})",
                    script.Feature,
                    script.Id);
                break;
            case InjectorRegistrationStatus.NotInstalled:
                _logger.LogWarning(
                    "{Feature} is enabled, but the Jellyfin JavaScript Injector plugin was not found. {Consequence}",
                    script.Feature,
                    script.WithoutIt);
                break;
            default:
                _logger.LogWarning(
                    "{Feature} is enabled, but registering its script with JavaScript Injector failed ({Reason}). {Consequence}",
                    script.Feature,
                    result.Detail,
                    script.WithoutIt);
                break;
        }
    }

    private InjectorRegistrationResult Register(BrowserScript script)
    {
        string source;
        try
        {
            source = _scriptLoader(script.ResourceName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return InjectorRegistrationResult.Failed("the embedded browser script could not be read: " + ex.Message);
        }

        return _bridge.Register(new InjectorScript(
            script.Id,
            script.Name,
            source,
            script.RequiresAuthentication,
            Plugin.PluginId.ToString("D"),
            Plugin.Instance?.Name ?? "Transcode Guard",
            Plugin.Instance?.Version.ToString() ?? typeof(Plugin).Assembly.GetName().Version?.ToString() ?? string.Empty));
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration configuration)
    {
        // Saving the settings page must never fail because the optional injector misbehaved.
        try
        {
            if (configuration is PluginConfiguration config)
            {
                Apply(config);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Error updating the browser script registrations");
        }
    }

    internal static string LoadScript(string resourceName)
    {
        using var stream = typeof(BrowserScriptRegistrar).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("Embedded resource " + resourceName + " is missing");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed record BrowserScript(
        string Id,
        string Name,
        string ResourceName,
        bool RequiresAuthentication,
        string Feature,
        string WithoutIt);
}
