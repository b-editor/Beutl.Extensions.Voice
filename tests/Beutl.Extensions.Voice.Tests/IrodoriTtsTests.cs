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
using Beutl.RuntimeComponents;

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

    // What an installation that has ended leaves in Beutl's home, besides the files of its own.
    private string[] Leftovers() => Directory.GetDirectories(_directory, ".*").Select(Path.GetFileName).ToArray()!;

    [AvaloniaTest]
    public async Task Settings_page_installs_tries_and_registers_it()
    {
        using var program = new IrodoriTestProgram();
        program.Server.Damaged = IrodoriTestProgram.ModelName;
        using var model = new LocalEngineSetupViewModel(Known);
        await model.Refresh();
        var entry = model.Engines.Single();
        Assert.That(entry.Status.Value, Is.EqualTo("モデル（約2 MB）をダウンロードすると使えます。"));
        Assert.That((entry.ActionText.Value, entry.CanUse.Value, entry.IsInstalling.Value), Is.EqualTo(("ダウンロードして使う", true, false)));
        Assert.That(program.Server.Requests, Is.Empty, "Searching downloads nothing.");

        Assert.That(await model.Use(entry), Is.False);
        Assert.That(entry.Status.Value, Does.StartWith("インストールできませんでした: The checksum"));
        Assert.That((entry.CanUse.Value, entry.IsInstalling.Value), Is.EqualTo((true, false)));
        Assert.That(VoiceEngineStore.Load(), Is.Empty);
        Assert.That((Directory.Exists(IrodoriTtsEngine.InstallPath), Leftovers().Length), Is.EqualTo((false, 0)));
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null));
        Assert.That(missing!.Message, Does.Contain("「設定」"));

        program.Server.Damaged = null;
        Assert.That(await model.Use(entry), Is.True, entry.Status.Value);
        Assert.That((entry.Status.Value, entry.ActionText.Value, entry.CanUse.Value, entry.IsInstalling.Value, entry.IsRegistered.Value),
            Is.EqualTo(("使用できます。", "読み上げで使う", true, false, true)));
        var saved = VoiceEngineStore.Load().Single();
        Assert.That((saved.Id, saved.Name, saved.IsIrodoriTts, saved.IsHttp, saved.Kind), Is.EqualTo(("irodori-tts", "Irodori-TTS", true, false, "irodori-tts")));
        Assert.That(saved.Location, Is.EqualTo(IrodoriTtsEngine.InstallPath));
        Assert.That(saved.Voices.Select(voice => (voice.Name, voice.SpeakerUuid, voice.AcceptsVoiceCaption)), Is.EqualTo(new[] { ("参照音声なし", "none", true) }));
        Assert.That(program.Starts, Is.EqualTo(new[] { $"worker {IrodoriTtsEngine.ModelIn(IrodoriTtsEngine.InstallPath)} --no-warmup" }));
        Assert.That(program.Requests.Select(request => (string?)request["text"]), Is.EqualTo(new[] { "テスト。" }), "It was tried once.");
        Assert.That(Leftovers(), Is.Empty);

        int requests = program.Server.Requests.Count;
        Assert.That(await model.Use(entry), Is.True);
        Assert.That(program.Server.Requests, Has.Count.EqualTo(requests), "What is there is not downloaded again.");
        Assert.That(VoiceEngineStore.Load(), Has.Length.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task An_installation_goes_on_when_the_page_is_left_and_can_be_stopped()
    {
        using var program = new IrodoriTestProgram();
        program.Server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var left = new LocalEngineSetupViewModel(Known);
        await left.Refresh();
        var use = left.Use(left.Engines[0]);
        await Until(() => left.Engines[0].Progress.Value > 0.2, "The progress is shown.");
        Assert.That(left.IsBusy.Value, Is.False, "Another engine can be used meanwhile.");
        left.Dispose();
        Assert.That(await use, Is.False);
        Assert.That(IrodoriTestProgram.Installer.Status.State, Is.EqualTo(RuntimeComponentState.Installing));

        using var model = new LocalEngineSetupViewModel(Known);
        var view = new LocalEngineSetupView(model) { Margin = new(12) };
        var window = new Window { Width = 460, Height = 310, Content = view, RequestedThemeVariant = ThemeVariant.Light };
        window.Show();
        try
        {
            var entry = model.Engines.Single();
            await Until(() => entry.IsInstalling.Value, "The page shows the installation that goes on.");
            Assert.That(entry.Status.Value, Does.StartWith("ダウンロード中 ("));
            Assert.That((entry.CanUse.Value, entry.IsIndeterminate.Value), Is.EqualTo((false, false)));
            await Settle();
            var cancel = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CancelInstallationButton");
            Assert.That(cancel.IsEffectivelyVisible, Is.True);
            Capture(window, "irodori-setup");
            cancel.Command!.Execute(null);
            await Until(() => !entry.IsInstalling.Value, "It stops.");
            Assert.That((entry.Status.Value, entry.CanUse.Value), Is.EqualTo(("ダウンロードを中止しました。", true)));
            Assert.That((Directory.Exists(IrodoriTtsEngine.InstallPath), Leftovers().Length), Is.EqualTo((false, 0)));
            program.Server.Hold!.SetResult();
            program.Server.Hold = null;

            Assert.That(await model.Use(entry), Is.True, entry.Status.Value);
            Assert.That(VoiceEngineStore.Load().Single().IsLocalIrodoriTts, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task A_download_that_breaks_off_goes_on_with_another_connection()
    {
        const int part = 1 << 18;
        using var program = new IrodoriTestProgram(stallSeconds: 1);
        program.Server.Cuts = new([(part, false), (0, true), (part, true)]);
        await program.Install();
        Assert.That(program.Server.Requests, Is.EqualTo(new[]
        {
            "speech.zip", "irodori.gguf", $"irodori.gguf from {part}", $"irodori.gguf from {part}", $"irodori.gguf from {2 * part}"
        }));

        await Reinstall(RuntimeComponentFailureKind.Stalled, (0, true), (0, true), (0, true));
        await Reinstall(RuntimeComponentFailureKind.Damaged, ((1 << 20) + 1, true));
        program.Server.IgnoresRange = true;
        await Reinstall(null, (part, true));
        await Reinstall(RuntimeComponentFailureKind.Stalled, (part, true), (part, true), (part, true), (part, true));
        Assert.That(Leftovers(), Is.Empty);
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);

        async Task Reinstall(RuntimeComponentFailureKind? failure, params (int, bool)[] cuts)
        {
            program.Server.Cuts = new(cuts);
            var result = await IrodoriTestProgram.Installer.InstallAsync(reinstall: true, default);
            Assert.That(result.Failure?.Kind, Is.EqualTo(failure), result.Failure?.Message);
        }
    }

    // Beutl's settings ask the installer and its component, as here.
    [AvaloniaTest]
    public async Task Beutl_lists_updates_and_uninstalls_it()
    {
        using var program = new IrodoriTestProgram();
        var installer = IrodoriTestProgram.Installer;
        const string version = "v5-Small (speech.cpp 0.20.1)";
        Assert.That(await installer.Component.FindInstalledAsync(default), Is.Null);
        var release = await installer.Component.FindReleaseAsync(null, null!, default);
        Assert.That((release!.Version, release.IsUpdate, release.DownloadSize > 1 << 20), Is.EqualTo((version, false, true)));

        await program.Install();
        using var editor = Editor();
        using var model = Choose(editor);
        string recording = Path.Combine(_directory, "案内役.wav");
        File.WriteAllBytes(recording, IrodoriTtsServerTests.IrodoriServer.Wave());
        await model.AddReference(recording);
        var installed = await installer.Component.FindInstalledAsync(default);
        Assert.That(installed, Is.EqualTo(new RuntimeComponentInfo(version, IrodoriTtsEngine.InstallPath)));
        Assert.That((await installer.Component.FindReleaseAsync(installed, null!, default))!.IsUpdate, Is.False);
        Assert.That((await installer.Component.FindReleaseAsync(installed! with { Version = "v5-Small (speech.cpp 0.19.0)" }, null!, default))!.IsUpdate, Is.True);

        // The program has the model open, and what cannot run does not replace what does.
        Assert.That(IrodoriTtsEngine.IsRunning, Is.True);
        program.IsBroken = true;
        var update = await installer.InstallAsync(reinstall: true, default);
        Assert.That(update.Failure?.Message, Is.EqualTo("Irodori-TTSを動かせませんでした: the model is broken"));
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice("案内役"), null);
        program.IsBroken = false;
        Assert.That((await installer.InstallAsync(reinstall: true, default)).IsInstalled, Is.True);
        Assert.That(VoiceEngineStore.Load().Single().Voices, Has.Length.EqualTo(2));

        await installer.UninstallAsync(default);
        Assert.That((IrodoriTtsEngine.IsRunning, Directory.Exists(IrodoriTtsEngine.InstallPath), VoiceEngineStore.Load().Length), Is.EqualTo((false, false, 0)));
        Assert.That(await installer.Component.FindInstalledAsync(default), Is.Null);
        Assert.That(Leftovers(), Is.Empty);
        await Settle();
        Assert.That(model.CanAddReference.Value, Is.False, "An open tab is told.");

        await program.Install();
        Assert.That(VoiceEngineStore.Load().Single().Voices.Select(voice => voice.Name), Is.EqualTo(new[] { "参照音声なし", "案内役" }), "The recordings stayed.");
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

        // What was heard is added as it was, but not once another recording has the name.
        await model.SynthesizePreview(model.Text.Value, IrodoriTtsServerTests.VoiceRequest(model));
        await model.Generate();
        Assert.That(program.Requests.Count(request => (string?)request["type"] == "synthesize"), Is.EqualTo(3));
        await model.DeleteReference();
        await model.AddReference(recording);
        await model.Generate();
        Assert.That(program.Requests.Count(request => (string?)request["type"] == "synthesize"), Is.EqualTo(4));

        // The same name again is another voice, and a file that changed is not the one that was added.
        await model.AddReference(recording);
        Assert.That(model.SelectedVoice.Value!.Name, Is.EqualTo("案内役 2"));
        File.WriteAllBytes(kept, VoiceWave.Create(new float[96000], 48000));
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice("案内役"), null);
        Assert.That((string?)program.Requests[^1]["voice"], Is.EqualTo("voice3"));

        await model.DeleteReference();
        Assert.That((model.Message.Value, model.SelectedVoice.Value!.SpeakerUuid), Is.EqualTo(("参照音声を削除しました。", "none")));
        Assert.That(model.Voice.Value.Select(voice => voice.Name), Is.EqualTo(new[] { "参照音声なし", "案内役" }));
        foreach (string missing in new[] { "案内役 2", "../irodori" })
            Assert.That((await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(missing), null)))!.Message,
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
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("……", Voice(), null));
        Assert.That(refused!.Message, Does.StartWith("この本文は読み上げられません。").And.Contain("the text is empty after normalization"));
        program.Clear("refusal");
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        Assert.That(program.Starts, Has.Length.EqualTo(1), "It still takes requests after it refused one.");

        IrodoriTtsEngine.Reset();
        program.Set("broken");
        var broken = await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null));
        Assert.That(broken!.Message, Is.EqualTo("Irodori-TTSを動かせませんでした: the model is broken"));
        program.Clear("broken");
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", Voice(), null);
        Assert.That(program.Starts[^1], Does.Not.Contain("cpu"), "The GPU was not the problem.");

    }

    [AvaloniaTest]
    public async Task A_computer_without_a_build_is_told_so()
    {
        using var program = new IrodoriTestProgram(isSupported: false);
        using var model = new LocalEngineSetupViewModel(Known);
        await model.Refresh();
        var entry = model.Engines.Single();
        Assert.That(entry.CanUse.Value, Is.False);
        Assert.That(entry.Status.Value, Does.StartWith("このパソコンでは使えません。"));
        Assert.That(await IrodoriTestProgram.Installer.Component.FindReleaseAsync(null, null!, default), Is.Null);
        var result = await IrodoriTestProgram.Installer.InstallAsync(reinstall: false, default);
        Assert.That(result.Failure!.Kind, Is.EqualTo(RuntimeComponentFailureKind.Unsupported));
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
        await Assert.CatchAsync<OperationCanceledException>(() => speech);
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
    public async Task Mcp_installs_in_the_background_and_speaks()
    {
        using var program = new IrodoriTestProgram();
        program.Server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var extension = new VoiceMcpToolExtension { LocalEngines = Known, InstallWait = TimeSpan.FromMilliseconds(300) };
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
        Assert.That((started.GetProperty("state").GetString(), started.GetProperty("isRegistered").GetBoolean()), Is.EqualTo(("installing", false)));
        Assert.That(started.GetProperty("note").GetString(), Does.Contain("Beutl.Extensions.Voice.voice_discover_engines").And.Contain("Beutl.Extensions.Voice.voice_setup_engine"));
        await Until(() => IrodoriTestProgram.Installer.Status.Progress.Fraction > 0.2, "It is downloaded.");
        Assert.That(await Discover(), Is.EqualTo(("installing", "wait", true)));
        // An agent that waits is told that the user stopped it.
        IrodoriTestProgram.Installer.Cancel();
        await Until(() => !IrodoriTestProgram.Installer.Status.IsBusy, "It stops.");
        Assert.That(await Discover(), Is.EqualTo(("cancelled", "download", false)));
        program.Server.Hold.SetResult();
        program.Server.Hold = null;
        program.Server.Requests.Clear();
        extension.InstallWait = TimeSpan.FromSeconds(20);
        var set = await Invoke("voice_setup_engine", new { engineKey = "irodori-tts" });
        Assert.That((set.GetProperty("engineId").GetString(), set.GetProperty("kind").GetString()), Is.EqualTo(("irodori-tts", "irodori-tts")));
        Assert.That(await Discover(), Is.EqualTo(("ready", "use", false)));
        await Invoke("voice_setup_engine", new { engineKey = "irodori-tts" });
        Assert.That(program.Server.Requests, Has.Count.EqualTo(2), "It is installed once.");

        var voices = (await Invoke("voice_list_voices", new { engineId = "irodori-tts" })).GetProperty("voices");
        Assert.That(voices[0].GetProperty("acceptsVoiceCaption").GetBoolean(), Is.True);
        await Invoke("voice_generate", new
        {
            text = "[calm]こんにちは。",
            voice = new { engineId = "irodori-tts", speakerUuid = "none", styleId = 0, irodori = new { voiceCaption = "低い声", seed = 7 } }
        });
        Assert.That(editor.Scene.Children.Single().Name.Value, Is.EqualTo("こんにちは。"));
        Assert.That((string?)program.Requests[^1]["voice_caption"], Is.EqualTo("低い声"));

        // Its options are its own, whether it is registered or not.
        VoiceEngineStore.Delete("irodori-tts");
        await Invoke("voice_generate", new { text = "こんにちは。", voice = new { engineId = "irodori-tts", speakerUuid = "none", styleId = 0, irodori = new { seed = 8 } } });
        Assert.That((int?)program.Requests[^1]["seed"], Is.EqualTo(8));
    }

    [Test]
    public async Task Released_program_speaks()
    {
        if (Environment.GetEnvironmentVariable("VOICE_IRODORI_TTS_HOME") is not { } home)
        {
            Assert.Ignore("Set VOICE_IRODORI_TTS_HOME to the irodori-tts folder that Beutl installed to enable this integration test.");
            return;
        }
        Directory.CreateSymbolicLink(IrodoriTtsEngine.InstallPath, home);
        Assert.That(IrodoriTtsEngine.IsInstalled, Is.True);
        try
        {
            VoiceEngineStore.Save(IrodoriTtsEngine.Discover());
            await EngineComponentTests.SpeakAsIrodori();
        }
        finally { IrodoriTtsEngine.Reset(); }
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
