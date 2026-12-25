using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Services;
using EngineServer = Beutl.Extensions.Voice.Tests.HttpVoiceEngineTests.EngineServer;

namespace Beutl.Extensions.Voice.Tests;

public partial class VoiceMcpToolTests
{
    [Test]
    public void Setup_tools_name_the_supported_engines_and_background_install()
    {
        var setup = _extension.Tools.Single(tool => tool.Name == "voice_setup_engine");
        var properties = setup.InputSchema.GetProperty("properties");
        Assert.That(setup.InputSchema.GetProperty("required").EnumerateArray().Select(item => item.GetString()),
            Is.EquivalentTo(new[] { "engineKey" }));
        Assert.That(properties.GetProperty("engineKey").GetProperty("enum").EnumerateArray().Select(item => item.GetString()),
            Is.EquivalentTo(new[] { "voicevox", "aivisspeech", "sharevox", "aquestalkplayer", "irodori-tts", "chibi-tts" }));
        Assert.That(properties.GetProperty("launch").GetProperty("default").GetBoolean(), Is.True);
        var install = _extension.Tools.Single(tool => tool.Name == "voice_install_core");
        Assert.That(install.InputSchema.GetProperty("properties").GetProperty("force")
            .GetProperty("default").GetBoolean(), Is.False);
        Assert.That(install.DestructiveHint, Is.True);
    }

    [AvaloniaTest]
    public async Task Discovery_reports_a_running_engine_without_registering_launching_or_changing_it()
    {
        using var server = new EngineServer(aivis: true);
        int launches = 0;
        _extension.LocalEngines = [LocalVoiceEngines.Known[0] with { Url = server.Url }];
        _extension.FindLocalEngineApplication = _ => "/installed/VOICEVOX.app";
        _extension.StartLocalEngine = _ => launches++;
        var data = Data(await Invoke("voice_discover_engines", new { }));
        var engine = data.GetProperty("engines")[0];
        Assert.That(engine.GetProperty("engineKey").GetString(), Is.EqualTo("voicevox"));
        Assert.That(engine.GetProperty("state").GetString(), Is.EqualTo("running"));
        Assert.That(engine.GetProperty("action").GetString(), Is.EqualTo("use"));
        Assert.That(engine.GetProperty("isRunning").GetBoolean(), Is.True);
        Assert.That(engine.GetProperty("canSetUp").GetBoolean(), Is.True);
        Assert.That(engine.GetProperty("applicationPath").GetString(), Is.EqualTo("/installed/VOICEVOX.app"));
        Assert.That(engine.GetProperty("isRegistered").GetBoolean(), Is.False);
        Assert.That(engine.TryGetProperty("engineId", out var id) && id.ValueKind == JsonValueKind.Null, Is.True);
        Assert.That(engine.GetProperty("downloadUrl").GetString(), Is.EqualTo("https://voicevox.hiroshiba.jp/"));
        Assert.That(data.GetProperty("core").TryGetProperty("state", out _), Is.True);
        Assert.That(launches, Is.Zero);
        Assert.That(VoiceEngineStore.Load(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Setup_registers_an_engine_that_is_already_running_without_launching_it()
    {
        using var server = new EngineServer();
        _extension.LocalEngines = [LocalVoiceEngines.Known[0] with { Url = server.Url }];
        _extension.FindLocalEngineApplication = _ => null;
        _extension.StartLocalEngine = _ => Assert.Fail("A running engine must not be launched.");
        var data = Data(await Invoke("voice_setup_engine", new { engineKey = "voicevox" }));
        var saved = VoiceEngineStore.Load().Single();
        Assert.That(data.GetProperty("engineId").GetString(), Is.EqualTo(saved.Id));
        Assert.That(data.GetProperty("isRunning").GetBoolean(), Is.True);
        Assert.That(data.GetProperty("started").GetBoolean(), Is.False);
        Assert.That(data.GetProperty("voiceCount").GetInt32(), Is.GreaterThan(0));
        Assert.That(saved.Url, Is.EqualTo(server.Url));
    }

    [AvaloniaTest]
    public async Task Setup_starts_a_stopped_engine_and_waits_for_it_to_respond()
    {
        using var server = new EngineServer { FailDiscovery = true };
        int launches = 0;
        _extension.LocalEngines = [LocalVoiceEngines.Known[0] with { Url = server.Url }];
        _extension.FindLocalEngineApplication = _ => "/installed/voicevox/run";
        _extension.StartLocalEngine = path =>
        {
            Assert.That(path, Is.EqualTo("/installed/voicevox/run"));
            launches++;
            server.FailDiscovery = false;
        };
        var data = Data(await Invoke("voice_setup_engine", new { engineKey = "voicevox" }));
        Assert.That(launches, Is.EqualTo(1));
        Assert.That(data.GetProperty("started").GetBoolean(), Is.True);
        Assert.That(data.GetProperty("isRunning").GetBoolean(), Is.True);
        Assert.That(VoiceEngineStore.Load(), Has.Length.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Setup_does_not_launch_a_stopped_engine_when_launch_is_false()
    {
        using var server = new EngineServer { FailDiscovery = true };
        int launches = 0;
        _extension.LocalEngines = [LocalVoiceEngines.Known[0] with { Url = server.Url }];
        _extension.FindLocalEngineApplication = _ => "/installed/voicevox/run";
        _extension.StartLocalEngine = _ => launches++;
        var result = await Invoke("voice_setup_engine", new { engineKey = "voicevox", launch = false });
        Assert.That(result.IsError, Is.True);
        Assert.That(result.Content.OfType<McpTextContent>().Single().Text, Does.Contain("起動"));
        Assert.That(launches, Is.Zero);
        Assert.That(VoiceEngineStore.Load(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Setup_accepts_a_known_application_layout_from_application_path()
    {
        using var server = new EngineServer { FailDiscovery = true };
        string applicationPath;
        if (OperatingSystem.IsMacOS())
        {
            applicationPath = Path.Combine(_directory, "VOICEVOX.app");
            Directory.CreateDirectory(Path.Combine(applicationPath, "Contents", "MacOS"));
            File.WriteAllText(Path.Combine(applicationPath, "Contents", "Info.plist"), "");
            File.WriteAllText(Path.Combine(applicationPath, "Contents", "MacOS", "VOICEVOX"), "");
        }
        else
        {
            applicationPath = Path.Combine(_directory, OperatingSystem.IsWindows() ? "run.exe" : "run");
            File.WriteAllText(applicationPath, "");
            File.WriteAllText(Path.Combine(_directory, "engine_manifest.json"),
                """{"uuid":"00000000-0000-0000-0000-000000000001","name":"VOICEVOX ENGINE"}""");
        }
        _extension.LocalEngines = [LocalVoiceEngines.Known[0] with { Url = server.Url }];
        _extension.FindLocalEngineApplication = _ => null;
        _extension.StartLocalEngine = path =>
        {
            Assert.That(path, Is.EqualTo(applicationPath));
            server.FailDiscovery = false;
        };
        var data = Data(await Invoke("voice_setup_engine",
            new { engineKey = "voicevox", applicationPath }));
        Assert.That(data.GetProperty("started").GetBoolean(), Is.True);
        Assert.That(data.GetProperty("applicationPath").GetString(), Is.EqualTo(applicationPath));
        Assert.That(VoiceEngineStore.Load(), Has.Length.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Setup_requires_an_engine_manifest_beside_a_standalone_run_file()
    {
        using var server = new EngineServer { FailDiscovery = true };
        string folder = Path.Combine(_directory, "standalone");
        Directory.CreateDirectory(folder);
        string run = Path.Combine(folder, OperatingSystem.IsWindows() ? "run.exe" : "run");
        File.WriteAllText(run, "");
        int launches = 0;
        _extension.LocalEngines = [LocalVoiceEngines.Known[0] with { Url = server.Url }];
        _extension.FindLocalEngineApplication = _ => null;
        _extension.StartLocalEngine = _ =>
        {
            launches++;
            server.FailDiscovery = false;
        };
        var rejected = await Invoke("voice_setup_engine", new { engineKey = "voicevox", applicationPath = run });
        Assert.That(rejected.IsError, Is.True, "A file named run is not enough to identify an engine.");
        Assert.That(launches, Is.Zero);
        Assert.That(VoiceEngineStore.Load(), Is.Empty);

        File.WriteAllText(Path.Combine(folder, "engine_manifest.json"),
            """{"uuid":"00000000-0000-0000-0000-000000000001","name":"VOICEVOX ENGINE"}""");
        var data = Data(await Invoke("voice_setup_engine", new { engineKey = "voicevox", applicationPath = run }));
        Assert.That(launches, Is.EqualTo(1));
        Assert.That(data.GetProperty("started").GetBoolean(), Is.True);
        Assert.That(VoiceEngineStore.Load(), Has.Length.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Setup_reports_a_missing_application_with_its_download_url()
    {
        using var server = new EngineServer { FailDiscovery = true };
        _extension.LocalEngines = [LocalVoiceEngines.Known[1] with { Url = server.Url }];
        _extension.FindLocalEngineApplication = _ => null;
        _extension.StartLocalEngine = _ => Assert.Fail("Nothing can be launched.");
        var result = await Invoke("voice_setup_engine", new { engineKey = "aivisspeech" });
        Assert.That(result.IsError, Is.True);
        Assert.That(result.Content.OfType<McpTextContent>().Single().Text, Does.Contain("https://aivis-project.com/"));
        Assert.That(VoiceEngineStore.Load(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Setup_rejects_unknown_engines_and_a_folder_without_an_app()
    {
        var unknown = await Invoke("voice_setup_engine", new { engineKey = "unknown" });
        Assert.That(unknown.IsError, Is.True);
        Assert.That(unknown.Content.OfType<McpTextContent>().Single().Text, Does.Contain("voicevox"));
        string folder = Path.Combine(_directory, "empty");
        Directory.CreateDirectory(folder);
        int launches = 0;
        _extension.LocalEngines = [LocalVoiceEngines.Known[0] with { Url = "http://127.0.0.1:1/" }];
        _extension.FindLocalEngineApplication = _ => null;
        _extension.StartLocalEngine = _ => launches++;
        var invalid = await Invoke("voice_setup_engine", new { engineKey = "voicevox", applicationPath = folder });
        Assert.That(invalid.IsError, Is.True);
        Assert.That(invalid.Content.OfType<McpTextContent>().Single().Text, Does.Contain("見つかりません"));
        string unrelated = Path.Combine(_directory, "not-an-engine");
        File.WriteAllText(unrelated, "");
        var rejected = await Invoke("voice_setup_engine", new { engineKey = "voicevox", applicationPath = unrelated });
        Assert.That(rejected.IsError, Is.True, "An arbitrary executable must not be launched.");
        Assert.That(launches, Is.Zero);
        Assert.That(VoiceEngineStore.Load(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Installed_core_is_reported_without_starting_a_download()
    {
        CreateCoreInstallation();
        var install = Data(await Invoke("voice_install_core", new { }));
        Assert.That(install.GetProperty("state").GetString(), Is.EqualTo("installed"));
        Assert.That(install.GetProperty("isInstalled").GetBoolean(), Is.True);
        Assert.That(install.GetProperty("progress").GetDouble(), Is.EqualTo(1));
        var listed = Data(await Invoke("voice_list_engines", new { }));
        Assert.That(listed.GetProperty("coreInstall").GetProperty("state").GetString(), Is.EqualTo("installed"));
        Assert.That(listed.GetProperty("coreInstall").GetProperty("isInstalled").GetBoolean(), Is.True);
    }

    [AvaloniaTest]
    public async Task Cancelling_an_idle_core_install_changes_nothing()
    {
        var data = Data(await Invoke("voice_cancel_core_install", new { }));
        Assert.That(data.GetProperty("cancelled").GetBoolean(), Is.False);
        Assert.That(data.GetProperty("state").GetString(), Is.EqualTo("not_installed"));
    }

    private void CreateCoreInstallation()
    {
        string home = Path.Combine(_directory, "voicevox");
        void CreateFile(params string[] parts)
        {
            string path = Path.Combine(new[] { home }.Concat(parts).ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
        }

        CreateFile("core", "lib", OperatingSystem.IsWindows() ? "voicevox_core.dll"
            : OperatingSystem.IsLinux() ? "libvoicevox_core.so" : "libvoicevox_core.dylib");
        foreach (string name in new[] { "sys.dic", "char.bin", "matrix.bin", "unk.dic" })
            CreateFile("open_jtalk", name);
        CreateFile("onnxruntime", "lib", OperatingSystem.IsWindows() ? "voicevox_onnxruntime.dll"
            : OperatingSystem.IsLinux() ? "libvoicevox_onnxruntime.so" : "libvoicevox_onnxruntime.dylib");
        CreateFile("models", "0.vvm");
    }
}
