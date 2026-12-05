using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Editor.Observers;
using Beutl.Editor.Services;
using Beutl.Extensions.PsdTachie.Graphics;
using Beutl.Extensions.PsdTachie.Psd;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Operators;
using Beutl.Extensions.Voice.Services;
using Beutl.Extensions.Voice.ViewModels;
using Beutl.Extensions.Voice.Views;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;

namespace Beutl.Extensions.Voice.Tests;

public partial class PsdLipSyncTests
{
    private static VoicePreset GenerationPreset() => new()
    {
        Name = "読み上げの声", Settings = new()
        {
            SpeakerUuid = "speaker", SpeakerName = "話者", StyleId = 1, StyleName = "通常", ModelVersion = "1"
        }
    };

    private static void ConfigureSpeech(TtsTabViewModel model, VoicePreset preset)
    {
        var voice = new VoiceMetadata
        {
            Name = preset.Settings.SpeakerName, SpeakerUuid = preset.Settings.SpeakerUuid, Version = "1",
            Styles = [new VoiceStyle { Id = 1, Name = "通常" }]
        };
        model.Voice.Value = [voice];
        model.SelectedVoice.Value = voice;
        model.Text.Value = "こんにちは。";
        model.IsEnabled.Value = true;
        model.IsVoiceVoxInstalled.Value = true;
    }

    private Task<VoiceSynthesisResult> Synthesize(string text, VoiceSettings settings)
    {
        var query = new AudioQueryModel();
        settings.ApplyTo(query);
        return Task.FromResult(new VoiceSynthesisResult(File.ReadAllBytes(Wave().Uri.LocalPath), query,
            JsonSerializer.Serialize(query), settings));
    }

    private static void ConfigureScript(ScriptImportViewModel model, VoicePreset preset)
    {
        model.RawText.Value = "案内役: こんにちは。\nゲスト: よろしくお願いします。\n案内役: 始めましょう。";
        model.ImportText();
        foreach (var speaker in model.Speakers) speaker.SelectedPreset.Value = preset;
        model.StartSeconds.Value = 1;
        model.GapSeconds.Value = 0.5;
        model.IsVoiceVoxInstalled.Value = true;
    }

    [AvaloniaTest]
    public async Task Speech_generation_links_each_new_clip_and_undo_restores_the_character_inputs()
    {
        using var editor = Editor();
        var target = Character(editor.Scene);
        target.LipSyncOffset.Value = At(0.35);
        var template = SavedTemplate(target, "会話の立ち絵");
        using var model = new TtsTabViewModel(new(), editor, (text, settings, _) => Synthesize(text, settings), () => [template]);
        ConfigureSpeech(model, GenerationPreset());
        model.LipSync.SelectedId = template.Id;
        var state = new JsonObject();
        model.WriteToJson(state);
        Assert.That(state["LipSyncTemplateId"]!.GetValue<string>(), Is.EqualTo(template.Id.ToString()));
        using var restored = new TtsTabViewModel(new(), editor, (text, settings, _) => Synthesize(text, settings), () => [template]);
        restored.Voice.Value = model.Voice.Value;
        restored.ReadFromJson(state);
        await Settle();
        Assert.That(restored.LipSync.SelectedId, Is.EqualTo(template.Id));
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        editor.Time.Value = At(1);
        await restored.Generate();
        editor.Time.Value = At(3.5);
        await restored.Generate();
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>().Count(), Is.EqualTo(2), restored.Message.Value);
        // The template's PSD is already on the timeline, so speech links that character instead of adding another.
        Assert.That(PsdLipSync.Targets(editor.Scene).Single(), Is.SameAs(target));
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>().All(x => x.LipSyncGroupId.Value == PsdLipSync.GroupOf(target)), Is.True);
        using (var render = new RenderProbe(editor.Scene))
        {
            render.Mouth(1.5, true);
            render.Mouth(3.25, false);
            render.Mouth(4, true);
        }
        Assert.That(editor.History.UndoCount, Is.EqualTo(2));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(PsdLipSync.GroupOf(target), Is.Not.EqualTo(Guid.Empty));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>(), Is.Empty);
        Assert.That(target.LipSyncAudio.Expression, Is.Null);
        Assert.That(target.LipSyncOffset.Expression, Is.Null);
        Assert.That(target.LipSyncOffset.Value, Is.EqualTo(At(0.35)));
        Assert.That(editor.History.Redo(), Is.True);
        Assert.That(editor.History.Redo(), Is.True);
        target.FindHierarchicalParent<Element>()!.IsLocked.Value = true;
        editor.Time.Value = At(6);
        await restored.Generate();
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>().Count(), Is.EqualTo(3),
            "An existing link can accept another voice without editing the locked character. " + restored.Message.Value);

        // A character an older version chose from the timeline is not brought back as a choice.
        state.Remove("LipSyncTemplateId");
        state["LipSyncTargetId"] = target.Id.Value.ToString();
        restored.ReadFromJson(state);
        Assert.That(restored.LipSync.SelectedId, Is.Null);
        Assert.That(restored.LipSync.Choices.Value.Select(x => x.Id), Does.Not.Contain(target.Id.Value));
    }

    [AvaloniaTest]
    public async Task Speech_generation_can_add_a_new_character_from_the_template()
    {
        using var editor = Editor();
        var existing = Character(editor.Scene);
        var existingElement = existing.FindHierarchicalParent<Element>()!;
        var template = SavedTemplate(existing, "会話の立ち絵");
        using var model = new TtsTabViewModel(new(), editor, (text, settings, _) => Synthesize(text, settings), () => [template]);
        ConfigureSpeech(model, GenerationPreset());
        model.LipSync.SelectedId = template.Id;
        Assert.That(model.LipSync.CanChooseCharacterMode.Value, Is.True);
        Assert.That(model.LipSync.CreateNewCharacter, Is.False, "The scene's character is used by default.");
        model.LipSync.CreateNewCharacter = true;
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        editor.Time.Value = At(2);
        await model.Generate();
        var targets = PsdLipSync.Targets(editor.Scene).ToArray();
        Assert.That(targets, Has.Length.EqualTo(2), model.Message.Value);
        Assert.That(targets, Does.Contain(existing));
        var added = (PsdTachieDrawable)targets.Single(x => x != existing);
        var speech = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        Assert.That(added.Source.Value!.Uri.LocalPath, Is.EqualTo(existing.Source.Value!.Uri.LocalPath));
        Assert.That(speech.LipSyncGroupId.Value,
            Is.EqualTo(PsdLipSync.GroupOf(added)).And.Not.EqualTo(Guid.Empty));
        Assert.That(model.LipSync.CreateNewCharacter, Is.False, "Creating happens once; the next Add reuses the character.");
        Assert.That(existing.LipSyncAudio.Expression, Is.Null);
        Assert.That(added.FindHierarchicalParent<Element>()!.Range,
            Is.EqualTo(speech.FindHierarchicalParent<Element>()!.Range));
        Assert.That(existingElement.Start.Value, Is.EqualTo(At(0)));
        Assert.That(existingElement.Range.End, Is.EqualTo(At(10)), "The existing character keeps its range.");
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(PsdLipSync.Targets(editor.Scene).Single(), Is.SameAs(existing));
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Speech_tab_saves_whether_to_create_a_new_character()
    {
        using var editor = Editor();
        var template = SavedTemplate(Character(editor.Scene), "会話の立ち絵");
        using var model = new TtsTabViewModel(new(), editor, (text, settings, _) => Synthesize(text, settings), () => [template]);
        ConfigureSpeech(model, GenerationPreset());
        model.LipSync.SelectedId = template.Id;
        model.LipSync.CreateNewCharacter = true;
        var state = new JsonObject();
        model.WriteToJson(state);
        Assert.That(state["LipSyncCreateNew"]!.GetValue<bool>(), Is.True);
        using var restored = new TtsTabViewModel(new(), editor, (text, settings, _) => Synthesize(text, settings), () => [template]);
        restored.Voice.Value = model.Voice.Value;
        restored.ReadFromJson(state);
        await Settle();
        Assert.That(restored.LipSync.SelectedId, Is.EqualTo(template.Id));
        Assert.That(restored.LipSync.CreateNewCharacter, Is.True);
    }

    [AvaloniaTest]
    public async Task Speech_generation_skips_a_saved_character_that_cannot_be_restored()
    {
        using var editor = Editor();
        using var model = new TtsTabViewModel(new(), editor, (text, settings, _) => Synthesize(text, settings));
        ConfigureSpeech(model, GenerationPreset());
        model.LipSync.Preset = new("missing.psd", "{}");
        Assert.That(model.LipSync.CapturePreset(), Is.Not.Null, "The saved choice stays visible for editing.");
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        editor.Time.Value = At(1);
        await model.Generate();
        Assert.That(PsdLipSync.Targets(editor.Scene), Is.Empty);
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>().Single().LipSyncGroupId.Value,
            Is.EqualTo(Guid.Empty));
        Assert.That(model.Message.Value, Does.Contain("音声のみ"), model.Message.Value);
    }

    [AvaloniaTest]
    public async Task Regeneration_extends_a_generated_character_and_the_scene_duration()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        editor.Configuration.EditorConfig.AutoAdjustSceneDuration.Value = true;
        var target = Character(editor.Scene);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.SelectedStyle.Value = tab.SelectedVoice.Value.Styles.First();
        tab.Text.Value = "最初のセリフ。";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        var speech = controller.FindHierarchicalParent<Element>()!;
        var character = target.FindHierarchicalParent<Element>()!;
        PsdLipSync.Connect(controller, target, extendToSpeech: true);
        speech.Length.Value = At(0.05);
        character.Length.Value = At(0.05);
        editor.Scene.Duration.Value = At(0.05);
        using var model = TtsControllerTests.CreateModel(editor, controller);
        controller.Text.Value = "更新したセリフ。";

        await model.Regenerate();

        Assert.That(speech.Length.Value, Is.EqualTo(At(0.2)), model.Message.Value);
        Assert.That(character.Length.Value, Is.EqualTo(At(0.2)));
        Assert.That(editor.Scene.Duration.Value, Is.EqualTo(At(0.2)));
    }

    [AvaloniaTest]
    public async Task A_template_adds_its_character_when_the_scene_has_none()
    {
        using var source = Editor();
        var original = Character(source.Scene);
        original.OpenThreshold.Value = -18;
        // Saved from the timeline, the template is the whole element.
        var template = SavedTemplate(original.FindHierarchicalParent<Element>()!, "会話の立ち絵");
        using var editor = new TestEditor(Path.Combine(_directory, "other-scene.bescene"));
        editor.Scene.FrameSize.Value = source.Scene.FrameSize.Value;
        using var model = new TtsTabViewModel(new(), editor, (text, settings, _) => Synthesize(text, settings), () => [template]);
        ConfigureSpeech(model, GenerationPreset());
        model.LipSync.SelectedId = template.Id;
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        editor.Time.Value = At(2);
        await model.Generate();
        var target = (PsdTachieDrawable)PsdLipSync.Targets(editor.Scene).Single();
        var speech = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        Assert.That(target.Id.Value, Is.Not.EqualTo(original.Id.Value), model.Message.Value);
        Assert.That(target.Source.Value!.Uri.LocalPath, Is.EqualTo(original.Source.Value!.Uri.LocalPath));
        Assert.That(target.OpenThreshold.Value, Is.EqualTo(-18));
        Assert.That(speech.LipSyncGroupId.Value, Is.EqualTo(PsdLipSync.GroupOf(target)).And.Not.EqualTo(Guid.Empty));
        Assert.That(target.FindHierarchicalParent<Element>()!.Range, Is.EqualTo(speech.FindHierarchicalParent<Element>()!.Range));
        Assert.That(editor.History.UndoCount, Is.EqualTo(1));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(editor.Scene.Children, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Script_generation_uses_preset_characters_and_links_the_batch_in_one_undo()
    {
        using var editor = Editor();
        var first = Character(editor.Scene);
        var second = Character(editor.Scene, 3);
        string otherPath = Path.Combine(_directory, "guest.psd");
        File.Copy(second.Source.Value!.Uri.LocalPath, otherPath);
        second.Source.Value = new TachieFileSource(new Uri(otherPath));
        var preset = GenerationPreset() with { LipSync = PsdLipSyncPresets.Capture(first) };
        var guest = GenerationPreset() with { Name = "ゲスト", LipSync = PsdLipSyncPresets.Capture(second) };
        VoicePresetStore.Save(VoicePresetStore.GlobalPath, preset);
        VoicePresetStore.Save(VoicePresetStore.GlobalPath, guest);
        using var model = new ScriptImportViewModel(editor, Synthesize);
        ConfigureScript(model, preset);
        model.Speakers[1].SelectedPreset.Value = guest;
        var state = new JsonObject();
        model.WriteToJson(state);
        var secondElement = second.FindHierarchicalParent<Element>()!;
        editor.Scene.RemoveChild(secondElement);
        using var restored = new ScriptImportViewModel(editor, Synthesize);
        restored.ReadFromJson(state);
        restored.ImportText();
        Assert.That(restored.Speakers.Select(x => x.SelectedPreset.Value), Is.EqualTo(new[] { preset, guest }));
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        await restored.Generate();
        var controllers = editor.Scene.EnumerateAllChildren<TtsController>().ToArray();
        Assert.That(controllers, Has.Length.EqualTo(3), restored.Message.Value);
        var added = PsdLipSync.Targets(editor.Scene).Single(x => x != first);
        Assert.That(added.Id.Value, Is.Not.EqualTo(second.Id.Value));
        Assert.That(first.FindHierarchicalParent<Element>()!.Length.Value, Is.EqualTo(At(10)));
        Assert.That(added.TimeRange.Value.Start, Is.EqualTo(At(1)));
        Assert.That(added.TimeRange.Value.End, Is.EqualTo(At(8)));
        Assert.That(controllers.Select(x => x.FindHierarchicalParent<Element>()!.ZIndex.Value), Is.EqualTo(new[] { 1, 3, 1 }));
        Assert.That(controllers.Select(x => x.LipSyncGroupId.Value),
            Is.EqualTo(new[] { PsdLipSync.GroupOf(first), PsdLipSync.GroupOf(added), PsdLipSync.GroupOf(first) }));
        Assert.That(PsdLipSync.GroupOf(first), Is.Not.EqualTo(PsdLipSync.GroupOf(added)).And.Not.EqualTo(Guid.Empty));
        Assert.That(editor.History.UndoCount, Is.EqualTo(1));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(editor.Scene.Children, Has.Count.EqualTo(1));
        Assert.That(first.LipSyncAudio.Expression, Is.Null);
        Assert.That(second.LipSyncAudio.Expression, Is.Null);
        Assert.That(editor.History.Redo(), Is.True);
        PsdLipSync.TryGetProperties(added, out var guestAudio, out _);
        Assert.That(first.LipSyncAudio.Evaluate(new EvaluationContext(At(1.5))), Is.Not.Null);
        Assert.That(guestAudio.Evaluate(new EvaluationContext(At(1.5))), Is.Null);
        Assert.That(guestAudio.Evaluate(new EvaluationContext(At(4))), Is.Not.Null);
        var voiceOnly = GenerationPreset();
        VoicePresetStore.Save(VoicePresetStore.GlobalPath, voiceOnly);
        restored.RefreshPresets();
        restored.Speakers[1].SelectedPreset.Value = voiceOnly;
        restored.WriteToJson(state);
        restored.ReadFromJson(state);
        Assert.That(restored.Speakers[1].SelectedPreset.Value!.LipSync, Is.Null, "Voice-only presets remain available.");
    }

    [AvaloniaTest]
    public async Task Speech_generation_rechecks_a_character_locked_during_synthesis_and_can_retry()
    {
        using var editor = Editor();
        var target = Character(editor.Scene);
        var element = target.FindHierarchicalParent<Element>()!;
        var template = SavedTemplate(target, "会話の立ち絵");
        bool lockTarget = true;
        using var model = new TtsTabViewModel(new(), editor, (text, settings, _) =>
        {
            if (lockTarget) element.IsLocked.Value = true;
            return Synthesize(text, settings);
        }, () => [template]);
        ConfigureSpeech(model, GenerationPreset());
        model.LipSync.SelectedId = template.Id;
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        await model.Generate();
        Assert.That(model.Message.Value, Does.Contain("ロック"));
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>(), Is.Empty);
        Assert.That(target.LipSyncAudio.Expression, Is.Null);
        Assert.That(Directory.GetFiles(Path.Combine(_directory, "resources", "tts")), Is.Empty);
        Assert.That(model.LipSync.SelectedId, Is.EqualTo(template.Id));
        Assert.That(editor.History.UndoCount, Is.EqualTo(1), "The user's lock remains, but failed placement does not.");
        lockTarget = false;
        element.IsLocked.Value = false;
        await model.Generate();
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>().Single().LipSyncGroupId.Value,
            Is.EqualTo(PsdLipSync.GroupOf(target)).And.Not.EqualTo(Guid.Empty));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Failed_batch_placement_rolls_back_audio_and_preceding_character_links(bool overlap)
    {
        using var editor = Editor();
        var first = Character(editor.Scene);
        var second = Character(editor.Scene, 3);
        string otherPath = Path.Combine(_directory, "guest.psd");
        File.Copy(second.Source.Value!.Uri.LocalPath, otherPath);
        second.Source.Value = new TachieFileSource(new Uri(otherPath));
        var secondElement = second.FindHierarchicalParent<Element>()!;
        var obstacle = new Element { Start = { Value = At(3.5) }, Length = { Value = At(1) }, ZIndex = { Value = 1 } };
        int calls = 0;
        var preset = GenerationPreset() with { LipSync = PsdLipSyncPresets.Capture(first) };
        var guest = GenerationPreset() with { LipSync = overlap ? null : PsdLipSyncPresets.Capture(second) };
        editor.Scene.RemoveChild(first.FindHierarchicalParent<Element>()!);
        VoicePresetStore.Save(VoicePresetStore.GlobalPath, preset);
        using var model = new ScriptImportViewModel(editor, (text, settings) =>
        {
            if (++calls == 2)
            {
                if (overlap) editor.Scene.AddChild(obstacle, ElementOverlapHandling.Auto, true);
                else secondElement.IsLocked.Value = true;
            }
            return Synthesize(text, settings);
        });
        ConfigureScript(model, preset);
        model.Speakers[1].SelectedPreset.Value = guest;
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        await model.Generate();
        Assert.That(model.Message.Value, Does.Contain("配置できません"));
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>(), Is.Empty);
        Assert.That(first.LipSyncAudio.Expression, Is.Null);
        Assert.That(first.LipSyncOffset.Expression, Is.Null);
        Assert.That(second.LipSyncAudio.Expression, Is.Null);
        Assert.That(Directory.GetFiles(Path.Combine(_directory, "resources", "tts")), Is.Empty);
        Assert.That(PsdLipSync.Targets(editor.Scene).Single(), Is.SameAs(second));
        if (overlap) editor.Scene.RemoveChild(obstacle);
        else secondElement.IsLocked.Value = false;
        await model.Generate();
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>().Count(), Is.EqualTo(3), model.Message.Value);
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(460, true)]
    public async Task Generation_views_select_templates_and_keep_actions_visible(int width, bool light)
    {
        using var editor = Editor();
        var first = Character(editor.Scene);
        var second = Character(editor.Scene);
        second.FindHierarchicalParent<Element>()!.Start.Value = At(10);
        var preset = GenerationPreset() with { LipSync = PsdLipSyncPresets.Capture(first) };
        VoicePresetStore.Save(VoicePresetStore.GlobalPath, preset);
        var templates = new List<ObjectTemplateItem>();
        using var model = new TtsTabViewModel(new(), editor, (text, settings, _) => Synthesize(text, settings), () => templates);
        ConfigureSpeech(model, preset);
        ConfigureScript(model.Script, preset);
        var view = new TtsTabView { DataContext = model };
        var window = new Window { Width = width, Height = 600, Content = view,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        try
        {
            window.Show();
            await Settle();
            var picker = view.FindControl<LipSyncSelectionView>("GenerationLipSync")!;
            var combo = picker.FindControl<ComboBox>("LipSyncTemplateSelector")!;
            picker.BringIntoView();
            await Settle();
            Capture("reading-collapsed", picker, view.FindControl<Button>("AddSpeechButton")!);
            picker.FindControl<Expander>("LipSyncExpander")!.IsExpanded = true;
            await Settle();
            combo.BringIntoView();
            await Settle();
            // Templates saved after opening the tab appear on the next dropdown open; characters on the timeline never do.
            var drawable = SavedTemplate(first, "霊夢");
            var element = SavedTemplate(second.FindHierarchicalParent<Element>()!, "魔理沙");
            var pair = new Element();
            pair.AddObject(new PsdTachieDrawable { Source = { Value = new TachieFileSource(first.Source.Value!.Uri) } });
            pair.AddObject(new PsdTachieDrawable { Source = { Value = new TachieFileSource(first.Source.Value!.Uri) } });
            var shape = new Element();
            shape.AddObject(new Beutl.Graphics.Shapes.RectShape());
            templates.AddRange([drawable, element, SavedTemplate(pair, "二人の立ち絵"),
                SavedTemplate(new PsdTachieDrawable(), "PSD未指定"), SavedTemplate(shape, "図形")]);
            combo.IsDropDownOpen = true;
            await Settle();
            Assert.That(model.LipSync.Choices.Value.Select(x => x.Name), Is.EqualTo(new[] { "連携しない", "霊夢", "魔理沙" }),
                "Only templates holding one PSD character with its file are offered.");
            combo.SelectedItem = model.LipSync.Choices.Value.Single(x => x.Id == drawable.Id);
            combo.IsDropDownOpen = false;
            await Settle();
            Assert.That(model.LipSync.SelectedId, Is.EqualTo(drawable.Id));
            var mode = picker.FindControl<ComboBox>("CharacterModeSelector")!;
            Assert.That(mode.IsVisible, Is.True);
            Assert.That(mode.ItemCount, Is.EqualTo(2));
            Assert.That(mode.SelectedItem, Is.SameAs(LipSyncCharacterModes.Existing));
            mode.SelectedItem = LipSyncCharacterModes.New;
            await Settle();
            Assert.That(model.LipSync.CreateNewCharacter, Is.True);
            Assert.That(model.LipSync.CapturePreset()!.PsdPath, Is.EqualTo(first.Source.Value!.Uri.LocalPath));
            Capture("reading-template", picker, view.FindControl<Button>("AddSpeechButton")!);
            model.SelectedPreset.Value = preset;
            model.ApplyPreset();
            combo.IsDropDownOpen = true;
            await Settle();
            Assert.That(((LipSyncChoice)combo.SelectedItem!).Preset, Is.EqualTo(preset.LipSync));
            combo.IsDropDownOpen = false;
            await Settle();
            Capture("reading", picker, view.FindControl<Button>("AddSpeechButton")!);
            model.LipSync.Preset = null;
            var menuButton = view.FindControl<Button>("PresetMenuButton")!;
            menuButton.BringIntoView();
            await Settle();
            ((FAMenuFlyout)menuButton.Flyout!).Items.OfType<FAMenuFlyoutItem>()
                .Single(x => x.Text == "保存値との差分…").RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            await Settle();
            var details = (Flyout)FlyoutBase.GetAttachedFlyout(menuButton)!;
            Assert.That(((StackPanel)details.Content!).GetVisualDescendants().OfType<TextBlock>()
                .Any(x => x.Text == model.PresetDetails.Value && x.Text.Contains("→ 連携しない")), Is.True);
            Capture("preset-details", menuButton, view.FindControl<Button>("AddSpeechButton")!, TopLevel.GetTopLevel(details.Popup.Child));
            details.Hide();
            model.ApplyPreset();
            model.SelectedPage.Value = 1;
            await Settle();
            var script = view.FindControl<ScriptImportView>("ScriptPage")!;
            script.FindControl<Expander>("InputSection")!.IsExpanded = false;
            await Settle();
            Assert.That(script.GetVisualDescendants().OfType<LipSyncSelectionView>(), Is.Empty);
            var pickers = script.GetVisualDescendants().OfType<ComboBox>().ToArray();
            Assert.That(pickers, Has.Length.EqualTo(2));
            foreach (var speaker in model.Script.Speakers) speaker.SelectedPreset.Value = null;
            foreach (var pickerControl in pickers) pickerControl.SelectedItem = preset;
            pickers[1].BringIntoView();
            await Settle();
            Assert.That(model.Script.Speakers.All(x => x.SelectedPreset.Value!.LipSync == preset.LipSync), Is.True);
            Capture("script", pickers[1], script.FindControl<Button>("GenerateScriptButton")!);
            model.SelectedPage.Value = 0;
            await Settle();
            Assert.That(model.LipSync.Preset, Is.EqualTo(preset.LipSync));

            void Capture(string page, Control selector, Button generate, TopLevel? surface = null)
            {
                var origin = selector.TranslatePoint(default, window)!.Value;
                Assert.That(origin.X, Is.GreaterThanOrEqualTo(0));
                Assert.That(origin.X + selector.Bounds.Width, Is.LessThanOrEqualTo(width));
                Assert.That(generate.TranslatePoint(default, window)!.Value.Y + generate.Bounds.Height,
                    Is.LessThanOrEqualTo(window.ClientSize.Height));
                if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is not { } directory) return;
                Directory.CreateDirectory(directory);
                using var frame = (surface ?? window).CaptureRenderedFrame()!;
                frame.Save(Path.Combine(directory, $"generation-lipsync-{page}-{width}.png"), new PngBitmapEncoderOptions());
            }
        }
        finally { window.Close(); }
    }
}
