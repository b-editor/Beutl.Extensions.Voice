using System.Buffers.Binary;
using System.Diagnostics;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Tests;

// Installs what was released of Irodori-TTS and Chibi-TTS, as Beutl's settings do, speaks with it and uninstalls it.
public class EngineComponentTests
{
    private string _directory = null!;
    private string? _previousHome;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "voice-engine-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        _previousHome = Environment.GetEnvironmentVariable("BEUTL_HOME");
        Environment.SetEnvironmentVariable("BEUTL_HOME", _directory);
    }

    [TearDown]
    public void TearDown()
    {
        IrodoriTtsEngine.Reset();
        Environment.SetEnvironmentVariable("BEUTL_HOME", _previousHome);
        Directory.Delete(_directory, true);
    }

    [Test, Explicit("Downloads 1.8 GB and runs speech.cpp")]
    public async Task Irodori_tts_is_installed_speaks_and_is_uninstalled()
    {
        using var host = new ComponentHost(new IrodoriTtsComponentExtension());
        await Install(IrodoriTtsComponentExtension.Installer!, "v5-Small (speech.cpp 0.20.1)");
        await SpeakAsIrodori();
        string recording = IrodoriTtsEngine.AddReference("案内役 1", (await Speak("明日の東京は、朝から晴れるでしょう。", new() { EngineId = "irodori-tts", SpeakerUuid = "none", Irodori = new() })).Wave);
        await Speak("夜には、雨が降るかもしれません。", new() { EngineId = "irodori-tts", SpeakerUuid = recording, Irodori = new() });
        await Uninstall(IrodoriTtsComponentExtension.Installer!, IrodoriTtsEngine.InstallPath);
    }

    [Test, Explicit("Downloads 17 MB")]
    public async Task Chibi_tts_is_installed_speaks_and_is_uninstalled()
    {
        using var host = new ComponentHost(new ChibiTtsComponentExtension());
        await Install(ChibiTtsComponentExtension.Installer!, "0.1.0");
        Assert.That(VoiceEngineStore.Load().Single().Version, Is.EqualTo("0.1.0"), "The model says the same.");
        await Speak("明日の東京は、朝から晴れるでしょう。", new() { EngineId = "chibi-tts", SpeakerUuid = "yamato" });
        await Uninstall(ChibiTtsComponentExtension.Installer!, ChibiTtsEngine.InstallPath);
    }

    // The captions, the seed and the speed, with what is installed in Beutl's home.
    internal static async Task SpeakAsIrodori()
    {
        const string text = "[calm]明日の東京は、朝から晴れるでしょう。";
        var described = await Speak(text, new()
        {
            EngineId = "irodori-tts", SpeakerUuid = "none",
            Irodori = new() { VoiceCaption = "落ち着いた低めの女性の声", StyleCaption = "ゆっくり穏やかに話す" }
        });
        Assert.That(described.Seconds, Is.InRange(1.5, 8));
        var again = await Speak(text, described.Settings);
        Assert.That(again.Seconds, Is.EqualTo(described.Seconds).Within(0.05), "The same seed gives the same speech.");
        var fast = await Speak(text, described.Settings with { SpeedScale = 1.5 });
        Assert.That(fast.Seconds, Is.LessThan(described.Seconds * 0.85));
    }

    private static async Task Install(RuntimeComponentInstaller installer, string version)
    {
        var watch = Stopwatch.StartNew();
        var texts = new List<string>();
        installer.StatusChanged += status =>
        {
            string text = CoreInstallStatus.DescribeProgress(status.Progress).Split(' ')[0];
            if (texts.LastOrDefault() != text) TestContext.Out.WriteLine($"{watch.Elapsed.TotalSeconds,6:0.0} s  {text}");
            texts.Add(text);
        };
        var result = await installer.InstallAsync(reinstall: false, CancellationToken.None);
        TestContext.Out.WriteLine($"{watch.Elapsed.TotalSeconds,6:0.0} s  installed: {result.IsInstalled}");
        Assert.That(result.IsInstalled, Is.True, result.Failure?.Message);
        Assert.That((await installer.Component.FindInstalledAsync(CancellationToken.None))!.Version, Is.EqualTo(version));
        Assert.That(VoiceEngineStore.Load(), Has.Length.EqualTo(1));
    }

    private static async Task<(byte[] Wave, double Seconds, VoiceSettings Settings)> Speak(string text, VoiceSettings settings)
    {
        var watch = Stopwatch.StartNew();
        var output = await VoiceSynthesisService.SynthesizeAsync(text, settings, null);
        Assert.That(VoiceWave.TryReadFormat(output.Wave, out var format), Is.True);
        double seconds = format.DataLength / 2.0 / format.SampleRate;
        TestContext.Out.WriteLine($"{watch.Elapsed.TotalSeconds,6:0.0} s  for {seconds:0.00} s of speech");
        int loudest = 0;
        for (int i = 0; i + 1 < format.DataLength; i += 2)
            loudest = Math.Max(loudest, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(output.Wave.AsSpan(format.DataOffset + i))));
        Assert.That(loudest, Is.GreaterThan(2000), "It is heard.");
        return (output.Wave, seconds, output.Settings);
    }

    private static async Task Uninstall(RuntimeComponentInstaller installer, string directory)
    {
        await installer.UninstallAsync(CancellationToken.None);
        Assert.That((Directory.Exists(directory), VoiceEngineStore.Load().Length), Is.EqualTo((false, 0)));
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(directory)!, "*.gguf", SearchOption.AllDirectories), Is.Empty, "Nothing takes room any more.");
    }
}
