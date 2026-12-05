using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Editor.Observers;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Extensions.PsdTachie.Graphics;
using Beutl.Extensions.PsdTachie.Psd;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Operators;
using Beutl.Extensions.Voice.Services;
using Beutl.Extensions.Voice.ViewModels;
using Beutl.Extensions.Voice.Views;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Extensions.Voice.Tests;

public partial class PsdLipSyncTests
{
    private string _directory = null!;
    private string? _previousHome;
    private static MediaTime At(double seconds) => MediaTime.FromSeconds(seconds);

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "voice-lipsync-" + Guid.NewGuid());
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

    private TestEditor Editor()
    {
        var editor = new TestEditor(Path.Combine(_directory, "scene.bescene"));
        editor.Scene.FrameSize.Value = new Beutl.Media.PixelSize(320, 240);
        return editor;
    }

    private (Element Element, SourceSound Sound, TtsController Controller) Speech(Scene scene, double start, int layer = 1)
    {
        var element = new Element { Start = { Value = At(start) }, Length = { Value = At(2) }, ZIndex = { Value = layer } };
        var sound = new SourceSound { Source = { Value = Wave() } };
        var controller = new TtsController { Text = { Value = "口パクのテスト" } };
        element.AddObject(sound);
        element.AddObject(controller);
        scene.AddChild(element, ElementOverlapHandling.Allow, true);
        return (element, sound, controller);
    }

    private static PsdTachieDrawable Character(Scene scene, int layer = 0)
    {
        // Fixture from b-editor/Beutl.Extensions.PsdTachie at 8648bf6; see TestData/PsdTachie.LICENSE.
        var target = new PsdTachieDrawable
        {
            Source = { Value = new TachieFileSource(new Uri(Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "tachie_rle.psd"))) },
            MouthClosed = { Value = "口/*閉じ" }, MouthHalfOpen = { Value = "口/*半開き" }, MouthOpen = { Value = "口/*開き" },
            EyeOpen = { Value = "目/*開き" }, BlinkInterval = { Value = 20f },
            Layers = { Value = "-非表示" }
        };
        var element = new Element { Name = { Value = "会話の立ち絵" }, Length = { Value = At(10) }, ZIndex = { Value = layer } };
        element.AddObject(target);
        scene.AddChild(element, ElementOverlapHandling.Allow, true);
        return target;
    }

    private ObjectTemplateItem SavedTemplate(ICoreSerializable source, string name) => TestTemplates.Save(_directory, source, name);

    private SoundSource Wave(bool silent = false)
    {
        string path = Path.Combine(_directory, Guid.NewGuid() + ".wav");
        const int rate = 24000, count = rate * 2;
        using (var writer = new BinaryWriter(File.Create(path)))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + count * 2);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16);
            writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2);
            writer.Write((short)2); writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(count * 2);
            for (int i = 0; i < count; i++)
                writer.Write((short)(!silent && i < rate ? 16000 * Math.Sin(2 * Math.PI * 220 * i / rate) : 0));
        }
        return SoundSource.Open(path);
    }

    [AvaloniaTest]
    public void Render_follows_lines_gaps_edits_and_audible_layers_without_recreating_the_renderer()
    {
        using var editor = Editor();
        var target = Character(editor.Scene);
        // One continuous character above successive speech clips on the same audio layer.
        editor.Scene.MoveChild(0, At(0.25), At(8), target.FindHierarchicalParent<Element>()!, true);
        var first = Speech(editor.Scene, 1);
        var second = Speech(editor.Scene, 3.5);
        PsdLipSync.Connect(first.Controller, target);
        PsdLipSync.Connect(second.Controller, target);
        using var render = new RenderProbe(editor.Scene);
        render.Mouth(0.5, false, "lipsync-before-lines");
        render.Mouth(1.5, true, "lipsync-speaking");
        render.Mouth(2.5, false, "lipsync-silent");
        render.Mouth(3, false); // Clip end is excluded.
        render.Mouth(3.25, false, "lipsync-between-lines");
        render.Mouth(4, true, "lipsync-second-line");
        render.Mouth(5.5, false, "lipsync-after-lines");
        editor.Scene.MoveChild(2, At(2), At(2), second.Element, true);
        second.Sound.Source.Value = Wave(silent: true);
        render.Mouth(2.25, false); // The newest line wins when clips overlap.
        second.Sound.Source.Value = Wave();
        render.Mouth(2.25, true); // A take replacement is visible at the same frame.
        second.Sound.OffsetPosition.Value = At(1);
        render.Mouth(2.25, false);
        second.Sound.OffsetPosition.Value = At(0);
        second.Sound.Speed.Value = 200;
        render.Mouth(2.75, false);
        second.Sound.Speed.Value = 100;
        render.Mouth(2.75, true);
        var layer = new TimelineLayer { ZIndex = { Value = 2 }, IsAudioMuted = { Value = true } };
        editor.Scene.Layers.Add(layer);
        render.Mouth(2.75, false);
        layer.IsAudioMuted.Value = false;
        render.Mouth(2.75, true);
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsSolo = { Value = true } });
        render.Mouth(2.75, false);
        layer.IsSolo.Value = true;
        render.Mouth(2.75, true);
        second.Sound.IsEnabled.Value = false;
        render.Mouth(2.75, false); // The older clip is already in its silent second.
        second.Sound.IsEnabled.Value = true;
        editor.Scene.RemoveChild(second.Element);
        render.Mouth(2.75, false);
        Assert.That(target.MouthOpen.Value, Is.EqualTo("口/*開き"));
        Assert.That(target.EyeOpen.Value, Is.EqualTo("目/*開き"));
        Assert.That(target.Layers.Value, Is.EqualTo("-非表示"));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void Duplicating_dialogue_rebinds_only_the_copied_pair_and_survives_split_and_reload(bool splitPortraitFirst, bool clipboard)
    {
        using var editor = Editor();
        var scene = editor.Scene;
        var target = Character(scene);
        var first = Speech(scene, 1);
        var second = Speech(scene, 3.5);
        target.LipSyncAudio.Expression = Expression.CreateReference<SoundSource?>(first.Sound.Id.Value, nameof(SourceSound.Source));
        target.LipSyncOffset.Expression = Expression.CreateReference<MediaTime>(first.Sound.Id.Value, nameof(SourceSound.OffsetPosition));
        PsdLipSync.Connect(first.Controller, target);
        PsdLipSync.Connect(second.Controller, target);
        var group = first.Controller.LipSyncGroupId.Value;
        var split = editor.GetRequiredService<IElementStructureService>();
        if (splitPortraitFirst) split.Split(scene, [target.FindHierarchicalParent<Element>()!], At(2.5));
        var originals = scene.Children.ToArray();
        using var observer = new CoreObjectOperationObserver(null, scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        var sources = clipboard ? originals.Select(x => (Element)CoreSerializer.DeserializeFromJsonObject(
            CoreSerializer.SerializeToJsonObject(x), typeof(Element))).ToArray() : originals;
        Assert.That(editor.GetRequiredService<IElementDuplicateService>().DuplicateAtPosition(scene, sources, At(0), 3), Is.True);
        var copies = scene.Children.Except(originals).ToArray();
        var copiedTargets = copies.SelectMany(x => x.Objects).OfType<PsdTachieDrawable>().ToArray();
        var copiedControllers = copies.SelectMany(x => x.Objects).OfType<TtsController>().ToArray();
        var copyGroup = copiedControllers[0].LipSyncGroupId.Value;
        Assert.That(copyGroup, Is.Not.EqualTo(group).And.Not.EqualTo(Guid.Empty));
        Assert.That(copiedControllers.All(x => x.LipSyncGroupId.Value == copyGroup), Is.True);
        Assert.That(copiedTargets.Select(PsdLipSync.GroupOf).Distinct(), Is.EqualTo(new[] { copyGroup }));
        Assert.That(first.Controller.LipSyncGroupId.Value, Is.EqualTo(group));
        Assert.That(PsdLipSync.GroupOf(target), Is.EqualTo(group));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(scene.Children, Is.EquivalentTo(originals));
        Assert.That(editor.History.Redo(), Is.True);
        var copiedFirst = copies.Single(x => x.Objects.OfType<TtsController>().Any() && x.Start.Value == At(1));
        var copiedSound = copiedFirst.Objects.OfType<SourceSound>().Single();
        copiedSound.Source.Value = Wave(silent: true);
        copiedSound.OffsetPosition.Value = At(0.3);
        Assert.That(target.LipSyncAudio.Evaluate(new EvaluationContext(At(1.25)))!.Uri, Is.EqualTo(first.Sound.Source.Value!.Uri));
        Assert.That(copiedTargets[0].LipSyncAudio.Evaluate(new EvaluationContext(At(1.25)))!.Uri, Is.EqualTo(copiedSound.Source.Value.Uri));
        Assert.That(copiedTargets[0].LipSyncOffset.Evaluate(new EvaluationContext(At(1.25))),
            Is.Not.EqualTo(target.LipSyncOffset.Evaluate(new EvaluationContext(At(1.25)))));
        editor.History.Commit();
        split.Split(scene, [copiedFirst], At(1.75));
        split.Split(scene, [copiedTargets[0].FindHierarchicalParent<Element>()!], At(1.5));
        Assert.That(PsdLipSync.Targets(scene).Where(x => x.ZIndex.Value >= 3).Select(PsdLipSync.GroupOf).Distinct(), Is.EqualTo(new[] { copyGroup }));
        Assert.That(scene.EnumerateAllChildren<TtsController>().Where(x => x.ZIndex.Value >= 3).Select(x => x.LipSyncGroupId.Value).Distinct(), Is.EqualTo(new[] { copyGroup }));
        using var reopened = Editor();
        foreach (var element in scene.Children)
        {
            var json = CoreSerializer.SerializeToJsonObject(element);
            Assert.That(json.ToJsonString(), Does.Not.Contain("LipSyncCopyTargets"));
            reopened.Scene.AddChild((Element)CoreSerializer.DeserializeFromJsonObject(json, typeof(Element)), ElementOverlapHandling.Allow, true);
        }
        Assert.That(PsdLipSync.Targets(reopened.Scene).Select(PsdLipSync.GroupOf).Distinct(), Is.EquivalentTo(new[] { group, copyGroup }));
        // Copy only a later portrait segment, without the original segment or the group's first voice.
        var laterPortrait = reopened.Scene.Children.Single(x => x.ZIndex.Value == 3 && x.Start.Value == At(1.5));
        var laterVoice = reopened.Scene.Children.Single(x => x.ZIndex.Value == 4 && x.Start.Value == At(1.75));
        ObjectRegenerator.Regenerate(new[] { laterVoice, laterPortrait }, out var nextCopy);
        var nextGroup = nextCopy[0].Objects.OfType<TtsController>().Single().LipSyncGroupId.Value;
        Assert.That(nextGroup, Is.Not.EqualTo(copyGroup).And.Not.EqualTo(group));
        Assert.That(PsdLipSync.GroupOf(nextCopy[1].Objects.OfType<PsdTachieDrawable>().Single()), Is.EqualTo(nextGroup));

        // A standalone voice copy still drives its existing portrait.
        ObjectRegenerator.Regenerate(first.Element, out var voiceOnly);
        Assert.That(voiceOnly.Objects.OfType<TtsController>().Single().LipSyncGroupId.Value, Is.EqualTo(group));

        // Disconnect the last copied voice after deleting the other copied lines and split halves.
        foreach (var element in scene.Children.Where(x => x != copiedFirst
                     && x.Objects.OfType<TtsController>().Any(c => c.LipSyncGroupId.Value == copyGroup)).ToArray())
            scene.RemoveChild(element);
        var linkedTargets = PsdLipSync.Targets(scene).Where(x => PsdLipSync.GroupOf(x) == copyGroup).ToArray();
        PsdLipSync.Disconnect(copiedFirst.Objects.OfType<TtsController>().Single(), scene);
        foreach (var portrait in linkedTargets)
        {
            var psd = (PsdTachieDrawable)portrait;
            var audio = (ReferenceExpression<SoundSource?>)psd.LipSyncAudio.Expression!;
            var offset = (ReferenceExpression<MediaTime>)psd.LipSyncOffset.Expression!;
            Assert.That(audio.ObjectId, Is.EqualTo(copiedSound.Id.Value));
            Assert.That(audio.PropertyPath, Is.EqualTo(nameof(SourceSound.Source)));
            Assert.That(offset.ObjectId, Is.EqualTo(copiedSound.Id.Value));
            Assert.That(offset.PropertyPath, Is.EqualTo(nameof(SourceSound.OffsetPosition)));
        }
        Assert.That(PsdLipSync.GroupOf(target), Is.EqualTo(group));
    }

    [AvaloniaTest]
    public void Splitting_an_element_with_both_voice_and_portrait_preserves_the_group()
    {
        using var editor = Editor();
        var target = Character(editor.Scene);
        var portrait = target.FindHierarchicalParent<Element>()!;
        var speech = Speech(editor.Scene, 1);
        portrait.RemoveObject(target);
        speech.Element.AddObject(target);
        editor.Scene.RemoveChild(portrait);
        PsdLipSync.Connect(speech.Controller, target);
        var group = speech.Controller.LipSyncGroupId.Value;
        editor.GetRequiredService<IElementStructureService>().Split(editor.Scene, [speech.Element], At(1.75));
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>().Select(x => x.LipSyncGroupId.Value).Distinct(), Is.EqualTo(new[] { group }));
        Assert.That(PsdLipSync.Targets(editor.Scene).Select(PsdLipSync.GroupOf).Distinct(), Is.EqualTo(new[] { group }));
    }

    [AvaloniaTest]
    public void Splitting_both_elements_and_reopening_preserves_the_audio_clock()
    {
        using var editor = Editor();
        var target = Character(editor.Scene);
        var speech = Speech(editor.Scene, 1);
        PsdLipSync.Connect(speech.Controller, target);
        var split = editor.GetRequiredService<IElementStructureService>();
        split.Split(editor.Scene, [speech.Element], At(1.75));
        split.Split(editor.Scene, [target.FindHierarchicalParent<Element>()!], At(1.5));
        Assert.That(editor.Scene.EnumerateAllChildren<TtsController>().Select(x => x.LipSyncGroupId.Value).Distinct(),
            Is.EqualTo(new[] { speech.Controller.LipSyncGroupId.Value }));
        using (var render = new RenderProbe(editor.Scene))
        {
            render.Mouth(1.25, true);
            render.Mouth(1.8, true);
            render.Mouth(2.25, false);
        }
        using var reopened = Editor();
        foreach (var element in editor.Scene.Children)
            reopened.Scene.AddChild((Element)CoreSerializer.DeserializeFromJsonObject(
                CoreSerializer.SerializeToJsonObject(element), typeof(Element)), ElementOverlapHandling.Allow, true);
        using var reopenedRender = new RenderProbe(reopened.Scene);
        reopenedRender.Mouth(1.8, true);
        reopenedRender.Mouth(2.25, false);
        var backCharacter = reopened.Scene.Children.Single(x => x.Start.Value == At(1.5));
        reopened.Scene.MoveChild(0, At(1.6), backCharacter.Length.Value, backCharacter, true);
        reopenedRender.Mouth(1.8, true);
        reopenedRender.Mouth(2.25, false);
    }

    [AvaloniaTest]
    public void Speed_animation_uses_the_local_or_global_audio_clock_and_invalidates_after_edits()
    {
        using var editor = Editor();
        var target = Character(editor.Scene);
        var speech = Speech(editor.Scene, 1);
        PsdLipSync.Connect(speech.Controller, target);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = At(0) }, Value = { Value = 100 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = At(2) }, Value = { Value = 200 } });
        speech.Sound.Speed.SetKeyFrameAnimation(animation);
        AssertSourceTime(2, 1.25);
        animation.UseGlobalClock.Value = true;
        AssertSourceTime(2, 1.75);
        ((KeyFrame<float>)animation.KeyFrames[1]).Value.Value = 100;
        AssertSourceTime(2, 1);

        void AssertSourceTime(double time, double expected)
        {
            var offset = target.LipSyncOffset.Evaluate(new EvaluationContext(At(time)));
            Assert.That((At(time) - offset).ToSeconds(), Is.EqualTo(expected).Within(0.001));
        }
    }

    [AvaloniaTest]
    public void Speed_and_offset_expressions_move_the_mouth_with_the_audio()
    {
        using var editor = Editor();
        var target = Character(editor.Scene);
        var speech = Speech(editor.Scene, 1);
        PsdLipSync.Connect(speech.Controller, target);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = At(0) }, Value = { Value = 100 } });
        speech.Sound.Speed.SetKeyFrameAnimation(animation);
        using var render = new RenderProbe(editor.Scene);
        render.Mouth(1.25, true);
        render.Mouth(1.75, true);

        // The audio graph plays an expression on either property, and one on the speed hides its keyframes.
        var speed = new ProbeExpression<float>(200);
        speech.Sound.Speed.Expression = speed;
        render.Mouth(1.25, true);
        render.Mouth(1.75, false);
        Assert.That(speed.EvaluatedFor, Is.SameAs(speech.Sound.Speed));
        speech.Sound.Speed.Expression = null;
        render.Mouth(1.75, true);

        var offset = new ProbeExpression<MediaTime>(At(1));
        speech.Sound.OffsetPosition.Expression = offset;
        render.Mouth(1.25, false);
        Assert.That(offset.EvaluatedFor, Is.SameAs(speech.Sound.OffsetPosition));

        // A reference back to the character ends at the context's cycle guard.
        speech.Sound.OffsetPosition.Expression = Expression.CreateReference<MediaTime>(target.Id.Value, nameof(PsdTachieDrawable.LipSyncOffset));
        Assert.That(target.LipSyncOffset.Evaluate(new EvaluationContext(At(1.25))).ToSeconds(), Is.EqualTo(1).Within(0.001));
    }

    [AvaloniaTest]
    public void Linking_switching_and_unlinking_are_undoable_and_restore_existing_inputs()
    {
        using var editor = Editor();
        var target = Character(editor.Scene);
        var other = Character(editor.Scene, 3);
        // Templates name a PSD, so the second character shows a file of its own.
        string otherPath = Path.Combine(_directory, "guest.psd");
        File.Copy(other.Source.Value!.Uri.LocalPath, otherPath);
        other.Source.Value = new TachieFileSource(new Uri(otherPath));
        var first = Speech(editor.Scene, 1);
        var second = Speech(editor.Scene, 3.5);
        target.LipSyncAudio.Value = Wave();
        target.LipSyncOffset.Value = At(0.3);
        target.LipSyncOffset.Expression = Expression.CreateReference<MediaTime>(first.Sound.Id.Value, nameof(SourceSound.OffsetPosition));
        string originalExpression = target.LipSyncOffset.SerializeExpression()!.ToJsonString();
        var host = SavedTemplate(target, "案内役");
        var guest = SavedTemplate(other, "ゲスト");
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var model = TtsControllerTests.CreateModel(editor, first.Controller, () => [host, guest]);
        Assert.That(model.LipSyncStatus.Value, Is.EqualTo("立ち絵と連携していません。"));
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == host.Id);
        model.ConnectLipSync();
        Assert.That(model.HasLipSync.Value, Is.True, model.Message.Value);
        Assert.That(PsdLipSync.Targets(editor.Scene).ToArray(), Is.EqualTo(new[] { target, other }), "The scene's character is linked, not added again.");
        Assert.That(model.LipSyncStatus.Value, Is.EqualTo($"連携中: {PsdLipSync.TargetName(target)}"));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(model.HasLipSync.Value, Is.False);
        Assert.That(target.LipSyncOffset.SerializeExpression()!.ToJsonString(), Is.EqualTo(originalExpression));
        Assert.That(editor.History.Redo(), Is.True);
        PsdLipSync.Connect(second.Controller, target);
        editor.History.Commit();
        int undoCount = editor.History.UndoCount;
        model.ConnectLipSync();
        Assert.That(editor.History.UndoCount, Is.EqualTo(undoCount), "Linking the same character again changes nothing.");
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == guest.Id);
        model.ConnectLipSync();
        Assert.That(PsdLipSync.GroupOf(target), Is.EqualTo(second.Controller.LipSyncGroupId.Value));
        Assert.That(first.Controller.LipSyncGroupId.Value, Is.EqualTo(PsdLipSync.GroupOf(other)).And.Not.EqualTo(Guid.Empty));
        model.DisconnectLipSync();
        Assert.That(other.LipSyncAudio.Expression, Is.Null);
        using var secondModel = TtsControllerTests.CreateModel(editor, second.Controller, () => [host, guest]);
        var element = target.FindHierarchicalParent<Element>()!;
        element.IsLocked.Value = true;
        secondModel.DisconnectLipSync();
        Assert.That(secondModel.Message.Value, Does.Contain("ロック"));
        Assert.That(second.Controller.LipSyncGroupId.Value, Is.Not.EqualTo(Guid.Empty));
        element.IsLocked.Value = false;
        secondModel.SelectedLipSyncChoice.Value = secondModel.LipSyncChoices.Value.Single(x => x.Id == guest.Id);
        secondModel.ConnectLipSync(); // Moving the last voice also restores the previous character.
        Assert.That(target.LipSyncAudio.Expression, Is.Null);
        Assert.That(target.LipSyncAudio.Value, Is.Not.Null);
        Assert.That(target.LipSyncOffset.Value, Is.EqualTo(At(0.3)));
        Assert.That(target.LipSyncOffset.SerializeExpression()!.ToJsonString(), Is.EqualTo(originalExpression));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(PsdLipSync.GroupOf(target), Is.EqualTo(second.Controller.LipSyncGroupId.Value));
        Assert.That(other.LipSyncAudio.Expression, Is.Null);
        Assert.That(secondModel.LipSyncStatus.Value, Is.EqualTo($"連携中: {PsdLipSync.TargetName(target)}"));
        Assert.That(editor.History.Redo(), Is.True);
        Assert.That(secondModel.LipSyncStatus.Value, Is.EqualTo($"連携中: {PsdLipSync.TargetName(other)}"));
        var manualAudio = Expression.CreateReference<SoundSource?>(first.Sound.Id.Value, nameof(SourceSound.Source));
        other.LipSyncAudio.Expression = manualAudio;
        secondModel.DisconnectLipSync();
        Assert.That(other.LipSyncAudio.Expression, Is.SameAs(manualAudio), "Keep an input the user changed while linked.");
        Assert.That(other.LipSyncOffset.Expression, Is.Null, "Remove the remaining part of the voice link.");
    }

    [AvaloniaTest]
    public void Controller_lists_scene_characters_nearest_first_and_links_the_selected_object()
    {
        using var editor = Editor();
        var overlapping = Character(editor.Scene);
        var near = Character(editor.Scene);
        var far = Character(editor.Scene);
        // The long character starts farther from the speech but ends closer to it than the short one.
        var nearElement = near.FindHierarchicalParent<Element>()!;
        nearElement.Length.Value = At(7.9);
        var farElement = far.FindHierarchicalParent<Element>()!;
        farElement.Start.Value = At(7);
        farElement.Length.Value = At(0.2);
        var speech = Speech(editor.Scene, 8);
        var template = SavedTemplate(Character(new Scene()), "保存した立ち絵");
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var model = TtsControllerTests.CreateModel(editor, speech.Controller, () => [template]);

        var choices = model.LipSyncChoices.Value;
        Assert.That(choices.Take(3).Select(x => x.Target), Is.EqualTo(new[] { overlapping, near, far }),
            "Scene characters come nearest first by the gap to the speech interval.");
        Assert.That(choices[3].Id, Is.EqualTo(template.Id));
        Assert.That(choices[3].Name, Does.StartWith("テンプレート: "));

        model.SelectedLipSyncChoice.Value = choices[1];
        model.RefreshLipSyncChoices();
        Assert.That(model.SelectedLipSyncChoice.Value?.Target, Is.SameAs(near), "Refreshing keeps the chosen character.");
        model.ConnectLipSync();
        Assert.That(model.Message.Value, Is.EqualTo("立ち絵を読み上げ音声に連携しました。"));
        Assert.That(speech.Controller.LipSyncGroupId.Value,
            Is.EqualTo(PsdLipSync.GroupOf(near)).And.Not.EqualTo(Guid.Empty));
        Assert.That(near.LipSyncAudio.Expression, Is.Not.Null);
        Assert.That(overlapping.LipSyncAudio.Expression, Is.Null);
        Assert.That(far.LipSyncAudio.Expression, Is.Null);
        Assert.That(PsdLipSync.Targets(editor.Scene).Count(), Is.EqualTo(3), "Linking a scene character adds none.");
        Assert.That(nearElement.Range, Is.EqualTo(TimeRange.FromRange(At(0), At(7.9))),
            "Linking keeps a manually placed character's range.");

        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(speech.Controller.LipSyncGroupId.Value, Is.EqualTo(Guid.Empty));
        Assert.That(near.LipSyncAudio.Expression, Is.Null);
        Assert.That(editor.History.Redo(), Is.True);
        Assert.That(speech.Controller.LipSyncGroupId.Value, Is.EqualTo(PsdLipSync.GroupOf(near)));
    }

    [AvaloniaTest]
    public void Controller_can_add_a_new_character_from_a_template()
    {
        using var editor = Editor();
        var existing = Character(editor.Scene);
        var speech = Speech(editor.Scene, 1);
        var template = SavedTemplate(existing, "会話の立ち絵");
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var model = TtsControllerTests.CreateModel(editor, speech.Controller, () => [template]);
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == template.Id);
        Assert.That(model.CanChooseLipSyncCharacterMode.Value, Is.True);
        Assert.That(model.CreateNewLipSyncCharacter, Is.False, "The scene's character is used by default.");
        model.CreateNewLipSyncCharacter = true;
        model.ConnectLipSync();
        Assert.That(model.Message.Value, Is.EqualTo("新しい立ち絵を生成して連携しました。"));
        var targets = PsdLipSync.Targets(editor.Scene).ToArray();
        Assert.That(targets, Has.Length.EqualTo(2), model.Message.Value);
        var added = targets.Single(x => x != existing);
        Assert.That(speech.Controller.LipSyncGroupId.Value,
            Is.EqualTo(PsdLipSync.GroupOf(added)).And.Not.EqualTo(Guid.Empty));
        Assert.That(existing.LipSyncAudio.Expression, Is.Null);
        Assert.That(model.CreateNewLipSyncCharacter, Is.False, "Creating happens once; the next link reuses the character.");
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(speech.Controller.LipSyncGroupId.Value, Is.EqualTo(Guid.Empty));
        Assert.That(PsdLipSync.Targets(editor.Scene).Single(), Is.SameAs(existing));
    }

    [AvaloniaTest]
    public void Saved_character_can_be_restored_only_with_psd_tachie()
    {
        using var editor = Editor();
        var saved = PsdLipSyncPresets.Capture(Character(editor.Scene));
        Assert.That(PsdLipSyncPresets.CanRestore(saved), Is.True);
        Assert.That(PsdLipSyncPresets.CanRestore(saved with { ObjectJson = "{}" }), Is.False);
    }

    [AvaloniaTest]
    public void Controller_apply_preset_selects_its_saved_character()
    {
        using var editor = Editor();
        var existing = Character(editor.Scene);
        var speech = Speech(editor.Scene, 1);
        var preset = GenerationPreset() with { LipSync = PsdLipSyncPresets.Capture(existing) };
        using var model = TtsControllerTests.CreateModel(editor, speech.Controller);
        model.SelectedPreset.Value = preset;
        model.ApplyPreset();
        var choice = model.LipSyncChoices.Value.Single(x => x.Preset == preset.LipSync);
        Assert.That(model.SelectedLipSyncChoice.Value, Is.SameAs(choice));
        Assert.That(model.CanChooseLipSyncCharacterMode.Value, Is.True);
    }

    [AvaloniaTest]
    public void Controller_selecting_a_scene_character_turns_the_new_character_choice_off()
    {
        using var editor = Editor();
        var existing = Character(editor.Scene);
        var speech = Speech(editor.Scene, 1);
        var template = SavedTemplate(existing, "会話の立ち絵");
        using var model = TtsControllerTests.CreateModel(editor, speech.Controller, () => [template]);
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == template.Id);
        model.CreateNewLipSyncCharacter = true;
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Target == existing);
        Assert.That(model.CanChooseLipSyncCharacterMode.Value, Is.False);
        Assert.That(model.CreateNewLipSyncCharacter, Is.False);
    }

    [AvaloniaTest]
    public void Controller_omits_locked_characters_that_are_not_linked_yet()
    {
        using var editor = Editor();
        var available = Character(editor.Scene);
        var locked = Character(editor.Scene);
        var linkedLocked = Character(editor.Scene);
        var speech = Speech(editor.Scene, 1);
        PsdLipSync.Connect(speech.Controller, linkedLocked);
        locked.FindHierarchicalParent<Element>()!.IsLocked.Value = true;
        linkedLocked.FindHierarchicalParent<Element>()!.IsLocked.Value = true;
        using var model = TtsControllerTests.CreateModel(editor, speech.Controller);
        model.RefreshLipSyncChoices();
        var targets = model.LipSyncChoices.Value.Select(x => x.Target).ToArray();
        Assert.That(targets, Does.Contain(available));
        Assert.That(targets, Does.Contain(linkedLocked), "A locked character can still join its existing group.");
        Assert.That(targets, Does.Not.Contain(locked));
    }

    [AvaloniaTest]
    public void Target_name_distinguishes_characters_inside_one_element()
    {
        using var editor = Editor();
        var first = Character(editor.Scene);
        var element = first.FindHierarchicalParent<Element>()!;
        first.Name.Value = "左";
        var second = new PsdTachieDrawable
        {
            Name = { Value = "右" },
            Source = { Value = first.Source.Value! }
        };
        element.AddObject(second);
        Assert.That(PsdLipSync.TargetName(first), Does.Contain("左"));
        Assert.That(PsdLipSync.TargetName(second), Does.Contain("右"));
        Assert.That(PsdLipSync.TargetName(second), Is.Not.EqualTo(PsdLipSync.TargetName(first)));
    }

    [AvaloniaTest]
    public async Task Regeneration_and_its_undo_replace_the_linked_audio()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        var target = Character(editor.Scene);
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True, tab.ConnectionMessage.Value);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.Text.Value = "読み上げ";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        var template = SavedTemplate(target, "会話の立ち絵");
        using var model = TtsControllerTests.CreateModel(editor, controller, () => [template]);
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == template.Id);
        model.ConnectLipSync();
        var time = new EvaluationContext(controller.TimeRange.Value.Start);
        string before = target.LipSyncAudio.Evaluate(time)!.Uri.LocalPath;
        await model.Regenerate();
        Assert.That(model.Message.Value, Is.EqualTo("音声を再生成しました。"));
        string after = target.LipSyncAudio.Evaluate(time)!.Uri.LocalPath;
        Assert.That(after, Is.Not.EqualTo(before));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(target.LipSyncAudio.Evaluate(time)!.Uri.LocalPath, Is.EqualTo(before));
        Assert.That(editor.History.Redo(), Is.True);
        Assert.That(target.LipSyncAudio.Evaluate(time)!.Uri.LocalPath, Is.EqualTo(after));
    }

    [AvaloniaTest]
    public async Task Regeneration_can_add_a_new_character_and_its_undo_restores_the_scene()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        var existing = Character(editor.Scene);
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True, tab.ConnectionMessage.Value);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.Text.Value = "読み上げ";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        var template = SavedTemplate(existing, "会話の立ち絵");
        using var model = TtsControllerTests.CreateModel(editor, controller, () => [template]);
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == template.Id);
        model.CreateNewLipSyncCharacter = true;
        int undoBefore = editor.History.UndoCount;
        await model.Regenerate();
        Assert.That(model.Message.Value, Is.EqualTo("音声を再生成しました。"), model.Message.Value);
        var targets = PsdLipSync.Targets(editor.Scene).ToArray();
        Assert.That(targets, Has.Length.EqualTo(2));
        var added = targets.Single(x => x != existing);
        Assert.That(controller.LipSyncGroupId.Value,
            Is.EqualTo(PsdLipSync.GroupOf(added)).And.Not.EqualTo(Guid.Empty));
        Assert.That(model.CreateNewLipSyncCharacter, Is.False);
        Assert.That(editor.History.UndoCount, Is.EqualTo(undoBefore + 1),
            "The new character and the regenerated audio share one undo.");
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(controller.LipSyncGroupId.Value, Is.EqualTo(Guid.Empty));
        Assert.That(PsdLipSync.Targets(editor.Scene).Single(), Is.SameAs(existing));
    }

    [AvaloniaTest]
    public async Task Regeneration_switches_the_character_without_extending_the_previous_link()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        var old = Character(editor.Scene);
        var next = Character(editor.Scene, 3);
        string nextPath = Path.Combine(_directory, "next.psd");
        File.Copy(next.Source.Value!.Uri.LocalPath, nextPath);
        next.Source.Value = new TachieFileSource(new Uri(nextPath));
        var nextTemplate = SavedTemplate(next, "次の立ち絵");
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True, tab.ConnectionMessage.Value);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.Text.Value = "読み上げ";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        var speech = controller.FindHierarchicalParent<Element>()!;
        var oldElement = old.FindHierarchicalParent<Element>()!;
        PsdLipSync.Connect(controller, old, extendToSpeech: true);
        oldElement.Length.Value = At(0.05);
        speech.Start.Value = At(0);
        speech.Length.Value = At(0.05);
        using var model = TtsControllerTests.CreateModel(editor, controller, () => [nextTemplate]);
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == nextTemplate.Id);
        model.CreateNewLipSyncCharacter = true;

        await model.Regenerate();

        Assert.That(model.Message.Value, Is.EqualTo("音声を再生成しました。"), model.Message.Value);
        Assert.That(oldElement.Range.End, Is.EqualTo(At(0.05)), "The previous character keeps its range.");
        Assert.That(old.LipSyncAudio.Expression, Is.Null);
        var added = PsdLipSync.Targets(editor.Scene).Single(x => x != old && x != next);
        Assert.That(controller.LipSyncGroupId.Value, Is.EqualTo(PsdLipSync.GroupOf(added)));
        Assert.That(added.FindHierarchicalParent<Element>()!.Range, Is.EqualTo(speech.Range));
    }

    [AvaloniaTest]
    public async Task Regeneration_after_disconnect_leaves_the_speech_unlinked()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        var existing = Character(editor.Scene);
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True, tab.ConnectionMessage.Value);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.Text.Value = "読み上げ";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        var template = SavedTemplate(existing, "会話の立ち絵");
        using var model = TtsControllerTests.CreateModel(editor, controller, () => [template]);
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == template.Id);
        model.ConnectLipSync();
        Assert.That(controller.LipSyncGroupId.Value, Is.Not.EqualTo(Guid.Empty));
        model.DisconnectLipSync();
        Assert.That(model.SelectedLipSyncChoice.Value, Is.Null);
        Assert.That(controller.LipSyncGroupId.Value, Is.EqualTo(Guid.Empty));
        await model.Regenerate();
        Assert.That(model.Message.Value, Is.EqualTo("音声を再生成しました。"), model.Message.Value);
        Assert.That(controller.LipSyncGroupId.Value, Is.EqualTo(Guid.Empty));
    }

    [AvaloniaTest]
    public async Task Regeneration_does_not_apply_a_character_after_a_concurrent_link_change()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        var existing = Character(editor.Scene);
        var concurrent = Character(editor.Scene, 3);
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True, tab.ConnectionMessage.Value);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.Text.Value = "読み上げ";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        var template = SavedTemplate(existing, "会話の立ち絵");
        using var model = TtsControllerTests.CreateModel(editor, controller, () => [template]);
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == template.Id);
        model.CreateNewLipSyncCharacter = true;
        server.PauseAt = "/tts/synthesis";
        var regenerating = model.Regenerate();
        await server.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Another operation links the speech while its new audio is still being synthesized.
        PsdLipSync.Connect(controller, concurrent);
        Guid concurrentGroup = controller.LipSyncGroupId.Value;
        server.Resume.TrySetResult();
        await regenerating;
        Assert.That(model.Message.Value, Does.Contain("立ち絵の連携が変わりました"), model.Message.Value);
        Assert.That(controller.LipSyncGroupId.Value, Is.EqualTo(concurrentGroup));
        Assert.That(concurrent.LipSyncAudio.Expression, Is.Not.Null);
        Assert.That(PsdLipSync.Targets(editor.Scene).Count(), Is.EqualTo(2),
            "The stale template must not add another character.");
    }

    [AvaloniaTest]
    public async Task Regeneration_keeps_audio_when_the_selected_template_disappears()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        var character = Character(editor.Scene);
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True, tab.ConnectionMessage.Value);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.Text.Value = "読み上げ";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        var templates = new List<ObjectTemplateItem> { SavedTemplate(character, "消える立ち絵") };
        using var model = TtsControllerTests.CreateModel(editor, controller, () => templates);
        model.SelectedLipSyncChoice.Value = model.LipSyncChoices.Value.Single(x => x.Id == templates[0].Id);
        templates.Clear();
        await model.Regenerate();
        Assert.That(model.Message.Value, Does.Contain("音声のみ"), model.Message.Value);
        Assert.That(model.SelectedLipSyncChoice.Value, Is.Null);
        Assert.That(controller.LipSyncGroupId.Value, Is.EqualTo(Guid.Empty));
    }

    [AvaloniaTest]
    public async Task Regeneration_stops_when_the_link_changes_without_a_character_choice()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        var concurrent = Character(editor.Scene);
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True, tab.ConnectionMessage.Value);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.Text.Value = "読み上げ";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        using var model = TtsControllerTests.CreateModel(editor, controller);
        Assert.That(model.SelectedLipSyncChoice.Value, Is.Null);
        server.PauseAt = "/tts/synthesis";
        var regenerating = model.Regenerate();
        await server.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        PsdLipSync.Connect(controller, concurrent);
        Guid concurrentGroup = controller.LipSyncGroupId.Value;
        server.Resume.TrySetResult();
        await regenerating;
        Assert.That(model.Message.Value, Does.Contain("立ち絵の連携が変わりました"), model.Message.Value);
        Assert.That(controller.LipSyncGroupId.Value, Is.EqualTo(concurrentGroup));
        Assert.That(concurrent.LipSyncAudio.Expression, Is.Not.Null);
        Assert.That(PsdLipSync.Targets(editor.Scene).Count(), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Regeneration_skips_a_saved_character_that_cannot_be_restored()
    {
        using var server = new HttpVoiceEngineTests.EngineServer();
        using var editor = Editor();
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var tab = new TtsTabViewModel(new(), editor);
        Assert.That(await tab.SaveConnection("Test", server.Url), Is.True, tab.ConnectionMessage.Value);
        tab.SelectedVoice.Value = tab.Voice.Value.Single();
        tab.Text.Value = "読み上げ";
        await tab.Generate();
        var controller = editor.Scene.EnumerateAllChildren<TtsController>().Single();
        var preset = new VoicePreset
        {
            Name = "復元できない立ち絵",
            Settings = controller.Generation.Value!.Settings,
            LipSync = new("missing.psd", "{}")
        };
        using var model = TtsControllerTests.CreateModel(editor, controller);
        model.SelectedPreset.Value = preset;
        model.ApplyPreset();
        Assert.That(model.LipSyncChoices.Value.Where(x => x.Preset != null), Is.Empty);
        Assert.That(model.SelectedLipSyncChoice.Value, Is.Null);
        Assert.That(model.Message.Value, Does.Not.Contain("立ち絵"));
        await model.Regenerate();
        Assert.That(model.Message.Value, Is.EqualTo("音声を再生成しました。"), model.Message.Value);
        Assert.That(controller.LipSyncGroupId.Value, Is.EqualTo(Guid.Empty));
        Assert.That(PsdLipSync.Targets(editor.Scene), Is.Empty);
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(460, true)]
    public async Task Controller_offers_optional_templates_without_clipping(int width, bool light)
    {
        using var editor = Editor();
        var speech = Speech(editor.Scene, 1);
        var templates = new List<ObjectTemplateItem>();
        using var model = TtsControllerTests.CreateModel(editor, speech.Controller, () => templates);
        Assert.That(typeof(TtsController).Assembly.GetReferencedAssemblies().Select(x => x.Name),
            Does.Not.Contain("Beutl.Extensions.PsdTachie"));
        var view = new TtsControllerView { DataContext = model };
        var scroll = new ScrollViewer { Content = view };
        var window = new Window { Width = width, Height = 600, Content = scroll,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        try
        {
            window.Show();
            var expander = view.FindControl<Expander>("LipSyncExpander")!;
            expander.IsExpanded = true;
            await Settle();
            var connect = view.FindControl<Button>("ConnectLipSyncButton")!;
            Assert.That(connect.IsEffectivelyEnabled, Is.False);
            // A template saved later appears on the next dropdown open; the scene needs no character of its own.
            templates.Add(SavedTemplate(Character(new Scene()), "会話の立ち絵"));
            var selector = view.FindControl<ComboBox>("LipSyncSelector")!;
            selector.IsDropDownOpen = true;
            await Settle();
            selector.SelectedIndex = 0;
            selector.IsDropDownOpen = false;
            await Settle();
            Assert.That(view.FindControl<ComboBox>("LipSyncCharacterModeSelector")!.IsVisible, Is.True);
            connect.Command!.Execute(null);
            await Settle();
            expander.BringIntoView();
            await Settle();
            Assert.That(model.HasLipSync.Value, Is.True, model.Message.Value);
            var character = PsdLipSync.Targets(editor.Scene).Single();
            Assert.That(character.FindHierarchicalParent<Element>()!.Range, Is.EqualTo(speech.Element.Range), "The template's character is added for the line.");
            Assert.That(view.FindControl<Avalonia.Controls.TextBlock>("LipSyncStatusText")!.Text,
                Is.EqualTo($"連携中: {PsdLipSync.TargetName(character)}"));
            Assert.That(scroll.Extent.Width, Is.LessThanOrEqualTo(scroll.Viewport.Width));
            Assert.That(selector.Bounds.Width, Is.GreaterThan(100));
            Assert.That(connect.TranslatePoint(new Avalonia.Point(0, connect.Bounds.Height), window)!.Value.Y,
                Is.LessThanOrEqualTo(window.ClientSize.Height));
            if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is { } directory)
            {
                Directory.CreateDirectory(directory);
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(directory, $"lipsync-controller-{width}.png"), new PngBitmapEncoderOptions());
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task Controller_picker_offers_scene_characters_nearest_first_and_links_one()
    {
        using var editor = Editor();
        var overlapping = Character(editor.Scene);
        var near = Character(editor.Scene);
        var far = Character(editor.Scene);
        var nearElement = near.FindHierarchicalParent<Element>()!;
        nearElement.Start.Value = At(12);
        nearElement.Length.Value = At(2);
        var farElement = far.FindHierarchicalParent<Element>()!;
        farElement.Start.Value = At(30);
        farElement.Length.Value = At(2);
        var speech = Speech(editor.Scene, 8);
        var template = SavedTemplate(Character(new Scene()), "保存した立ち絵");
        using var model = TtsControllerTests.CreateModel(editor, speech.Controller, () => [template]);
        var view = new TtsControllerView { DataContext = model };
        var scroll = new ScrollViewer { Content = view };
        var window = new Window { Width = 460, Height = 700, Content = scroll,
            RequestedThemeVariant = ThemeVariant.Light };
        try
        {
            window.Show();
            var expander = view.FindControl<Expander>("LipSyncExpander")!;
            expander.IsExpanded = true;
            await Settle();
            var selector = view.FindControl<ComboBox>("LipSyncSelector")!;
            var choices = selector.ItemsSource!.Cast<LipSyncChoice>().ToArray();
            Assert.That(choices.Take(3).Select(x => x.Target), Is.EqualTo(new[] { overlapping, near, far }));
            Assert.That(choices[3].Id, Is.EqualTo(template.Id));
            selector.IsDropDownOpen = true;
            await Settle();
            var popup = selector.GetVisualDescendants().OfType<Popup>().FirstOrDefault(x => x.IsOpen);
            Assert.That(popup?.Child, Is.Not.Null, "The dropdown shows the scene characters and templates.");
            if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is { } directory)
            {
                Directory.CreateDirectory(directory);
                using var list = TopLevel.GetTopLevel(popup!.Child!)?.CaptureRenderedFrame();
                list?.Save(Path.Combine(directory, "lipsync-picker.png"), new PngBitmapEncoderOptions());
            }
            selector.SelectedIndex = 1;
            selector.IsDropDownOpen = false;
            await Settle();
            view.FindControl<Button>("ConnectLipSyncButton")!.Command!.Execute(null);
            await Settle();
            Assert.That(model.HasLipSync.Value, Is.True, model.Message.Value);
            Assert.That(speech.Controller.LipSyncGroupId.Value, Is.EqualTo(PsdLipSync.GroupOf(near)));
            if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is { } captureDirectory)
            {
                Directory.CreateDirectory(captureDirectory);
                expander.BringIntoView();
                await Settle();
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(captureDirectory, "lipsync-nearby-linked.png"), new PngBitmapEncoderOptions());
            }
        }
        finally { window.Close(); }
    }

    private static async Task Settle()
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
    }

    private sealed class ProbeExpression<T>(T value) : IExpression<T>
    {
        public IProperty? EvaluatedFor { get; private set; }
        public string ExpressionString => "";
        public bool Validate(out string? error) { error = null; return true; }

        public T Evaluate(ExpressionContext context)
        {
            EvaluatedFor = context.CurrentProperty;
            return value;
        }
    }

    private sealed class RenderProbe : IDisposable
    {
        private readonly SceneRenderer _renderer;

        public RenderProbe(Scene scene)
        {
            if (!RenderThread.Dispatcher.Invoke(() => GraphicsContextFactory.GetOrCreateShared() is not null))
                Assert.Ignore("No graphics context is available on this host.");
            _renderer = RenderThread.Dispatcher.Invoke(() => new SceneRenderer(scene, TestApp.RenderServices, RenderIntent.Delivery));
        }

        public void Mouth(double seconds, bool open, string? capture = null, int offsetX = 0) => RenderThread.Dispatcher.Invoke(() =>
        {
            _renderer.Render(_renderer.Compositor.EvaluateGraphics(At(seconds)));
            using var snapshot = _renderer.Snapshot();
            using var frame = snapshot.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
            // The 64x48 PSD is centered in a 320x240 frame. Open mouth fills row 12; closed is row 14 only.
            var row = frame.GetRow(96 + (open ? 13 : 12));
            int pixel = (128 + 43 + offsetX) * 4;
            var expected = open ? (R: 190, G: 0, B: 0) : (R: 200, G: 200, B: 200);
            Assert.That(Math.Abs(row[pixel + 2] - expected.R) < 12 && Math.Abs(row[pixel + 1] - expected.G) < 12
                && Math.Abs(row[pixel] - expected.B) < 12, Is.True, $"Mouth at {seconds}s should be {(open ? "open" : "closed")}");
            if (capture != null && Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is { } directory)
            {
                Directory.CreateDirectory(directory);
                frame.Save(Path.Combine(directory, capture + ".png"), EncodedImageFormat.Png);
            }
        });

        public void Dispose() => RenderThread.Dispatcher.Invoke(_renderer.Dispose);
    }
}
