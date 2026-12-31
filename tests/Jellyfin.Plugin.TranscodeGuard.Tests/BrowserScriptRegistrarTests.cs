using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TranscodeGuard.Browser;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

// StartAsync reads Plugin.Instance, which the playback monitor tests also install.
[Collection(PlaybackMonitorCollection.Name)]
public sealed class BrowserScriptRegistrarTests : IDisposable
{
    private readonly Plugin? _previousPlugin = Plugin.Instance;
    private readonly string _root = Directory.CreateTempSubdirectory("transcode-guard-registrar-").FullName;

    public void Dispose()
    {
        SetPlugin(_previousPlugin);
        Directory.Delete(_root, recursive: true);
    }

    private static void SetPlugin(Plugin? plugin)
        => typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, plugin);

    private Plugin CreatePlugin(bool browserNag)
    {
        var plugin = new Plugin(new TestApplicationPaths(_root), new PlaybackConfigurationSerializer());
        plugin.Configuration.EnableBrowserInstallNag = browserNag;
        return plugin;
    }

    [Fact]
    public async Task StartAsync_RegistersAndFollowsSettingsSavesUntilStopped()
    {
        var plugin = CreatePlugin(browserNag: true);
        var injector = new CountingInjector();
        var registrar = injector.CreateRegistrar(new ListLogger<BrowserScriptRegistrar>());

        await registrar.StartAsync(CancellationToken.None);
        Assert.Equal(1, injector.RegisterCalls);

        plugin.UpdateConfiguration(new PluginConfiguration { EnableBrowserInstallNag = false });
        Assert.Equal(1, injector.UnregisterCalls);

        await registrar.StopAsync(CancellationToken.None);
        plugin.UpdateConfiguration(new PluginConfiguration { EnableBrowserInstallNag = true });
        Assert.Equal(1, injector.RegisterCalls);
    }

    [Fact]
    public async Task StartAsync_WithoutThePluginLoaded_LeavesTheInjectorAlone()
    {
        SetPlugin(null);
        var injector = new CountingInjector();
        var registrar = injector.CreateRegistrar(new ListLogger<BrowserScriptRegistrar>());

        await registrar.StartAsync(CancellationToken.None);
        await registrar.StopAsync(CancellationToken.None);

        Assert.Equal(0, injector.RegisterCalls);
        Assert.Equal(0, injector.UnregisterCalls);
    }

    // The registrar runs inside the settings save's ConfigurationChanged event, so anything that
    // escaped it would fail the save. A broken log sink is one way for that to happen.
    [Fact]
    public async Task SettingsSave_SucceedsWhenRegisteringThrowsUnexpectedly()
    {
        var plugin = CreatePlugin(browserNag: false);
        var injector = new CountingInjector();
        var logger = new InformationThrowingLogger();
        var registrar = injector.CreateRegistrar(logger);
        await registrar.StartAsync(CancellationToken.None);

        var error = Record.Exception(() => plugin.UpdateConfiguration(new PluginConfiguration { EnableBrowserInstallNag = true }));

        Assert.Null(error);
        Assert.Equal(1, injector.RegisterCalls);
        Assert.IsType<InvalidOperationException>(Assert.Single(logger.Errors));
        await registrar.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void TheDefaultConstructor_UsesTheEmbeddedScriptAndTheRealInjectorLookup()
    {
        var logger = new ListLogger<BrowserScriptRegistrar>();
        var registrar = new BrowserScriptRegistrar(logger);

        registrar.Apply(new PluginConfiguration { EnableBrowserInstallNag = true });

        // This test process has no JavaScript Injector loaded.
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("JavaScript Injector plugin was not found", StringComparison.Ordinal));
    }

    [Fact]
    public void ScriptId_IsStableAndDerivedFromThePluginGuid()
    {
        Assert.Equal("2ce6b237-2610-4dfd-a34b-3f4c2ac64a88-browser-client", BrowserScriptRegistrar.ScriptId);
        Assert.Equal("2ce6b237-2610-4dfd-a34b-3f4c2ac64a88-mpv-shim", BrowserScriptRegistrar.ShimScriptId);
    }

    [Fact]
    public void Apply_LeavesTheInjectorAloneWhileTheFeatureIsOff()
    {
        var injector = new CountingInjector();
        var registrar = injector.CreateRegistrar(new ListLogger<BrowserScriptRegistrar>());

        registrar.Apply(new PluginConfiguration());

        Assert.Equal(0, injector.RegisterCalls);
        Assert.Equal(0, injector.UnregisterCalls);
    }

    [Fact]
    public void Apply_RegistersOnceWhileTheFeatureStaysOn()
    {
        var injector = new CountingInjector();
        var registrar = injector.CreateRegistrar(new ListLogger<BrowserScriptRegistrar>());
        var config = new PluginConfiguration { EnableBrowserInstallNag = true };

        registrar.Apply(config);
        registrar.Apply(config);

        Assert.Equal(1, injector.RegisterCalls);
        using var payload = JsonDocument.Parse(injector.LastPayloadJson!);
        Assert.Equal(BrowserScriptRegistrar.ScriptId, payload.RootElement.GetProperty("id").GetString());
        Assert.True(payload.RootElement.GetProperty("requiresAuthentication").GetBoolean());
        Assert.Equal("body of " + BrowserScriptRegistrar.ScriptResourceName, payload.RootElement.GetProperty("script").GetString());
    }

    // Jellyfin Web hands out its playback manager while it starts, before a script that needs a
    // sign-in is fetched.
    [Fact]
    public void Apply_RegistersTheShimScriptOnItsOwnAndForEveryPage()
    {
        var injector = new CountingInjector();
        var registrar = injector.CreateRegistrar(new ListLogger<BrowserScriptRegistrar>());
        var config = new PluginConfiguration { EnableMpvShimAutoSelect = true };

        registrar.Apply(config);
        registrar.Apply(config);

        Assert.Equal(1, injector.RegisterCalls);
        using var payload = JsonDocument.Parse(injector.LastPayloadJson!);
        Assert.Equal(BrowserScriptRegistrar.ShimScriptId, payload.RootElement.GetProperty("id").GetString());
        Assert.False(payload.RootElement.GetProperty("requiresAuthentication").GetBoolean());
        Assert.Equal("body of " + BrowserScriptRegistrar.ShimScriptResourceName, payload.RootElement.GetProperty("script").GetString());
    }

    [Fact]
    public void Apply_SwitchesTheTwoScriptsIndependently()
    {
        var injector = new CountingInjector();
        var registrar = injector.CreateRegistrar(new ListLogger<BrowserScriptRegistrar>());

        registrar.Apply(new PluginConfiguration { EnableBrowserInstallNag = true, EnableMpvShimAutoSelect = true });
        Assert.Equal(2, injector.RegisterCalls);

        registrar.Apply(new PluginConfiguration { EnableBrowserInstallNag = true });
        Assert.Equal(1, injector.UnregisterCalls);
        Assert.Equal(BrowserScriptRegistrar.ShimScriptId, injector.LastUnregisteredId);

        registrar.Apply(new PluginConfiguration { EnableMpvShimAutoSelect = true });
        Assert.Equal(3, injector.RegisterCalls);
        Assert.Equal(2, injector.UnregisterCalls);
        Assert.Equal(BrowserScriptRegistrar.ScriptId, injector.LastUnregisteredId);
    }

    [Fact]
    public void Apply_RemovesTheScriptWhenTheFeatureIsSwitchedOff()
    {
        var injector = new CountingInjector();
        var registrar = injector.CreateRegistrar(new ListLogger<BrowserScriptRegistrar>());

        registrar.Apply(new PluginConfiguration { EnableBrowserInstallNag = true });
        registrar.Apply(new PluginConfiguration());

        Assert.Equal(1, injector.UnregisterCalls);
        Assert.Equal(BrowserScriptRegistrar.ScriptId, injector.LastUnregisteredId);
    }

    [Fact]
    public void Apply_WarnsWhenTheInjectorIsMissingAndTriesAgainOnTheNextChange()
    {
        var logger = new ListLogger<BrowserScriptRegistrar>();
        var locateCalls = 0;
        var bridge = new JavaScriptInjectorBridge(() =>
        {
            locateCalls++;
            return null;
        });
        var registrar = new BrowserScriptRegistrar(bridge, _ => "script body", logger);
        var config = new PluginConfiguration { EnableBrowserInstallNag = true };

        registrar.Apply(config);
        registrar.Apply(config);

        Assert.Equal(2, locateCalls);
        Assert.Equal(2, logger.Entries.Count(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("JavaScript Injector plugin was not found", StringComparison.Ordinal)));
    }

    [Fact]
    public void Apply_WarnsAboutAnInstallUrlThatWillNotBeShown()
    {
        var logger = new ListLogger<BrowserScriptRegistrar>();
        var registrar = new CountingInjector().CreateRegistrar(logger);

        registrar.Apply(new PluginConfiguration { EnableBrowserInstallNag = true, BrowserInstallUrl = "javascript:alert(1)" });

        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("without an install button", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_ReportsAnUnreadableScriptInsteadOfThrowing()
    {
        var logger = new ListLogger<BrowserScriptRegistrar>();
        var injector = new CountingInjector();
        var registrar = new BrowserScriptRegistrar(
            new JavaScriptInjectorBridge(() => typeof(CountingInjector.Interface)),
            _ => throw new IOException("gone"),
            logger);

        registrar.Apply(new PluginConfiguration { EnableBrowserInstallNag = true });

        Assert.Equal(0, injector.RegisterCalls);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("gone", StringComparison.Ordinal));
    }

    [Fact]
    public void EmbeddedScript_ReadsEveryArgumentTheServerSends()
    {
        var script = BrowserScriptRegistrar.LoadScript(BrowserScriptRegistrar.ScriptResourceName);

        var argumentNames = typeof(BrowserNagRules)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.Name.EndsWith("Argument", StringComparison.Ordinal))
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();

        Assert.NotEmpty(argumentNames);
        Assert.All(argumentNames, name => Assert.Contains("'" + name + "'", script, StringComparison.Ordinal));
        Assert.Contains("MARKER_VALUE = '" + BrowserNagRules.MarkerValue + "'", script, StringComparison.Ordinal);
        Assert.Contains("MIN_AUTO_CLOSE_SECONDS = " + BrowserNagRules.MinAutoCloseSeconds + ";", script, StringComparison.Ordinal);
        Assert.Contains("MAX_AUTO_CLOSE_SECONDS = " + BrowserNagRules.MaxAutoCloseSeconds + ";", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ScriptAndSettingsPage_KnowEveryStyleAndPosition()
    {
        var script = BrowserScriptRegistrar.LoadScript(BrowserScriptRegistrar.ScriptResourceName);
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.TranscodeGuard.Configuration.configPage.html")!;
        using var reader = new StreamReader(stream);
        var page = reader.ReadToEnd();

        Assert.Equal(BrowserNagRules.Styles, ScriptKeys("STYLES"));
        Assert.Equal(BrowserNagRules.Positions, ScriptKeys("POSITIONS"));
        Assert.Contains("DEFAULT_STYLE = '" + BrowserNagRules.DefaultStyle + "'", script, StringComparison.Ordinal);
        Assert.Contains("DEFAULT_POSITION = '" + BrowserNagRules.DefaultPosition + "'", script, StringComparison.Ordinal);
        Assert.Equal(BrowserNagRules.Styles, PageOptions("selectBrowserNagStyle"));
        Assert.Equal(BrowserNagRules.Positions, PageOptions("selectBrowserNagPosition"));

        IEnumerable<string> ScriptKeys(string table) => Regex
            .Matches(Regex.Match(script, @"var " + table + @" = \{(.*?)\n    \};", RegexOptions.Singleline).Value, @"^ +(\w+): [{']", RegexOptions.Multiline)
            .Select(match => match.Groups[1].Value);

        IEnumerable<string> PageOptions(string id) => Regex
            .Matches(Regex.Match(page, "<select[^>]* id=\"" + id + "\".*?</select>", RegexOptions.Singleline).Value, "<option value=\"(\\w+)\"")
            .Select(match => match.Groups[1].Value);
    }

    [Theory]
    [InlineData(BrowserScriptRegistrar.ScriptResourceName)]
    [InlineData(BrowserScriptRegistrar.ShimScriptResourceName)]
    public void EmbeddedScripts_StayInEs5Syntax(string resourceName)
    {
        // JavaScript Injector serves every plugin's script as one file, so syntax an older TV
        // browser cannot parse would take the other plugins' scripts down with this one.
        var script = BrowserScriptRegistrar.LoadScript(resourceName);

        Assert.DoesNotContain("=>", script, StringComparison.Ordinal);
        Assert.DoesNotContain("`", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"(?<![\w$-])(let|const|class|async|await)\s+[\w$]"), script);
    }

    private sealed class InformationThrowingLogger : ILogger<BrowserScriptRegistrar>
    {
        public List<Exception?> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information)
            {
                throw new InvalidOperationException("log sink unavailable");
            }

            if (logLevel == LogLevel.Error)
            {
                Errors.Add(exception);
            }
        }
    }

    private sealed class CountingInjector
    {
        public int RegisterCalls => Interface.RegisterCalls;

        public int UnregisterCalls => Interface.UnregisterCalls;

        public string? LastPayloadJson => Interface.LastPayloadJson;

        public string? LastUnregisteredId => Interface.LastUnregisteredId;

        public CountingInjector()
        {
            Interface.Reset();
        }

        public BrowserScriptRegistrar CreateRegistrar(ILogger<BrowserScriptRegistrar> logger)
            => new(new JavaScriptInjectorBridge(() => typeof(Interface)), resource => "body of " + resource, logger);

        /// <summary>
        /// Static like the real PluginInterface. Only this test class uses it, and xUnit runs a
        /// class's tests one at a time.
        /// </summary>
        public static class Interface
        {
            public static int RegisterCalls { get; private set; }

            public static int UnregisterCalls { get; private set; }

            public static string? LastPayloadJson { get; private set; }

            public static string? LastUnregisteredId { get; private set; }

            public static void Reset()
            {
                RegisterCalls = 0;
                UnregisterCalls = 0;
                LastPayloadJson = null;
                LastUnregisteredId = null;
            }

            public static bool RegisterScript(JavaScriptInjectorBridgeTests.FakePayload payload)
            {
                RegisterCalls++;
                LastPayloadJson = payload.Json;
                return true;
            }

            public static bool UnregisterScript(string scriptId)
            {
                UnregisterCalls++;
                LastUnregisteredId = scriptId;
                return true;
            }
        }
    }
}
