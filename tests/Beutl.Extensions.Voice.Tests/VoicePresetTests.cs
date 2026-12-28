using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Operators;
using Beutl.Extensions.Voice.Services;
using Beutl.Extensions.Voice.ViewModels;
using Beutl.Extensions.Voice.Views;
using Beutl.Serialization;
using FluentAvalonia.UI.Controls;

namespace Beutl.Extensions.Voice.Tests;

public class VoicePresetTests
{
    private string _directory = null!;
    private string? _previousHome;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "voice-presets-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        _previousHome = Environment.GetEnvironmentVariable("BEUTL_HOME");
        Environment.SetEnvironmentVariable("BEUTL_HOME", _directory);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("BEUTL_HOME", _previousHome);
        Directory.Delete(_directory, recursive: true);
    }

    private TestEditor Editor(string name = "scene") => new(Path.Combine(_directory, name + ".bescene"));

    private static TtsTabViewModel Model(TestEditor editor)
    {
        var model = new TtsTabViewModel(new TtsTabExtension(), editor);
        model.Voice.Value =
        [
            new VoiceMetadata { Name = "同名の話者", SpeakerUuid = "speaker-a", Version = "1", Styles = [new VoiceStyle { Id = 1, Name = "通常" }] },
            new VoiceMetadata { Name = "同名の話者", SpeakerUuid = "speaker-b", Version = "2", Styles = [new VoiceStyle { Id = 2, Name = "通常" }] }
        ];
        model.SelectedVoice.Value = model.Voice.Value[1];
        model.IsEnabled.Value = true;
        model.Text.Value = "こんにちは。保存した声で読み上げます。";
        SetParameters(model);
        return model;
    }

    private static void SetParameters(TtsTabViewModel model)
    {
        model.SpeedScale.Value = 1.3;
        model.PitchScale.Value = -0.05;
        model.IntonationScale.Value = 0.8;
        model.VolumeScale.Value = 0.6;
        model.PrePhonemeLength.Value = 0.3;
        model.PostPhonemeLength.Value = 0.4;
    }

    [Test]
    public void Store_keeps_same_named_presets_distinct_and_does_not_overwrite_other_edits()
    {
        string path = Path.Combine(_directory, "presets.json");
        var first = new VoicePreset { Name = "ナレーター", Settings = new() { SpeakerUuid = "a" } };
        var second = first with { Id = Guid.NewGuid(), Settings = new() { SpeakerUuid = "b" } };
        VoicePresetStore.Save(path, first);
        VoicePresetStore.Save(path, second);
        VoicePresetStore.Save(path, first with { Name = "変更後", Settings = first.Settings with { SpeedScale = 1.5 } });
        var reloaded = VoicePresetStore.Load(path);
        Assert.That(reloaded.Single(x => x.Id == first.Id).Name, Is.EqualTo("変更後"));
        Assert.That(reloaded.Single(x => x.Id == second.Id), Is.EqualTo(second));
        VoicePresetStore.Delete(path, first.Id);
        Assert.That(VoicePresetStore.Load(path), Is.EqualTo(new[] { second }));
        File.WriteAllText(path, "broken json");
        Assert.Throws<JsonException>(() => VoicePresetStore.Save(path, first));
        Assert.That(File.ReadAllText(path), Is.EqualTo("broken json"));
    }

    [AvaloniaTest]
    public void Presets_restore_every_value_by_id_and_are_shared_with_unsaved_scenes()
    {
        using var editor = Editor();
        editor.Scene.Uri = null;
        using var model = Model(editor);
        model.PresetName.Value = "いつもの声";
        model.AddPreset();
        var preset = model.SelectedPreset.Value!;
        model.SelectedVoice.Value = model.Voice.Value[0];
        model.SpeedScale.Value = 0.8;
        model.PitchScale.Value = 0.1;
        model.IntonationScale.Value = 1.2;
        model.VolumeScale.Value = 1.5;
        model.PrePhonemeLength.Value = 0;
        model.PostPhonemeLength.Value = 0;
        Assert.That(model.PresetDetails.Value, Does.Contain("1.3 → 0.8"));
        model.ApplyPreset();
        Assert.That(model.SelectedVoice.Value!.SpeakerUuid, Is.EqualTo("speaker-b"));
        Assert.That(model.SelectedStyle.Value!.Id, Is.EqualTo(2));
        Assert.That(new[] { model.SpeedScale.Value, model.PitchScale.Value, model.IntonationScale.Value, model.VolumeScale.Value, model.PrePhonemeLength.Value, model.PostPhonemeLength.Value },
            Is.EqualTo(new[] { 1.3, -0.05, 0.8, 0.6, 0.3, 0.4 }));
        model.DuplicatePreset();
        Assert.That(model.SelectedPreset.Value!.Id, Is.Not.EqualTo(preset.Id));
        model.PresetName.Value = preset.Name;
        model.RenamePreset();
        model.SpeedScale.Value = 1.1;
        model.UpdatePreset();
        Assert.That(model.Presets.Value.Single(x => x.Id == preset.Id).Settings.SpeedScale, Is.EqualTo(1.3));
        model.DeletePreset();
        using var otherEditor = Editor("other");
        using var other = Model(otherEditor);
        Assert.That(other.Presets.Value.Single(), Is.EqualTo(preset));
        using var reopened = Model(editor);
        Assert.That(reopened.Presets.Value.Single(), Is.EqualTo(preset));
        Assert.That(File.Exists(Path.Combine(_directory, "voice", "presets.json")), Is.True);
        Assert.That(Directory.GetFiles(_directory, "*.voice-presets.json"), Is.Empty);
    }

    [AvaloniaTest]
    public void Cross_tab_edits_preserve_latest_fields_and_do_not_recreate_deleted_presets()
    {
        using var editor = Editor();
        using var otherEditor = Editor("other");
        using var first = Model(editor);
        first.PresetName.Value = "共通の声";
        first.AddPreset();
        var id = first.SelectedPreset.Value!.Id;
        using var second = Model(otherEditor);
        second.SelectedPreset.Value = second.Presets.Value.Single();

        first.SpeedScale.Value = 1.6;
        first.UpdatePreset();
        second.PresetName.Value = "変更後の名前";
        second.RenamePreset();
        Assert.That(second.SelectedPreset.Value!.Settings.SpeedScale, Is.EqualTo(1.6));
        first.SpeedScale.Value = 1.7;
        first.UpdatePreset();
        var stored = VoicePresetStore.Load(VoicePresetStore.GlobalPath).Single();
        Assert.That(stored.Name, Is.EqualTo("変更後の名前"), "Updating tuning must retain another tab's rename.");
        Assert.That(stored.Settings.SpeedScale, Is.EqualTo(1.7));
        Assert.That(first.SelectedPreset.Value, Is.EqualTo(stored));

        first.DeletePreset();
        second.PresetName.Value = "削除後の改名";
        second.RenamePreset();
        Assert.That(VoicePresetStore.Load(VoicePresetStore.GlobalPath), Is.Empty);
        Assert.That(second.PresetMessage.Value, Does.Contain("削除されています"));
        second.UpdatePreset();
        Assert.That(VoicePresetStore.Load(VoicePresetStore.GlobalPath), Is.Empty);
        Assert.That(second.PresetMessage.Value, Does.Contain("削除されています"));
        second.DuplicatePreset();
        Assert.That(VoicePresetStore.Load(VoicePresetStore.GlobalPath).Single().Id, Is.Not.EqualTo(id),
            "Explicitly duplicating the cached preset still creates a new preset.");
    }

    [AvaloniaTest]
    public void Missing_voice_does_not_fall_back_to_same_name_or_style_id_and_query_tracks_input()
    {
        using var editor = Editor();
        using var model = Model(editor);
        model.PresetName.Value = "声";
        model.AddPreset();
        var preset = model.SelectedPreset.Value!;
        model.AudioQuery.Value = new AudioQueryModel();
        model.HasAudioQuery.Value = true;
        model.SpeedScale.Value = 1.1;
        Assert.That(model.AudioQuery.Value, Is.Not.Null, "Parameter edits keep hand-edited accents.");
        model.Text.Value = "別の本文";
        Assert.That(model.AudioQuery.Value, Is.Null);
        model.AudioQuery.Value = new AudioQueryModel();
        model.SelectedVoice.Value = model.Voice.Value[0];
        Assert.That(model.AudioQuery.Value, Is.Null);
        model.SelectedPreset.Value = preset with { Settings = preset.Settings with { SpeakerUuid = "missing" } };
        model.ApplyPreset();
        Assert.That(model.SelectedVoice.Value, Is.Null);
        Assert.That(model.SelectedStyle.Value, Is.Null);
        Assert.That(model.PresetMessage.Value, Does.Contain("見つかりません"));
        model.SelectedPreset.Value = preset with { Settings = preset.Settings with { EngineId = "another-engine" } };
        model.ApplyPreset();
        Assert.That(model.SelectedVoice.Value, Is.Null);
        model.SelectedPreset.Value = preset;
        model.ApplyPreset();
        Assert.That(model.SelectedStyle.Value!.Id, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public void Generation_round_trips_independently_of_preset_updates_and_retains_the_final_query()
    {
        using var editor = Editor();
        using var model = Model(editor);
        model.PresetName.Value = "生成したときの声";
        model.AddPreset();
        var preset = model.SelectedPreset.Value!;
        var generation = new VoiceGeneration
        {
            Text = model.Text.Value, Settings = preset.Settings, PresetId = preset.Id, PresetName = preset.Name,
            AudioQueryJson = JsonSerializer.Serialize(new AudioQueryModel
            {
                AccentPhrases = [new() { Accent = 1, Moras = [new() { Text = "ア", Vowel = "a", VowelLength = 0.2, Pitch = 5.5 }] }]
            })
        };
        var controller = new TtsController { Text = { Value = generation.Text }, Generation = { Value = generation } };
        var saved = CoreSerializer.SerializeToJsonObject(controller);
        var restored = (TtsController)CoreSerializer.DeserializeFromJsonObject(saved, typeof(TtsController));
        Assert.That(restored.Generation.Value, Is.EqualTo(generation));
        model.SpeedScale.Value = 1.6;
        model.UpdatePreset();
        model.DeletePreset();
        Assert.That(restored.Generation.Value!.Settings.SpeedScale, Is.EqualTo(1.3));
        var query = JsonSerializer.Deserialize<AudioQueryModel>(restored.Generation.Value.AudioQueryJson)!;
        Assert.That(query.AccentPhrases[0].Moras[0].Pitch, Is.EqualTo(5.5));
        Assert.That(restored.Generation.Value.PresetName, Is.EqualTo("生成したときの声"));
        var legacy = new TtsController();
        CoreSerializer.PopulateFromJsonObject(legacy, new JsonObject { ["Text"] = "旧セリフ" });
        Assert.That(legacy.Text.Value, Is.EqualTo("旧セリフ"));
        Assert.That(legacy.Generation.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task Tab_state_restores_applied_preset_independently_of_selection_and_global_store()
    {
        using var editor = Editor();
        using var model = Model(editor);
        model.PresetName.Value = "共通の声";
        model.AddPreset();
        var applied = model.SelectedPreset.Value!;
        model.DuplicatePreset(); // Selecting a saved copy does not apply it.
        var json = new JsonObject();
        model.WriteToJson(json);
        Assert.That(json["AppliedPreset"]!.Deserialize<VoicePreset>(), Is.EqualTo(applied));
        Assert.That(json.ContainsKey("PresetScope"), Is.False);
        json["PresetScope"] = 1; // Old tab state must not switch away from the global store.
        VoicePresetStore.Delete(VoicePresetStore.GlobalPath, applied.Id);
        using var restored = Model(editor);
        restored.SelectedVoice.Value = restored.Voice.Value[0];
        restored.SpeedScale.Value = 0.5;
        restored.OnLoaded();
        restored.ReadFromJson(json);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.That(restored.SelectedVoice.Value!.SpeakerUuid, Is.EqualTo("speaker-b"));
        Assert.That(restored.SpeedScale.Value, Is.EqualTo(1.3));
        Assert.That(restored.SelectedPreset.Value!.Id, Is.EqualTo(model.SelectedPreset.Value!.Id));
        var savedAgain = new JsonObject();
        restored.WriteToJson(savedAgain);
        Assert.That(savedAgain["AppliedPreset"]!.Deserialize<VoicePreset>(), Is.EqualTo(applied));

        json.Remove("AppliedPreset");
        using var legacy = Model(editor);
        legacy.OnLoaded();
        legacy.ReadFromJson(json);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        legacy.WriteToJson(savedAgain);
        Assert.That(savedAgain["AppliedPreset"], Is.Null, "Do not infer an applied preset from legacy list selection.");
        Assert.That(legacy.SelectedPreset.Value!.Id, Is.EqualTo(model.SelectedPreset.Value.Id));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Tab_state_waits_for_core_metadata_only_when_migrating_names(bool coreReadyBeforeRestore)
    {
        var previousLoader = TtsLoader.VoiceVoxLoader.Value;
        var loader = new VoiceVoxLoader(Path.Combine(_directory, "voicevox"));
        var voice = new VoiceMetadata
        {
            Name = "復元する話者", SpeakerUuid = "legacy-speaker", Version = "1",
            Styles = [new() { Id = 1, Name = "通常" }, new() { Id = 2, Name = "復元するスタイル" }]
        };
        var settings = new VoiceSettings
        {
            SpeakerUuid = voice.SpeakerUuid, SpeakerName = voice.Name, StyleId = 2,
            StyleName = voice.Styles[1].Name, ModelVersion = voice.Version, SpeedScale = 1.4
        };
        var connection = new VoiceEngineConnection { Name = "HTTP", Url = "http://localhost:50021/", Voices = [voice] };
        VoiceEngineStore.Save(connection);
        TtsLoader.VoiceVoxLoader.Value = loader;
        try
        {
            if (coreReadyBeforeRestore) CompleteCoreInitialization();
            using var editor = Editor();
            using var legacy = new TtsTabViewModel(new(), editor);
            using var core = new TtsTabViewModel(new(), editor);
            using var http = new TtsTabViewModel(new(), editor);
            var legacyState = new JsonObject
            {
                ["Text"] = "旧形式の台本", ["SelectedVoice"] = voice.Name, ["SelectedStyle"] = voice.Styles[1].Name
            };
            legacy.ReadFromJson(legacyState);
            core.ReadFromJson(new JsonObject { ["VoiceSettings"] = JsonSerializer.SerializeToNode(settings) });
            http.ReadFromJson(legacyState);
            http.ReadFromJson(new JsonObject
            {
                ["VoiceSettings"] = JsonSerializer.SerializeToNode(settings with
                {
                    EngineId = connection.Id, EngineName = connection.Name, StyleId = 1, StyleName = voice.Styles[0].Name
                })
            });
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(http.SelectedEngine.Value!.Id, Is.EqualTo(connection.Id));
            Assert.That(http.SelectedStyle.Value!.Id, Is.EqualTo(1), "HTTP state restores without Core metadata.");
            Assert.That(http.SpeedScale.Value, Is.EqualTo(1.4));
            if (!coreReadyBeforeRestore)
            {
                Assert.That(legacy.SelectedVoice.Value, Is.Null);
                Assert.That(core.SelectedVoice.Value, Is.Null);
                var pending = new JsonObject();
                core.WriteToJson(pending);
                Assert.That(pending["VoiceSettings"]!.Deserialize<VoiceSettings>(), Is.EqualTo(settings));
                CompleteCoreInitialization();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            Assert.That(legacy.Text.Value, Is.EqualTo("旧形式の台本"));
            Assert.That(legacy.SelectedVoice.Value?.SpeakerUuid, Is.EqualTo(voice.SpeakerUuid));
            Assert.That(legacy.SelectedStyle.Value?.Id, Is.EqualTo(2), "Restore the saved style, not the first style.");
            Assert.That(core.SelectedVoice.Value?.SpeakerUuid, Is.EqualTo(voice.SpeakerUuid));
            Assert.That(core.SelectedStyle.Value?.Id, Is.EqualTo(2));
            Assert.That(core.SpeedScale.Value, Is.EqualTo(1.4));
            Assert.That(http.SelectedEngine.Value!.Id, Is.EqualTo(connection.Id));
            Assert.That(http.SelectedStyle.Value!.Id, Is.EqualTo(1), "Core initialization must not replace HTTP settings.");

            if (coreReadyBeforeRestore) VoiceEngineStore.Delete(connection.Id);
            else VoiceEngineStore.Save(connection with { Voices = [] });
            Assert.That(http.SelectedStyle.Value, Is.Null);
            http.SelectedPreset.Value = new() { Name = "Core", Settings = settings };
            http.ApplyPreset();
            Assert.That(http.SelectedEngine.Value!.Id, Is.EqualTo(VoiceSettings.CoreEngineId));
            Assert.That(http.SelectedVoice.Value?.SpeakerUuid, Is.EqualTo(voice.SpeakerUuid));
            Assert.That(http.SelectedStyle.Value?.Id, Is.EqualTo(2));
            var switched = new JsonObject();
            http.WriteToJson(switched);
            Assert.That(switched["VoiceSettings"]!.Deserialize<VoiceSettings>(), Is.EqualTo(settings));
        }
        finally
        {
            loader.InitializationTcs.TrySetResult(false);
            TtsLoader.VoiceVoxLoader.Value = previousLoader;
        }

        void CompleteCoreInitialization()
        {
            // Publish metadata through the real loader notification without loading native synthesis libraries.
            loader.VoiceSets.Add(new VoiceSet(null!, [voice]));
            typeof(VoiceVoxLoader).GetProperty(nameof(VoiceVoxLoader.IsLoaded))!.SetValue(loader, true);
            loader.InitializationTcs.SetResult(true);
        }
    }

    [AvaloniaTest]
    public async Task Preset_menu_opens_name_input_and_exposes_management_and_details()
    {
        using var editor = Editor();
        using var model = Model(editor);
        var view = new TtsTabView { DataContext = model };
        var window = new Window { Width = 320, Height = 600, Content = view };
        try
        {
            window.Show();
            var button = view.FindControl<Button>("PresetMenuButton")!;
            var menu = (FAMenuFlyout)button.Flyout!;
            menu.ShowAt(button);
            await Settle();
            var items = menu.Items.OfType<FAMenuFlyoutItem>().ToArray();
            Assert.That(items.Single(x => x.Text == "削除").IsEnabled, Is.False);
            Capture(menu, "preset-menu");
            menu.Hide();
            items.Single(x => x.Text == "現在の設定を保存…").RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            await Settle();
            var inputFlyout = (Flyout)FlyoutBase.GetAttachedFlyout(button)!;
            var input = ((StackPanel)inputFlyout.Content!).Children.OfType<TextBox>().Single();
            input.Text = "会話の声";
            Capture(inputFlyout, "preset-name");
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await Settle();
            Assert.That(inputFlyout.IsOpen, Is.False);
            Assert.That(model.Presets.Value.Single().Name, Is.EqualTo("会話の声"));

            menu.ShowAt(button);
            await Settle();
            Assert.That(items.Single(x => x.Text == "名前を変更…").IsEnabled, Is.True);
            Assert.That(items.Single(x => x.Text == "複製").Command, Is.Not.Null);
            model.SpeedScale.Value = 1.2;
            items.Single(x => x.Text == "現在の設定で更新").Command!.Execute(null);
            Assert.That(model.SelectedPreset.Value!.Settings.SpeedScale, Is.EqualTo(1.2));
            menu.Hide();
            items.Single(x => x.Text == "保存値との差分…").RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            await Settle();
            var detailsFlyout = (Flyout)FlyoutBase.GetAttachedFlyout(button)!;
            Assert.That(model.SelectedPreset.Value?.Name, Is.EqualTo("会話の声"));
            Assert.That(model.PresetDetails.Value, Is.Not.Empty);
            Assert.That(((StackPanel)detailsFlyout.Content!).GetVisualDescendants().OfType<TextBlock>()
                .Any(x => x.Text == model.PresetDetails.Value), Is.True);
            Capture(detailsFlyout, "preset-details");
            detailsFlyout.Hide();
        }
        finally { window.Close(); }

        static void Capture(PopupFlyoutBase flyout, string name)
        {
            if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is not { } directory) return;
            Directory.CreateDirectory(directory);
            using var frame = TopLevel.GetTopLevel(flyout.Popup.Child)!.CaptureRenderedFrame()!;
            frame.Save(Path.Combine(directory, name + ".png"), new PngBitmapEncoderOptions());
        }
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(460, true)]
    public async Task Editor_keeps_actions_visible_and_tuning_sliders_inside_their_rows(int width, bool light)
    {
        using var editor = Editor();
        using var model = Model(editor);
        model.PresetName.Value = "いつものナレーター";
        model.AddPreset();
        model.SpeedScale.Value = 1.1;
        var view = new TtsTabView { DataContext = model };
        var window = new Window { Width = width, Height = 600, Content = view,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        try
        {
            window.Show();
            await Settle();
            var text = view.FindControl<TextBox>("SpeechTextBox")!;
            var preset = view.FindControl<ComboBox>("PresetSelector")!;
            Assert.That(text.TranslatePoint(default, view)!.Value.Y, Is.LessThan(preset.TranslatePoint(default, view)!.Value.Y));
            var apply = view.FindControl<Button>("ApplyPresetButton")!;
            Assert.That(apply.Bounds.Height, Is.EqualTo(32), "The button is as high as the box beside it and the fields.");
            Assert.That(preset.Bounds.Height, Is.EqualTo(apply.Bounds.Height));
            apply.Command!.Execute(null);
            await Settle();
            Assert.That(model.SpeedScale.Value, Is.EqualTo(1.3));
            var add = view.FindControl<Button>("AddSpeechButton")!;
            var preview = view.FindControl<Button>("PreviewButton")!;
            double footerY = add.TranslatePoint(default, window)!.Value.Y;
            Assert.That(footerY, Is.InRange(540, 580));
            Assert.That(add.IsEffectivelyVisible, Is.True);
            Capture("editor");

            var voiceEditor = view.FindControl<VoiceEditorView>("VoiceEditor")!;
            var tuning = voiceEditor.FindControl<Expander>("TuningExpander")!;
            tuning.IsExpanded = true;
            await Settle();
            tuning.BringIntoView();
            await Settle();
            Capture("tuning");
            var numbers = tuning.GetVisualDescendants().OfType<NumberField>().Where(x => x.IsEffectivelyVisible).ToArray();
            Assert.That(numbers.Select(AutomationProperties.GetName),
                Is.EqualTo(new[] { "話速", "音高", "抑揚", "音量", "前無音（秒）", "後無音（秒）" }));
            foreach (var number in numbers)
            {
                double left = number.TranslatePoint(default, view)!.Value.X;
                Assert.That(left, Is.GreaterThanOrEqualTo(8));
                Assert.That(left + number.Bounds.Width, Is.LessThanOrEqualTo(view.Bounds.Width - 8).Within(0.5));
            }

            var unset = new NumberField { NumberFormat = "0.00" };
            Assert.That(unset.Text, Is.EqualTo("0.00"), "A number that is zero from the start has its format as well.");

            var renamed = new NumberField { Header = "抑揚" };
            renamed.Header = "感情";
            Assert.That(AutomationProperties.GetName(renamed), Is.EqualTo("感情"), "Another engine has another name for it.");
            AutomationProperties.SetName(renamed, "感情の強さ");
            renamed.Header = "抑揚";
            Assert.That(AutomationProperties.GetName(renamed), Is.EqualTo("感情の強さ"), "A name of its own stays.");

            // Expanding and scrolling the accent editor must not move the main actions.
            model.AudioQuery.Value = new AudioQueryModel();
            model.HasAudioQuery.Value = true;
            voiceEditor.FindControl<Expander>("AccentExpander")!.IsExpanded = true;
            await Settle();
            view.FindControl<ScrollViewer>("EditorScroll")!.Offset = new Vector(0, 10000);
            await Settle();
            Assert.That(view.FindControl<ScrollViewer>("EditorScroll")!.Offset.Y, Is.GreaterThan(0));
            Assert.That(add.TranslatePoint(default, window)!.Value.Y, Is.EqualTo(footerY));

            model.IsGenerating.Value = true;
            await Settle();
            Assert.That(preview.IsEffectivelyEnabled, Is.False);
            Assert.That(add.IsEffectivelyEnabled, Is.False);
            model.IsGenerating.Value = false;
            await Settle();
            Assert.That(add.IsEffectivelyEnabled, Is.True);

            void Capture(string name)
            {
                if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is not { } directory) return;
                Directory.CreateDirectory(directory);
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(directory, $"{name}-{width}-{(light ? "light" : "dark")}.png"), new PngBitmapEncoderOptions());
            }
        }
        finally { window.Close(); }
    }

    private static async Task Settle()
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(250);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
    }
}
