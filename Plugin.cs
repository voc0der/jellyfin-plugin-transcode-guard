using System;
using System.Collections.Generic;
using Jellyfin.Plugin.TranscodeGuard.Browser;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.TranscodeGuard;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public override string Name => "Transcode Guard";

    public override Guid Id => PluginId;

    public override string Description => "Nags users when they transcode due to unsupported formats (but allows bitrate transcoding)";

    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// Reads the settings as they are now, or null while the plugin is not loaded.
    /// </summary>
    internal static PluginConfiguration? CurrentConfiguration() => Instance?.Configuration;

    internal static Guid PluginId { get; } = Guid.Parse("2ce6b237-2610-4dfd-a34b-3f4c2ac64a88");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
            }
        };
    }

    public override void OnUninstalling()
    {
        // Take the browser scripts out of JavaScript Injector with the plugin; the injector
        // outlives it and would otherwise keep serving them.
        var injector = new JavaScriptInjectorBridge();
        injector.Unregister(BrowserScriptRegistrar.ScriptId);
        injector.Unregister(BrowserScriptRegistrar.ShimScriptId);

        base.OnUninstalling();
    }
}
