using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text;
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
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.Extensions.Voice.Tests;

// Irodori-TTS-Server, whose API a local server answers here as the server itself does.
public class IrodoriTtsServerTests
{
    private string _directory = null!;
    private string? _previousHome;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "voice-irodori-server-" + Guid.NewGuid());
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

    private static async Task<TtsTabViewModel> Connect(TestEditor editor, IrodoriServer server)
    {
        var model = new TtsTabViewModel(new(), editor);
        Assert.That(await model.SaveConnection("", server.Url), Is.True, model.ConnectionMessage.Value);
        return model;
    }

    private static async Task Settle()
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
    }

    private static void Capture(TopLevel topLevel, string name)
    {
        if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is not { } directory) return;
        Directory.CreateDirectory(directory);
        using var frame = topLevel.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(directory, name + ".png"), new PngBitmapEncoderOptions());
    }

    [AvaloniaTest]
    [TestCase("")]
    [TestCase("v1")]
    public async Task A_url_is_recognized_as_an_irodori_tts_server(string path)
    {
        using var server = new IrodoriServer();
        using var editor = Editor();
        using var model = new TtsTabViewModel(new(), editor);
        Assert.That(await model.SaveConnection("", server.Url + path), Is.True, model.ConnectionMessage.Value);
        var saved = VoiceEngineStore.Load().Single();
        Assert.That((saved.Name, saved.Version, saved.Url, saved.IsIrodoriTts), Is.EqualTo(("Irodori-TTS-Server", "v5-Small", server.Url, true)));
        Assert.That(saved.Voices.Select(voice => (voice.Name, voice.SpeakerUuid, voice.AcceptsVoiceCaption)),
            Is.EqualTo(new[] { ("参照音声なし", "none", true), ("alice", "alice", false), ("案内役", "案内役", false) }));
        Assert.That(model.IsIrodoriTts.Value, Is.True);
        Assert.That(model.CanEditConnection.Value, Is.True);
        Assert.That(model.CanAddReference.Value, Is.False, "The server keeps its recordings itself.");
        Assert.That(model.CanEditAccent.Value, Is.False);
        Assert.That((model.EngineCapabilities.Value.AdjustSpeed, model.EngineCapabilities.Value.AdjustPitch,
            model.EngineCapabilities.Value.AdjustIntonation, model.EngineCapabilities.Value.AdjustVolume), Is.EqualTo((true, false, false, false)));

        server.Voices.Add("bob");
        await model.ReloadEngine();
        Assert.That(model.Message.Value, Is.EqualTo("Irodori-TTS-Server v5-Small に接続しました。"));
        Assert.That(model.Voice.Value.Select(voice => voice.Name), Does.Contain("bob"));
        using var dictionary = new VoiceDictionaryViewModel();
        Assert.That(dictionary.Engines.Value.Select(engine => engine.Id), Does.Not.Contain(saved.Id), "Irodori-TTS has no dictionary.");
        await Assert.ThrowsAsync<NotSupportedException>(() => VoiceDictionaryService.LoadAsync(saved));
    }

    [AvaloniaTest]
    public async Task A_url_without_either_api_reports_the_first_error()
    {
        using var server = new IrodoriServer { Owner = "openai", HidesHealth = true };
        using var editor = Editor();
        using var model = new TtsTabViewModel(new(), editor);
        Assert.That(await model.SaveConnection("他のサーバー", server.Url), Is.False);
        Assert.That(model.ConnectionMessage.Value, Does.Contain("HTTP 404"));
        Assert.That(VoiceEngineStore.Load(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Speech_is_generated_with_captions_and_its_tags_stay_out_of_subtitles()
    {
        using var server = new IrodoriServer();
        using var editor = Editor();
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var model = await Connect(editor, server);
        model.SelectedVoice.Value = model.Voice.Value[0];
        Assert.That(model.CanDescribeVoice.Value, Is.True);
        model.Subtitles.Selected.Value = model.Subtitles.Choices.Value.First(choice => choice.Name == "標準字幕");
        model.Text.Value = "[cheerful, animated]おはよう。<whisper>内緒だよ。</whisper>";
        model.IrodoriStyleCaption.Value = "明るく元気な話し方。 ";
        model.IrodoriVoiceCaption.Value = "落ち着いた低めの女性の声。";
        model.IrodoriSeed.Value = 1234;
        model.SpeedScale.Value = 1.25;
        model.PitchScale.Value = 0.1;
        await model.Generate();

        var element = editor.Scene.Children.Single(x => x.Objects.OfType<TtsController>().Any());
        Assert.That(JsonNode.DeepEquals(server.LastRequest, JsonNode.Parse("""
            {"model":"irodori-tts","input":"[cheerful, animated]おはよう。<whisper>内緒だよ。</whisper>","voice":"none",
             "response_format":"wav","speed":1.25,"irodori":{"seed":1234,"style_caption":"明るく元気な話し方。","voice_caption":"落ち着いた低めの女性の声。"}}
            """)), Is.True, server.LastRequest?.ToJsonString());
        var controller = element.Objects.OfType<TtsController>().Single();
        Assert.That(controller.Text.Value, Is.EqualTo(model.Text.Value));
        var settings = controller.Generation.Value!.Settings;
        Assert.That(settings.Irodori, Is.EqualTo(new IrodoriVoice
        {
            StyleCaption = "明るく元気な話し方。", VoiceCaption = "落ち着いた低めの女性の声。", Seed = 1234
        }));
        Assert.That((settings.PitchScale, settings.IntonationScale, settings.VolumeScale), Is.EqualTo((0d, 1d, 1d)));
        Assert.That(element.Name.Value, Is.EqualTo("おはよう。内緒だよ。"));
        var caption = editor.Scene.EnumerateAllChildren<TextBlock>().Single();
        Assert.That(caption.Text.Value, Is.EqualTo("おはよう。内緒だよ。"));
        // 0.5 seconds of speech, with 0.1 seconds before and after it in place of the server's own silence.
        Assert.That(element.Length.Value.ToSeconds(), Is.EqualTo(0.7).Within(0.021));

        using var details = TtsControllerTests.CreateModel(editor, controller);
        Assert.That(details.IsIrodoriTts.Value, Is.True);
        Assert.That(details.IrodoriStyleCaption.Value, Is.EqualTo("明るく元気な話し方。"));
        controller.Text.Value = "[sad]さようなら。";
        details.ChangeIrodoriSeed();
        await details.Regenerate();
        Assert.That(details.Message.Value, Is.EqualTo("音声を再生成しました。"));
        Assert.That((string?)server.LastRequest!["input"], Is.EqualTo("[sad]さようなら。"));
        Assert.That((int)server.LastRequest["irodori"]!["seed"]!, Is.EqualTo(details.IrodoriSeed.Value).And.Not.EqualTo(1234));
        Assert.That(caption.Text.Value, Is.EqualTo("さようなら。"));
        Assert.That(element.Name.Value, Is.EqualTo("さようなら。"));
        Assert.That(details.GenerationSettings.Value, Does.Contain("話し方: 明るく元気な話し方。"));
    }

    [AvaloniaTest]
    public async Task A_voice_with_reference_audio_is_not_described()
    {
        using var server = new IrodoriServer();
        using var editor = Editor();
        using var model = await Connect(editor, server);
        model.SelectedVoice.Value = model.Voice.Value[0];
        model.IrodoriVoiceCaption.Value = "低い声";
        model.SelectedVoice.Value = model.Voice.Value.Single(voice => voice.Name == "案内役");
        Assert.That(model.CanDescribeVoice.Value, Is.False);
        model.Text.Value = "こんにちは。";
        model.PresetName.Value = "案内役の声";
        model.AddPreset();
        var preset = VoicePresetStore.Load(VoicePresetStore.GlobalPath).Single();
        Assert.That(preset.Settings.Irodori, Is.EqualTo(new IrodoriVoice()));
        // A project can name both, which the server would refuse.
        await VoiceSynthesisService.SynthesizeAsync("こんにちは。", preset.Settings with { Irodori = new() { VoiceCaption = "低い声" } }, null);
        Assert.That((string?)server.LastRequest!["voice"], Is.EqualTo("案内役"));
        Assert.That(server.LastRequest["irodori"]!.AsObject().Select(option => option.Key), Is.EqualTo(new[] { "seed" }));

        // The description stays for the voice it is for, and presets bring their own.
        model.SelectedVoice.Value = model.Voice.Value[0];
        Assert.That(model.IrodoriVoiceCaption.Value, Is.EqualTo("低い声"));
        model.ApplyPreset();
        Assert.That(model.SelectedVoice.Value!.Name, Is.EqualTo("案内役"));
        Assert.That(model.IrodoriVoiceCaption.Value, Is.Empty);
        model.IrodoriStyleCaption.Value = "静かに話す";
        Assert.That(model.PresetDetails.Value, Does.Contain("話し方: なし → 静かに話す"));
    }

    [AvaloniaTest]
    public async Task What_was_previewed_is_added_without_generating_it_again()
    {
        using var server = new IrodoriServer();
        using var editor = Editor();
        using var model = await Connect(editor, server);
        model.SelectedVoice.Value = model.Voice.Value[1];
        model.Text.Value = "こんにちは。";
        Assert.That(await Preview(), Is.Not.Null);
        await model.Generate();
        Assert.That(server.SpeechCount, Is.EqualTo(1));
        Assert.That(editor.Scene.Children, Has.Count.EqualTo(1));
        model.ChangeIrodoriSeed();
        await model.Generate();
        Assert.That(server.SpeechCount, Is.EqualTo(2), "Another seed is another take.");
        await Preview();
        await Preview();
        Assert.That(server.SpeechCount, Is.EqualTo(4), "A preview always asks the server, whose voices can change.");

        Task<VoiceSynthesisResult?> Preview() => model.SynthesizePreview(model.Text.Value, VoiceRequest(model));
    }

    // The settings as the tab asks for them.
    internal static VoiceSettings VoiceRequest(TtsTabViewModel model)
    {
        var state = new JsonObject();
        model.WriteToJson(state);
        return state["VoiceSettings"].Deserialize<VoiceSettings>()!;
    }

    [TestCase(503, "Model is still loading. Retry after a moment. timeout=300.0s", "少し待って")]
    [TestCase(400, "The text is too long.", "The text is too long.")]
    public async Task Errors_say_what_the_server_said(int status, string message, string expected)
    {
        using var server = new IrodoriServer();
        var engine = await HttpVoiceEngine.DiscoverAsync(new() { Url = server.Url });
        VoiceEngineStore.Save(engine);
        server.Failure = (status, message);
        var voice = new VoiceSettings { EngineId = engine.Id, SpeakerUuid = "alice", Irodori = new() };
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => VoiceSynthesisService.SynthesizeAsync("こんにちは。", voice, null));
        Assert.That(error!.Message, Does.StartWith("Irodori-TTS-Server: ").And.Contain(expected).And.Contain($"HTTP {status}").And.Contain(message));
        await Assert.ThrowsAsync<NotSupportedException>(() => VoiceSynthesisService.CreateQueryAsync("こんにちは。", voice));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task An_api_key_is_asked_for_sent_and_kept_apart(bool hidesHealth)
    {
        using var server = new IrodoriServer { ApiKey = "s3cret", HidesHealth = hidesHealth };
        using var editor = Editor();
        using var model = new TtsTabViewModel(new(), editor);
        Assert.That(await model.SaveConnection("", server.Url), Is.False);
        if (!hidesHealth) Assert.That(model.ConnectionMessage.Value, Does.Contain("このサーバーにはAPIキーが必要です。").And.Contain("HTTP 401"));
        Assert.That(await model.SaveConnection("", server.Url, apiKey: "wrong"), Is.False);
        if (!hidesHealth) Assert.That(model.ConnectionMessage.Value, Does.Contain("APIキーが違います。"));
        Assert.That(VoiceEngineStore.Load(), Is.Empty);

        Assert.That(await model.SaveConnection("自宅のサーバー", server.Url, apiKey: " s3cret "), Is.True, model.ConnectionMessage.Value);
        var saved = VoiceEngineStore.Load().Single();
        Assert.That(saved.ApiKey, Is.EqualTo("s3cret"));
        Assert.That(saved.ToString(), Is.EqualTo("自宅のサーバー"));
        Assert.That(File.ReadAllText(VoiceEngineStore.GlobalPath), Does.Not.Contain("s3cret"));
        if (!OperatingSystem.IsWindows())
            Assert.That(File.GetUnixFileMode(VoiceEngineStore.KeysPath), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));

        model.SelectedVoice.Value = model.Voice.Value[1];
        model.Text.Value = "こんにちは。";
        await model.Generate();
        Assert.That(model.Message.Value, Does.Not.Contain("HTTP"));
        var controller = editor.Scene.Children.Single().Objects.OfType<TtsController>().Single();
        Assert.That(JsonSerializer.Serialize(controller.Generation.Value), Does.Not.Contain("s3cret"), "Projects are shared.");
        await model.ReloadEngine();
        Assert.That(VoiceEngineStore.Load().Single().ApiKey, Is.EqualTo("s3cret"));

        server.ApiKey = "changed";
        await model.ReloadEngine();
        Assert.That(model.Message.Value, Does.Contain("APIキーが違います。").And.Contain("接続先を編集"));
        Assert.That(await model.SaveConnection(saved.Name, saved.Url, saved.Id, apiKey: "changed"), Is.True, model.ConnectionMessage.Value);
        Assert.That(VoiceEngineStore.Load().Single().ApiKey, Is.EqualTo("changed"));
        model.DeleteConnection();
        Assert.That(File.Exists(VoiceEngineStore.KeysPath), Is.False);
    }

    [AvaloniaTest]
    public async Task Connection_editor_hides_the_api_key_it_takes()
    {
        using var server = new IrodoriServer { ApiKey = "s3cret" };
        using var editor = Editor();
        using var model = new TtsTabViewModel(new(), editor);
        Assert.That(await model.SaveConnection("", server.Url, apiKey: "s3cret"), Is.True, model.ConnectionMessage.Value);
        var view = new VoiceEditorView { DataContext = model };
        var window = new Window { Width = 360, Height = 600, Content = view };
        window.Show();
        try
        {
            typeof(VoiceEditorView).GetMethod("ShowConnectionEditor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(view, [true]);
            await Settle();
            var fields = ((Panel)((Flyout)Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(view.FindControl<Button>("EngineMenuButton")!)!).Content!).Children;
            var key = fields.OfType<TextBox>().Single(field => field.Name == "ConnectionApiKeyInput");
            Assert.That((key.Text, key.PasswordChar), Is.EqualTo(("s3cret", '●')));
            Capture(TopLevel.GetTopLevel(key)!, "irodori-api-key");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task The_faster_variant_takes_no_description_of_a_voice()
    {
        using var server = new IrodoriServer { Checkpoint = "Aratako/Irodori-TTS-v5-Small-MF" };
        using var editor = Editor();
        using var model = await Connect(editor, server);
        model.SelectedVoice.Value = model.Voice.Value[0];
        Assert.That((model.SelectedVoice.Value.SpeakerUuid, model.CanDescribeVoice.Value), Is.EqualTo(("none", false)));
        model.IrodoriVoiceCaption.Value = "低い声";
        model.Text.Value = "こんにちは。";
        await model.Generate();
        Assert.That(server.LastRequest!["irodori"]!.AsObject().Select(option => option.Key), Is.EqualTo(new[] { "seed" }));
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(460, true)]
    public async Task Speech_page_renders_the_captions_and_the_seed(int width, bool light)
    {
        using var server = new IrodoriServer();
        using var editor = Editor();
        using var model = await Connect(editor, server);
        model.SelectedVoice.Value = model.Voice.Value[0];
        model.Text.Value = "[cheerful]おはようございます。<whisper>内緒の話です。</whisper>";
        var view = new TtsTabView { DataContext = model };
        var window = new Window { Width = width, Height = 960, Content = view, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        window.Show();
        try
        {
            var voice = view.FindControl<VoiceEditorView>("VoiceEditor")!;
            voice.FindControl<Expander>("TuningExpander")!.IsExpanded = true;
            await Settle();
            await Settle();
            Assert.That(voice.GetVisualDescendants().OfType<NumberField>().Where(number => number.IsEffectivelyVisible)
                .Select(number => Avalonia.Automation.AutomationProperties.GetName(number)), Is.EqualTo(new[] { "話速", "シード", "前無音（秒）", "後無音（秒）" }));
            Assert.That(voice.FindControl<Expander>("AccentExpander")!.IsVisible, Is.False);
            var description = voice.FindControl<TextBox>("IrodoriVoiceCaptionInput")!;
            Assert.That(description.IsEffectivelyVisible, Is.True);
            foreach (var input in new Control[] { description, voice.FindControl<TextBox>("IrodoriStyleCaptionInput")!, voice.FindControl<NumberField>("IrodoriSeedInput")! })
                Assert.That(input.Bounds.Width, Is.InRange(120, width));
            model.SelectedVoice.Value = model.Voice.Value[1];
            await Settle();
            Assert.That(description.IsEffectivelyVisible, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task A_caption_typed_into_a_generated_element_is_one_undo_step()
    {
        using var server = new IrodoriServer();
        using var editor = Editor();
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var model = await Connect(editor, server);
        model.SelectedVoice.Value = model.Voice.Value[1];
        model.Text.Value = "こんにちは。";
        await model.Generate();
        var controller = editor.Scene.Children.Single().Objects.OfType<TtsController>().Single();
        using var details = TtsControllerTests.CreateModel(editor, controller);
        var view = new VoiceEditorView { DataContext = details };
        var window = new Window { Width = 360, Height = 800, Content = view };
        window.Show();
        try
        {
            view.FindControl<Expander>("TuningExpander")!.IsExpanded = true;
            await Settle();
            int before = editor.History.UndoCount;
            var caption = view.FindControl<TextBox>("IrodoriStyleCaptionInput")!;
            caption.Focus();
            foreach (string letter in new[] { "静", "か", "に" })
            {
                window.KeyPressQwerty(Avalonia.Input.PhysicalKey.A, Avalonia.Input.RawInputModifiers.None);
                window.KeyTextInput(letter);
                window.KeyReleaseQwerty(Avalonia.Input.PhysicalKey.A, Avalonia.Input.RawInputModifiers.None);
            }
            Assert.That(controller.Draft.Value!.Settings.Irodori!.StyleCaption, Is.EqualTo("静かに"));
            Assert.That(editor.History.UndoCount, Is.EqualTo(before));
            view.FindControl<Button>("ChangeIrodoriSeedButton")!.Focus();
            await Settle();
            Assert.That(editor.History.UndoCount, Is.EqualTo(before + 1));
            Assert.That(editor.History.Undo(), Is.True);
            Assert.That(caption.Text, Is.Null.Or.Empty);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task Mcp_registers_and_speaks_with_the_server()
    {
        using var server = new IrodoriServer();
        var extension = new VoiceMcpToolExtension();
        using var editor = Editor();
        Task<McpToolResult> Call(string name, object arguments) => extension.InvokeAsync(new McpToolCall(name,
            JsonSerializer.SerializeToElement(arguments, new JsonSerializerOptions(JsonSerializerDefaults.Web)), editor, new Services()), default).AsTask();
        async Task<JsonElement> Invoke(string name, object arguments)
        {
            var result = await Call(name, arguments);
            Assert.That(result.IsError, Is.False, string.Join("\n", result.Content.OfType<McpTextContent>().Select(x => x.Text)));
            return result.StructuredContent!.Value;
        }

        string engineId = (await Invoke("voice_register_engine", new { url = server.Url })).GetProperty("engineId").GetString()!;
        Assert.That((await Invoke("voice_list_engines", new { })).GetProperty("engines")[1].GetProperty("kind").GetString(), Is.EqualTo("irodori-tts-server"));
        var voices = (await Invoke("voice_list_voices", new { engineId })).GetProperty("voices");
        Assert.That(voices.EnumerateArray().Select(voice => voice.GetProperty("acceptsVoiceCaption").GetBoolean()), Is.EqualTo(new[] { true, false, false }));

        await Invoke("voice_generate", new { text = "[calm]こんにちは。", voice = new { engineId, speakerUuid = "alice", styleId = 0 } });
        var element = editor.Scene.Children.Single();
        Assert.That(element.Name.Value, Is.EqualTo("こんにちは。"), "Its speech is recognized without values of its own.");
        await Invoke("voice_regenerate", new
        {
            elementId = element.Id.Value, text = "[sad]さようなら。",
            voice = new { engineId, speakerUuid = "none", styleId = 0, irodori = new { styleCaption = "悲しそうに", voiceCaption = "低い声", seed = 7 } }
        });
        Assert.That(element.Name.Value, Is.EqualTo("さようなら。"));
        Assert.That(server.LastRequest!["irodori"]!.ToJsonString(), Is.EqualTo(JsonNode.Parse("""{"seed":7,"style_caption":"悲しそうに","voice_caption":"低い声"}""")!.ToJsonString()));
        var analysis = await Call("voice_analyze", new { text = "こんにちは。", voice = new { engineId, speakerUuid = "alice", styleId = 0 } });
        Assert.That(analysis.IsError, Is.True);
        Assert.That(analysis.Content.OfType<McpTextContent>().Single().Text, Does.Contain("解析に対応していません"));
    }

    [TestCase("[soft breathy giggle]もう、<emphasis>絶対</emphasis>だよ。", "もう、絶対だよ。")]
    [TestCase("<soft><slow>おやすみ。</slow></soft>[long breathy sigh]", "おやすみ。")]
    [TestCase("1 < 2 で、<b>は残る", "1 < 2 で、<b>は残る")]
    public void Tags_are_not_part_of_what_is_heard(string text, string expected) => Assert.That(IrodoriVoice.RemoveTags(text), Is.EqualTo(expected));

    [Test]
    public void Settings_survive_a_project_file_and_keep_to_what_the_engine_takes()
    {
        var settings = new VoiceSettings
        {
            EngineId = "irodori-tts", EngineName = "Irodori-TTS", SpeakerName = "参照音声なし", PitchScale = 0.1, VolumeScale = 2, AnalyzeWithVoiceVox = true,
            Irodori = new() { StyleCaption = "静かに", VoiceCaption = "低い声", Seed = 5 }
        }.WithSupportedTuning();
        Assert.That((settings.PitchScale, settings.VolumeScale, settings.AnalyzeWithVoiceVox), Is.EqualTo((0d, 1d, false)));
        Assert.That(JsonSerializer.Deserialize<VoiceSettings>(JsonSerializer.Serialize(settings)), Is.EqualTo(settings));
        Assert.That(JsonSerializer.Serialize(new VoiceSettings()), Does.Not.Contain("Irodori"));
        Assert.That(settings.Describe(), Does.Contain("話速 1・シード 5\n話し方: 静かに\n声の説明: 低い声\n前無音"));
        Assert.That(settings.DescribeDifferences(settings with { Irodori = new() { StyleCaption = "静かに", Seed = 6 } }),
            Is.EqualTo("声の説明: 低い声 → なし\nシード: 5 → 6"));
    }

    [Test]
    public void Silence_with_noise_and_a_click_is_replaced_around_the_speech()
    {
        byte[] wave = IrodoriServer.Wave();
        byte[] adjusted = VoiceWave.AdjustNoisySilence(wave, 0.2, 0.3);
        Assert.That(VoiceWave.TryReadFormat(adjusted, out var format), Is.True);
        short At(double seconds) => BinaryPrimitives.ReadInt16LittleEndian(adjusted.AsSpan(format.DataOffset + (int)(seconds * 48000) * 2));
        Assert.That(format.DataLength / 2 / 48000.0, Is.EqualTo(1).Within(0.021), "0.5 seconds of speech between the two silences.");
        Assert.That(Enumerable.Range(0, 7000).All(i => At(i / 48000.0) == 0), Is.True, "Neither the click nor the noise before the speech is left.");
        Assert.That(Enumerable.Range(0, 480).Max(i => Math.Abs((int)At(0.18 + i / 48000.0))), Is.InRange(1, 30), "The last of the noise is kept.");
        Assert.That(Enumerable.Range(0, 480).Max(i => Math.Abs((int)At(0.3 + i / 48000.0))), Is.GreaterThan(5000));

        byte[] untouched = VoiceWave.Create(new float[4800], 48000);
        Assert.That(VoiceWave.AdjustNoisySilence(untouched, 1, 1), Is.SameAs(untouched), "Nothing is heard in it.");
        Assert.That(VoiceWave.AdjustNoisySilence([1, 2, 3], 1, 1), Is.EqualTo(new byte[] { 1, 2, 3 }));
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

    internal sealed class IrodoriServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public IrodoriServer()
        {
            using var port = new TcpListener(IPAddress.Loopback, 0);
            port.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
            port.Stop();
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (_listener.IsListening)
                    {
                        var context = await _listener.GetContextAsync();
                        object result = await Answer(context);
                        byte[] body = result as byte[] ?? JsonSerializer.SerializeToUtf8Bytes(result);
                        context.Response.ContentLength64 = body.Length;
                        await context.Response.OutputStream.WriteAsync(body);
                        context.Response.Close();
                    }
                }
                catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException && !_listener.IsListening) { }
            });
        }

        public string Url { get; }
        public string Owner { get; set; } = "irodori-tts";
        public string Checkpoint { get; set; } = "Aratako/Irodori-TTS-v5-Small";
        public string? ApiKey { get; set; }
        public bool HidesHealth { get; set; }
        public List<string> Voices { get; } = ["alice", "none", "案内役"];
        public (int Status, string Message)? Failure { get; set; }
        public int SpeechCount { get; private set; }
        public JsonObject? LastRequest { get; private set; }

        private async Task<object> Answer(HttpListenerContext context)
        {
            string path = context.Request.Url!.AbsolutePath;
            if (path.StartsWith("/v1/") && ApiKey != null && context.Request.Headers["Authorization"] != "Bearer " + ApiKey)
            {
                context.Response.StatusCode = 401;
                return new { error = new { message = "Invalid API key.", type = "authentication_error" } };
            }
            switch (path)
            {
                case "/health" when !HidesHealth:
                    return new { status = "ok", model = new { id = "irodori-tts", hf_checkpoint = Checkpoint } };
                case "/v1/models":
                    return new { @object = "list", data = new[] { new { id = "irodori-tts", @object = "model", created = 0, owned_by = Owner } } };
                case "/v1/audio/voices":
                    return new { @object = "list", data = Voices.Select(id => new { id, @object = "voice", no_ref = id == "none" }).ToArray() };
                case "/v1/audio/speech":
                    using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                        LastRequest = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
                    if (Failure is { } failure)
                    {
                        context.Response.StatusCode = failure.Status;
                        return new { error = new { message = failure.Message, type = "invalid_request_error" } };
                    }
                    SpeechCount++;
                    return Wave();
                default:
                    context.Response.StatusCode = 404;
                    return new { detail = "Not Found" };
            }
        }

        // A click, 0.25 seconds of noise, 0.5 seconds of speech and 0.3 seconds of noise, at 48 kHz as Irodori-TTS speaks.
        public static byte[] Wave()
        {
            var random = new Random(1);
            var samples = new float[(int)(48000 * 1.05)];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = i is >= 12000 and < 36000 ? 0.25f * MathF.Sin(i * 0.05f) : (random.NextSingle() - 0.5f) * 0.001f;
            samples[10] = 0.01f;
            return VoiceWave.Create(samples, 48000);
        }

        public void Dispose()
        {
            _listener.Stop();
            _loop.GetAwaiter().GetResult();
            _listener.Close();
        }
    }
}
