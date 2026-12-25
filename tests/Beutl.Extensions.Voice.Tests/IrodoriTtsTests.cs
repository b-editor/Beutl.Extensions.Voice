using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor.Observers;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Operators;
using Beutl.Extensions.Voice.Services;
using Beutl.Extensions.Voice.ViewModels;
using Beutl.Extensions.Voice.Views;
using Beutl.ProjectSystem;

namespace Beutl.Extensions.Voice.Tests;

// Irodori-TTS on this computer, with a script in place of speech.cpp's program.
[Platform(Exclude = "Win")]
public class IrodoriTtsTests
{
    private string _directory = null!;
    private string? _previousHome;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "voice-irodori-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        _previousHome = Environment.GetEnvironmentVariable("BEUTL_HOME");
        Environment.SetEnvironmentVariable("BEUTL_HOME", _directory);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("BEUTL_HOME", _previousHome);
        Directory.Delete(_directory, true);
    }

    private TestEditor Editor() => new(Path.Combine(_directory, "scene.bescene"));
    private static LocalVoiceEngine[] Known => LocalVoiceEngines.Known.Where(engine => engine.IsIrodoriTts).ToArray();
    private static VoiceSettings Voice(string speaker = "none") => new() { EngineId = "irodori-tts", SpeakerUuid = speaker, Irodori = new() };

    private static TtsTabViewModel Choose(TestEditor editor)
    {
        var model = new TtsTabViewModel(new(), editor);
        model.SelectedEngine.Value = model.Engines.Value.Single(engine => engine.IsLocalIrodoriTts);
        model.SelectedVoice.Value = model.Voice.Value[0];
        return model;
    }

    private static async Task Settle()
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Settle();
        Assert.That(condition(), Is.True, message);
    }

    private static void Capture(TopLevel topLevel, string name)
    {
        if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is not { } directory) return;
        Directory.CreateDirectory(directory);
        using var frame = topLevel.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(directory, name + ".png"), new PngBitmapEncoderOptions());
    }

    [AvaloniaTest]
    public async Task Settings_page_downloads_tries_and_registers_it()
    {
        using var program = new IrodoriTestProgram();
        program.Server.Damaged = true;
        using var model = new LocalEngineSetupViewModel(Known);
        await model.Refresh();
        var entry = model.Engines.Single();
        Assert.That(entry.Status.Value, Is.EqualTo("モデル（約2 MB）をダウンロードすると使えます。"));
        Assert.That((entry.ActionText.Value, entry.CanUse.Value, entry.IsDownloading.Value), Is.EqualTo(("ダウンロードして使う", true, false)));
        Assert.That(program.Server.Requests, Is.Empty, "Searching downloads nothing.");

        Assert.That(await model.Use(entry), Is.False);
        Assert.That(entry.Status.Value, Does.Contain("壊れています"));
        Assert.That(VoiceEngineStore.Load(), Is.Empty);
        var missing = Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null));
        Assert.That(missing!.Message, Does.Contain("「設定」"));

        program.Server.Damaged = false;
        Assert.That(await model.Use(entry), Is.True, model.Message.Value);
        Assert.That((entry.Status.Value, entry.ActionText.Value, entry.CanUse.Value, entry.IsDownloading.Value, entry.IsRegistered.Value),
            Is.EqualTo(("使用できます。", "読み上げで使う", true, false, true)));
        var saved = VoiceEngineStore.Load().Single();
        Assert.That((saved.Id, saved.Name, saved.IsIrodoriTts, saved.IsHttp, saved.Kind), Is.EqualTo(("irodori-tts", "Irodori-TTS", true, false, "irodori-tts")));
        Assert.That(saved.Location, Is.EqualTo(IrodoriTtsEngine.ModelDirectory));
        Assert.That(saved.Voices.Select(voice => (voice.Name, voice.SpeakerUuid, voice.AcceptsVoiceCaption)), Is.EqualTo(new[] { ("参照音声なし", "none", true) }));
        Assert.That(program.Starts, Is.EqualTo(new[] { "worker " + Path.Combine(IrodoriTtsEngine.ModelDirectory, "irodori.gguf") + " --no-warmup" }));
        Assert.That(program.Requests.Select(request => (string?)request["text"]), Is.EqualTo(new[] { "テスト。" }), "It was tried once.");
        Assert.That(Directory.GetFiles(IrodoriTtsEngine.ModelDirectory).Select(Path.GetFileName), Is.EqualTo(new[] { "irodori.gguf" }));

        int requests = program.Server.Requests.Count;
        Assert.That(await model.Use(entry), Is.True);
        Assert.That(program.Server.Requests, Has.Count.EqualTo(requests), "What is there is not downloaded again.");
        Assert.That(VoiceEngineStore.Load(), Has.Length.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task A_broken_connection_is_continued()
    {
        using var program = new IrodoriTestProgram();
        await IrodoriTtsEngine.Program!.DownloadAsync(IrodoriTtsEngine.ModelDirectory, _ => { }, default);
        program.Server.BreakAfter = 300_000;
        var received = new List<long>();
        await IrodoriTtsEngine.Model.DownloadAsync(IrodoriTtsEngine.ModelDirectory, received.Add, default);
        Assert.That(program.Server.Requests, Has.Count.EqualTo(3));
        Assert.That(program.Server.Requests[2], Does.StartWith("irodori.gguf from "));
        Assert.That(received, Is.Ordered);
        Assert.That(received[^1], Is.EqualTo(1 << 20));
        Assert.That(IrodoriTtsEngine.Model.IsIntactIn(IrodoriTtsEngine.ModelDirectory), Is.True);
    }

    [AvaloniaTest]
    public async Task A_download_goes_on_when_the_page_is_left_and_can_be_stopped_and_continued()
    {
        using var program = new IrodoriTestProgram();
        await IrodoriTtsEngine.Program!.DownloadAsync(IrodoriTtsEngine.ModelDirectory, _ => { }, default);
        program.Server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var left = new LocalEngineSetupViewModel(Known);
        await left.Refresh();
        var use = left.Use(left.Engines[0]);
        await Until(() => left.Engines[0].DownloadProgress.Value > 0.4, "The progress is shown.");
        Assert.That(left.IsBusy.Value, Is.False, "Another engine can be used meanwhile.");
        left.Dispose();
        Assert.That(await use, Is.False);
        Assert.That(DownloadedEngine.IrodoriTts.IsDownloading, Is.True);

        using var model = new LocalEngineSetupViewModel(Known);
        var view = new LocalEngineSetupView(model);
        var window = new Window { Width = 320, Height = 300, Content = view };
        window.Show();
        try
        {
            var entry = model.Engines.Single();
            await Until(() => entry.IsDownloading.Value, "The page shows the download that goes on.");
            Assert.That(entry.Status.Value, Does.StartWith("ダウンロードしています…").And.Contain("%"));
            Assert.That(entry.CanUse.Value, Is.False);
            await Settle();
            var cancel = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CancelDownloadButton");
            Assert.That(cancel.IsEffectivelyVisible, Is.True);
            Capture(window, "irodori-setup");
            cancel.Command!.Execute(null);
            await Until(() => !entry.IsDownloading.Value, "It stops.");
            Assert.That(entry.Status.Value, Does.Contain("続きから"));
            Assert.That(entry.CanUse.Value, Is.True);
            program.Server.Hold!.SetResult();
            program.Server.Hold = null;

            Assert.That(await model.Use(entry), Is.True, model.Message.Value);
            Assert.That(program.Server.Requests[^1], Is.EqualTo($"irodori.gguf from {1 << 19}"));
            Assert.That(VoiceEngineStore.Load().Single().IsLocalIrodoriTts, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task Speech_is_generated_without_a_server()
    {
        using var program = new IrodoriTestProgram();
        await program.Install();
        using var editor = Editor();
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var model = Choose(editor);
        Assert.That((model.IsIrodoriTts.Value, model.CanDescribeVoice.Value, model.CanEditConnection.Value, model.CanEditAccent.Value),
            Is.EqualTo((true, true, false, false)));
        model.Text.Value = "[cheerful]おはよう。<whisper>内緒だよ。</whisper>";
        model.IrodoriStyleCaption.Value = "明るく元気な話し方。 ";
        model.IrodoriVoiceCaption.Value = "落ち着いた低めの女性の声。";
        model.IrodoriSeed.Value = 1234;
        model.SpeedScale.Value = 1.25;
        await model.Generate();
        var element = editor.Scene.Children.Single();
        Assert.That(JsonNode.DeepEquals(program.Requests.Single(), JsonNode.Parse("""
            {"text":"[cheerful]おはよう。<whisper>内緒だよ。</whisper>","voice":"none","seed":1234,"speed":1.25,
             "instructions":"明るく元気な話し方。","voice_caption":"落ち着いた低めの女性の声。","type":"synthesize","id":"2"}
            """)), Is.True, program.Requests.Single().ToJsonString());
        Assert.That(element.Name.Value, Is.EqualTo("おはよう。内緒だよ。"));
        // 0.5 seconds of speech, with 0.1 seconds before and after it.
        Assert.That(element.Length.Value.ToSeconds(), Is.EqualTo(0.7).Within(0.021));
        var controller = element.Objects.OfType<TtsController>().Single();
        var settings = controller.Generation.Value!.Settings;
        Assert.That((settings.EngineName, settings.EngineVersion, settings.SpeakerName), Is.EqualTo(("Irodori-TTS", "v5-Small", "参照音声なし")));

        using var details = TtsControllerTests.CreateModel(editor, controller);
        controller.Text.Value = "さようなら。";
        await details.Regenerate();
        Assert.That(details.Message.Value, Is.EqualTo("音声を再生成しました。"));
        Assert.That((string?)program.Requests[^1]["text"], Is.EqualTo("さようなら。"));
        Assert.That(program.Starts, Has.Length.EqualTo(1), "The program stays while it is used.");
        await model.ReloadEngine();
        Assert.That(model.Message.Value, Is.EqualTo("Irodori-TTS v5-Small を読み込みました。"));
        Assert.Throws<NotSupportedException>(() => VoiceSynthesisService.CreateQueryAsync("こんにちは。", Voice()));
    }

    [AvaloniaTest]
    public async Task A_recording_gives_its_voice()
    {
        using var program = new IrodoriTestProgram();
        await program.Install();
        using var editor = Editor();
        using var model = Choose(editor);
        Assert.That((model.CanAddReference.Value, model.CanDeleteReference.Value), Is.EqualTo((true, false)));
        string recording = Path.Combine(_directory, "案内役.wav");
        File.WriteAllBytes(recording, IrodoriTtsServerTests.IrodoriServer.Wave());
        await model.AddReference(recording);
        Assert.That(model.Message.Value, Is.EqualTo("参照音声を追加しました。"));
        Assert.That((model.SelectedVoice.Value!.Name, model.CanDescribeVoice.Value, model.CanDeleteReference.Value), Is.EqualTo(("案内役", false, true)));
        Assert.That(model.SelectedStyle.Value, Is.Not.Null);
        string kept = Path.Combine(IrodoriTtsEngine.VoicesDirectory, "案内役.wav");
        Assert.That(VoiceWave.TryReadFormat(File.ReadAllBytes(kept), out var format), Is.True);
        Assert.That((format.Channels, format.SampleRate, format.DataLength / 2 / 48000.0), Is.EqualTo((1, 48000, 1.05)));

        model.Text.Value = "こんにちは。";
        model.IrodoriVoiceCaption.Value = "低い声";
        await model.Generate();
        model.IrodoriSeed.Value = 2;
        await model.Generate();
        Assert.That(editor.Scene.Children, Has.Count.EqualTo(2), model.Message.Value);
        Assert.That(program.Requests.Select(request => (string?)request["type"]), Is.EqualTo(new[] { "add_voice", "synthesize", "synthesize" }), "It is added once.");
        Assert.That(((string?)program.Requests[0]["name"], (string?)program.Requests[0]["path"]), Is.EqualTo(("voice1", kept)));
        Assert.That(((string?)program.Requests[1]["voice"], program.Requests[1]["voice_caption"]), Is.EqualTo(("voice1", (JsonNode?)null)));

        // The same name again is another voice, and a file that changed is not the one that was added.
        await model.AddReference(recording);
        Assert.That(model.SelectedVoice.Value!.Name, Is.EqualTo("案内役 2"));
        File.WriteAllBytes(kept, VoiceWave.Create(new float[96000], 48000));
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice("案内役"), null);
        Assert.That((string?)program.Requests[^1]["voice"], Is.EqualTo("voice2"));

        await model.DeleteReference();
        Assert.That((model.Message.Value, model.SelectedVoice.Value!.SpeakerUuid), Is.EqualTo(("参照音声を削除しました。", "none")));
        Assert.That(model.Voice.Value.Select(voice => voice.Name), Is.EqualTo(new[] { "参照音声なし", "案内役" }));
        foreach (string missing in new[] { "案内役 2", "../irodori" })
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(missing), null))!.Message,
                Does.Contain("参照音声が見つかりません"));

        string text = Path.Combine(_directory, "メモ.txt");
        File.WriteAllText(text, "音声ではない");
        await model.AddReference(text);
        Assert.That(model.Message.Value, Does.StartWith("参照音声を追加できませんでした: "));
        Assert.That(model.Voice.Value, Has.Length.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase("broken-gpu")]
    [TestCase("dies")]
    public async Task What_a_gpu_cannot_run_the_cpu_does(string problem)
    {
        using var program = new IrodoriTestProgram();
        await program.Install();
        IrodoriTtsEngine.Reset();
        program.Set(problem);
        var output = await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        Assert.That(VoiceWave.IsWave(output.Wave), Is.True);
        Assert.That(program.Starts[^1], Does.EndWith("--device cpu"));
        int starts = program.Starts.Length;
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        Assert.That(program.Starts, Has.Length.EqualTo(starts));
    }

    [AvaloniaTest]
    public async Task Problems_are_explained()
    {
        using var program = new IrodoriTestProgram();
        await program.Install();
        program.Set("refusal", """{"code":"invalid_argument","option":"text","message":"the text is empty after normalization"}""");
        var refused = Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("……", Voice(), null));
        Assert.That(refused!.Message, Does.StartWith("この本文は読み上げられません。").And.Contain("the text is empty after normalization"));
        program.Clear("refusal");
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        Assert.That(program.Starts, Has.Length.EqualTo(1), "It still takes requests after it refused one.");

        IrodoriTtsEngine.Reset();
        program.Set("broken");
        var broken = Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null));
        Assert.That(broken!.Message, Is.EqualTo("Irodori-TTSを動かせませんでした: the model is broken"));
        program.Clear("broken");
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        Assert.That(program.Starts[^1], Does.Not.Contain("cpu"), "The GPU was not the problem.");

        IrodoriTtsEngine.Program = null;
        var unsupported = Assert.ThrowsAsync<PlatformNotSupportedException>(() => VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null));
        Assert.That(unsupported!.Message, Does.StartWith("Irodori-TTSはこのパソコンでは使えません。"));
        using var model = new LocalEngineSetupViewModel(Known);
        await model.Refresh();
        Assert.That((model.Engines[0].CanUse.Value, model.Engines[0].Status.Value), Is.EqualTo((false, IrodoriTtsEngine.Unsupported)));
    }

    [AvaloniaTest]
    public async Task The_program_ends_when_it_is_not_used_and_a_request_can_be_stopped()
    {
        using var program = new IrodoriTestProgram();
        await program.Install();
        program.Set("slow");
        using var cancellation = new CancellationTokenSource();
        var speech = VoiceSynthesisService.SynthesizeAsync("長い本文。", Voice(), null, cancellation.Token);
        await Until(() => program.Requests.Length == 1, "It was asked for.");
        cancellation.Cancel();
        Assert.CatchAsync<OperationCanceledException>(() => speech);
        Assert.That(program.Requests[^1].ToJsonString(), Is.EqualTo("""{"type":"cancel","id":"2"}"""));
        program.Clear("slow");
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        Assert.That(program.Starts, Has.Length.EqualTo(1));

        IrodoriTtsEngine.IdleTime = TimeSpan.FromMilliseconds(100);
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        await Until(() => !IrodoriTtsEngine.IsRunning, "It gives its memory back.");
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        Assert.That(program.Starts, Has.Length.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(460, true)]
    public async Task Speech_page_renders_the_recordings_and_the_captions(int width, bool light)
    {
        using var program = new IrodoriTestProgram();
        await program.Install();
        using var editor = Editor();
        using var model = Choose(editor);
        model.Text.Value = "[cheerful]おはようございます。<whisper>内緒の話です。</whisper>";
        var view = new TtsTabView { DataContext = model };
        var window = new Window { Width = width, Height = 1040, Content = view, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        window.Show();
        try
        {
            var voice = view.FindControl<VoiceEditorView>("VoiceEditor")!;
            voice.FindControl<Expander>("TuningExpander")!.IsExpanded = true;
            await Settle();
            await Settle();
            var add = voice.FindControl<Button>("AddReferenceButton")!;
            var delete = voice.FindControl<Button>("DeleteReferenceButton")!;
            Assert.That((add.IsEffectivelyVisible, delete.IsEffectivelyVisible), Is.EqualTo((true, false)));
            Capture(window, $"irodori-{width}-{(light ? "light" : "dark")}");
            string recording = Path.Combine(_directory, "案内役.wav");
            File.WriteAllBytes(recording, IrodoriTtsServerTests.IrodoriServer.Wave());
            await model.AddReference(recording);
            await Settle();
            Assert.That((add.IsEffectivelyVisible, delete.IsEffectivelyVisible), Is.EqualTo((true, true)));
            Assert.That(voice.FindControl<TextBox>("IrodoriVoiceCaptionInput")!.IsEffectivelyVisible, Is.False);
            Assert.That(delete.Bounds.Right, Is.LessThanOrEqualTo(width));
            Capture(window, $"irodori-reference-{width}-{(light ? "light" : "dark")}");
            model.SelectedEngine.Value = VoiceEngineConnection.Core;
            await Settle();
            Assert.That(add.IsEffectivelyVisible, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task Mcp_downloads_in_the_background_and_speaks()
    {
        using var program = new IrodoriTestProgram();
        program.Server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var extension = new VoiceMcpToolExtension { LocalEngines = Known, DownloadWait = TimeSpan.FromMilliseconds(300) };
        using var editor = Editor();
        async Task<JsonElement> Invoke(string name, object arguments)
        {
            var result = await extension.InvokeAsync(new McpToolCall(name,
                JsonSerializer.SerializeToElement(arguments, new JsonSerializerOptions(JsonSerializerDefaults.Web)), editor, new Services()), default);
            Assert.That(result.IsError, Is.False, string.Join("\n", result.Content.OfType<McpTextContent>().Select(x => x.Text)));
            return result.StructuredContent!.Value;
        }
        async Task<(string? State, string? Action, bool HasProgress)> Discover()
        {
            var engine = (await Invoke("voice_discover_engines", new { })).GetProperty("engines")[0];
            return (engine.GetProperty("state").GetString(), engine.GetProperty("action").GetString(),
                engine.GetProperty("downloadProgress").ValueKind == JsonValueKind.Number);
        }

        Assert.That(await Discover(), Is.EqualTo(("not_installed", "download", false)));
        var started = await Invoke("voice_setup_engine", new { engineKey = "irodori-tts" });
        Assert.That((started.GetProperty("state").GetString(), started.GetProperty("isRegistered").GetBoolean()), Is.EqualTo(("downloading", false)));
        Assert.That(started.GetProperty("note").GetString(), Does.Contain("Beutl.Extensions.Voice.voice_discover_engines").And.Contain("Beutl.Extensions.Voice.voice_setup_engine"));
        Assert.That(await Discover(), Is.EqualTo(("downloading", "wait", true)));
        program.Server.Hold.SetResult();
        extension.DownloadWait = TimeSpan.FromSeconds(20);
        var set = await Invoke("voice_setup_engine", new { engineKey = "irodori-tts" });
        Assert.That((set.GetProperty("engineId").GetString(), set.GetProperty("kind").GetString()), Is.EqualTo(("irodori-tts", "irodori-tts")));
        Assert.That(await Discover(), Is.EqualTo(("ready", "use", false)));
        Assert.That(program.Server.Requests, Has.Count.EqualTo(2), "Both calls waited for one download.");

        var voices = (await Invoke("voice_list_voices", new { engineId = "irodori-tts" })).GetProperty("voices");
        Assert.That(voices[0].GetProperty("acceptsVoiceCaption").GetBoolean(), Is.True);
        await Invoke("voice_generate", new
        {
            text = "[calm]こんにちは。",
            voice = new { engineId = "irodori-tts", speakerUuid = "none", styleId = 0, irodori = new { voiceCaption = "低い声", seed = 7 } }
        });
        Assert.That(editor.Scene.Children.Single().Name.Value, Is.EqualTo("こんにちは。"));
        Assert.That((string?)program.Requests[^1]["voice_caption"], Is.EqualTo("低い声"));
    }

    [Test]
    public async Task Released_program_speaks()
    {
        if (Environment.GetEnvironmentVariable("VOICE_IRODORI_TTS_HOME") is not { } home)
        {
            Assert.Ignore("Set VOICE_IRODORI_TTS_HOME to the irodori-tts folder that Beutl downloaded to enable this integration test.");
            return;
        }
        Directory.CreateSymbolicLink(IrodoriTtsEngine.ModelDirectory, home);
        Assert.That(IrodoriTtsEngine.IsInstalled, Is.True);
        try
        {
            VoiceEngineStore.Save(IrodoriTtsEngine.Discover());
            var described = await Speak(Voice() with { Irodori = new() { VoiceCaption = "落ち着いた低めの女性の声", StyleCaption = "ゆっくり穏やかに話す" } });
            Assert.That(described.Seconds, Is.InRange(1.5, 8));
            var again = await Speak(described.Settings);
            Assert.That(again.Seconds, Is.EqualTo(described.Seconds).Within(0.05), "The same seed gives the same speech.");
            var fast = await Speak(described.Settings with { SpeedScale = 1.5 });
            Assert.That(fast.Seconds, Is.LessThan(described.Seconds * 0.85));
        }
        finally { IrodoriTtsEngine.Reset(); }

        async Task<(double Seconds, VoiceSettings Settings)> Speak(VoiceSettings settings)
        {
            var output = await VoiceSynthesisService.SynthesizeAsync("[calm]明日の東京は、朝から晴れるでしょう。", settings, null);
            Assert.That(VoiceWave.TryReadFormat(output.Wave, out var format), Is.True);
            int loudest = 0;
            for (int i = 0; i + 1 < format.DataLength; i += 2)
                loudest = Math.Max(loudest, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(output.Wave.AsSpan(format.DataOffset + i))));
            Assert.That(loudest, Is.GreaterThan(2000), "It is heard.");
            return (format.DataLength / 2.0 / format.SampleRate, output.Settings);
        }
    }

    private sealed class Services : IEditorContextServices
    {
        public IExtensionProvider ExtensionProvider => throw new NotSupportedException();
        public bool TryGetService<T>([NotNullWhen(true)] out T? service) where T : class
        {
            service = null;
            return false;
        }
    }
}
