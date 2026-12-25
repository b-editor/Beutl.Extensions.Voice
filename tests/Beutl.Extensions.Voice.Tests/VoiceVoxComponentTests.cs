using System.Text.Json;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Tests;

public class VoiceVoxComponentTests
{
    private string _directory = null!;
    private string? _previousHome;
    private VoiceVoxLoader? _previousLoader;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "voice-core-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        _previousHome = Environment.GetEnvironmentVariable("BEUTL_HOME");
        Environment.SetEnvironmentVariable("BEUTL_HOME", _directory);
        _previousLoader = TtsLoader.VoiceVoxLoader.Value;
        TtsLoader.VoiceVoxLoader.Value = null;
    }

    [TearDown]
    public void TearDown()
    {
        TtsLoader.VoiceVoxLoader.Value = _previousLoader;
        Environment.SetEnvironmentVariable("BEUTL_HOME", _previousHome);
        try
        {
            Directory.Delete(_directory, true);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            // The libraries of Core stay loaded until this process ends.
        }
    }

    [Test]
    public void Models_come_from_the_newest_release_that_this_core_reads()
    {
        using var releases = JsonDocument.Parse("""
            [
              {"tag_name":"0.18.0","assets":[{"name":"0.vvm","size":1,"browser_download_url":"https://example.com/0.18.0/0.vvm"}]},
              {"tag_name":"0.16.3","assets":[{"name":"0.vvm","size":2,"browser_download_url":"https://example.com/0.16.3/0.vvm"}]},
              {"tag_name":"0.16.4","assets":[
                {"name":"TERMS.txt","size":3,"browser_download_url":"https://example.com/0.16.4/TERMS.txt"},
                {"name":"0.vvm","size":4,"browser_download_url":"https://example.com/0.16.4/0.vvm",
                 "digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"},
                {"name":"1.vvm","size":5,"browser_download_url":"https://example.com/0.16.4/1.vvm","digest":null}]},
              {"tag_name":"0.1.0-tmp-song.0","assets":[]}
            ]
            """);

        var models = VoiceVoxComponent.FindModels(releases.RootElement);

        Assert.That(models.Select(model => (model.Url, model.Size, model.Checksum?.ToString())), Is.EqualTo(new (string, long?, string?)[]
        {
            ("https://example.com/0.16.4/0.vvm", 4, "SHA256 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"),
            ("https://example.com/0.16.4/1.vvm", 5, null)
        }));
        using var none = JsonDocument.Parse("""[{"tag_name":"0.18.0","assets":[]}]""");
        Assert.Throws<RuntimeComponentException>(() => VoiceVoxComponent.FindModels(none.RootElement));
    }

    [Test]
    public async Task An_installation_is_listed_with_its_version_and_is_uninstalled()
    {
        using var host = new CoreComponentHost();
        var installer = VoiceVoxComponentExtension.Installer!;
        Assert.That(await installer.Component.FindInstalledAsync(CancellationToken.None), Is.Null);

        CreateInstallation(_directory, "0.16.2");
        var installed = await installer.Component.FindInstalledAsync(CancellationToken.None);
        Assert.That(installed, Is.EqualTo(new RuntimeComponentInfo("0.16.2", Path.Combine(_directory, "voicevox"))));
        // This package needs another version of Core. Nothing is asked of a server to tell that.
        Assert.That(await installer.Component.FindReleaseAsync(installed, null!, CancellationToken.None),
            Is.EqualTo(new RuntimeComponentRelease("0.16.3", null, IsUpdate: true)));
        Assert.That(await installer.Component.FindReleaseAsync(installed! with { Version = "0.16.3" }, null!, CancellationToken.None),
            Is.EqualTo(new RuntimeComponentRelease("0.16.3", null)));

        await installer.UninstallAsync(CancellationToken.None);
        Assert.That(Directory.Exists(VoiceVoxComponent.InstallPath), Is.False);
        Assert.That(TtsLoader.VoiceVoxLoader.Value!.IsInstalled, Is.False, "Open tabs are told.");
        Assert.That(CoreInstallStatus.Describe(installer).State, Is.EqualTo("not_installed"));
    }

    [Test]
    public async Task What_an_earlier_version_left_is_removed_once_it_is_old()
    {
        string old = Directory.CreateDirectory(Path.Combine(_directory, ".voicevox-1.tmp", "models")).Parent!.FullName;
        string recent = Directory.CreateDirectory(Path.Combine(_directory, ".voicevox-2.tmp")).FullName;
        string oldLock = old + ".lock";
        File.WriteAllText(oldLock, "");
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(oldLock, DateTime.UtcNow.AddDays(-2));

        await new VoiceVoxComponent().CleanUpAsync(CancellationToken.None);

        Assert.That(Directory.Exists(old), Is.False);
        Assert.That(File.Exists(oldLock), Is.False);
        Assert.That(Directory.Exists(recent), Is.True, "Another Beutl can be installing into it.");
    }

    [Test, Explicit("Downloads 1.7 GB and loads VOICEVOX Core")]
    public async Task Core_is_downloaded_loaded_and_uninstalled()
    {
        using var host = new CoreComponentHost();
        var installer = VoiceVoxComponentExtension.Installer!;
        var states = new HashSet<string>();
        installer.StatusChanged += _ => states.Add(CoreInstallStatus.Describe(installer).State);

        var result = await installer.InstallAsync(reinstall: false, CancellationToken.None);

        Assert.That(result.IsInstalled, Is.True, result.Failure?.Message);
        Assert.That(states, Is.EquivalentTo(new[] { "installing", "installed" }));
        Assert.That((await installer.Component.FindInstalledAsync(CancellationToken.None))!.Version, Is.EqualTo("0.16.3"));
        var loader = TtsLoader.VoiceVoxLoader.Value!;
        Assert.That(loader.IsLoaded, Is.True);
        var voice = loader.GetVoices()[0];
        var speech = await VoiceSynthesisService.SynthesizeAsync("こんにちは",
            new VoiceSettings { SpeakerUuid = voice.SpeakerUuid, StyleId = voice.Styles[0].Id }, query: null);
        Assert.That(speech.Wave, Is.Not.Empty);

        await installer.UninstallAsync(CancellationToken.None);
        Assert.That(loader.IsLoaded, Is.False);
        Assert.That(Directory.Exists(VoiceVoxComponent.InstallPath), Is.False);
    }

    // Empty files where an installation has its own.
    internal static void CreateInstallation(string home, string version)
    {
        CreateFile("", "core", "lib", OperatingSystem.IsWindows() ? "voicevox_core.dll"
            : OperatingSystem.IsLinux() ? "libvoicevox_core.so" : "libvoicevox_core.dylib");
        CreateFile(version + "\n", "core", "VERSION");
        foreach (string name in new[] { "sys.dic", "char.bin", "matrix.bin", "unk.dic" })
            CreateFile("", "open_jtalk", name);
        CreateFile("", "onnxruntime", "lib", OperatingSystem.IsWindows() ? "voicevox_onnxruntime.dll"
            : OperatingSystem.IsLinux() ? "libvoicevox_onnxruntime.so" : "libvoicevox_onnxruntime.dylib");
        CreateFile("", "models", "0.vvm");

        void CreateFile(string content, params string[] parts)
        {
            string path = Path.Combine([home, "voicevox", .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }
}

// Loads the extension that installs VOICEVOX Core, as Beutl does before the others of the package.
internal sealed class CoreComponentHost : IExtensionContext, IServiceProvider, IDisposable
{
    private readonly RuntimeComponentManager _manager = new();
    private readonly VoiceVoxComponentExtension _extension = new();

    public CoreComponentHost() => _extension.Load(this);

    public IServiceProvider Services => this;

    public object? GetService(Type serviceType) => serviceType == typeof(RuntimeComponentManager) ? _manager : null;

    public void Dispose()
    {
        _extension.Unload(this);
        _manager.Dispose();
    }
}
