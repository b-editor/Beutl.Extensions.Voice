using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Operators;
using Beutl.IO;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Utilities;

namespace Beutl.Extensions.Voice.Services;

internal static class PsdLipSyncPresets
{
    // The library replaces a template whose file changes with a new item, so each item is read once.
    private static readonly ConditionalWeakTable<ObjectTemplateItem, StrongBox<VoiceLipSyncPreset?>> s_templates = new();

    // PsdTachie 0.1.7 and later hold the character file as a file source, earlier versions as a FileInfo.
    private static string? SourcePath(EngineObject target)
    {
        switch (target.Properties.FirstOrDefault(x => x.Name == "Source")?.Value)
        {
            case FileInfo file:
                return file.FullName;
            case IFileSource source:
                // A source without a selected file has no Uri.
                try { return source.Uri.IsFile ? source.Uri.LocalPath : null; }
                catch (InvalidOperationException) { return null; }
            default:
                return null;
        }
    }

    // A character comes from a template holding it by itself, or as the only one in a saved element or group.
    public static IEnumerable<ObjectTemplateItem> CharacterTemplates(IEnumerable<ObjectTemplateItem> templates) =>
        templates.Where(x => FromTemplate(x) != null);

    public static VoiceLipSyncPreset Capture(IEnumerable<ObjectTemplateItem> templates, Guid id) =>
        FromTemplate(templates.FirstOrDefault(x => x.Id == id)
            ?? throw new InvalidOperationException("保存された立ち絵のテンプレートが見つかりません。選び直してください。"))
        ?? throw new InvalidOperationException("このテンプレートは使用できません。PSDファイルを指定したPSD立ち絵を1つ含むテンプレートを選んでください。");

    private static VoiceLipSyncPreset? FromTemplate(ObjectTemplateItem template) => s_templates.GetValue(template, item =>
    {
        var characters = VoiceTemplates.CreateElement(item)?.EnumerateAllChildren<EngineObject>()
            .Where(x => PsdLipSync.TryGetProperties(x, out _, out _)).Take(2).ToArray();
        try { return new(characters is [var character] ? Capture(character) : null); }
        // Generation uses the same capture, so offer only what it accepts, such as a character with its PSD file set.
        catch (InvalidOperationException) { return new(null); }
    }).Value;

    public static VoiceLipSyncPreset Capture(EngineObject target)
    {
        string path = SourcePath(target)
            ?? throw new InvalidOperationException("立ち絵のPSDファイルを指定してください。");
        ObjectRegenerator.Regenerate(target, target.GetType(), out var copy);
        if (!PsdLipSync.TryGetProperties((EngineObject)copy, out var audio, out var offset))
            throw new InvalidOperationException("立ち絵の設定を保存できませんでした。");
        // A preset carries the drawable settings, not a link to speech in the source project.
        if (audio.Expression is VoiceLipSyncAudioExpression audioExpression) audio.Expression = audioExpression.Replaced;
        if (offset.Expression is VoiceLipSyncOffsetExpression offsetExpression) offset.Expression = offsetExpression.Replaced;
        return new(path, CoreSerializer.SerializeToJsonString(copy));
    }

    // Saved characters need PsdTachie to deserialize; without it, generation stays audio-only.
    public static bool CanRestore(VoiceLipSyncPreset preset)
    {
        try
        {
            if (JsonNode.Parse(preset.ObjectJson) is not JsonObject json) return false;
            return CoreSerializer.DeserializeFromJsonObject(json, typeof(EngineObject)) is EngineObject saved
                && PsdLipSync.TryGetProperties(saved, out _, out _);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    // Call inside the same history transaction as audio placement, after adding all speech elements.
    // createNewCharacter adds the template's character even when the scene already shows the same PSD.
    public static void Connect(Scene scene, IEnumerable<(TtsController Controller, VoiceLipSyncPreset Preset)> bindings,
        bool autoAdjustDuration = true, bool createNewCharacter = false)
    {
        foreach (var group in bindings.GroupBy(x => FilePathComparison.ResolveCanonicalPath(x.Preset.PsdPath), StringComparer.Ordinal))
        {
            EngineObject[] targets = createNewCharacter ? [] : FindTargets(scene, group.Key);
            bool created = targets.Length == 0;
            if (created)
            {
                var range = TimeRange.FromRange(group.Min(x => x.Controller.TimeRange.Value.Start),
                    group.Max(x => x.Controller.TimeRange.Value.End));
                targets = [CreateCharacter(scene, group.First().Preset, range, FreeLayer(scene, range, 0), autoAdjustDuration)];
            }
            // Select per speech interval before extending any character's range. Speech already linked to one of
            // these characters stays with it, so linking an existing line again changes nothing.
            var assignments = group.GroupBy(binding => targets.FirstOrDefault(x => binding.Controller.LipSyncGroupId.Value != Guid.Empty
                    && PsdLipSync.GroupOf(x) == binding.Controller.LipSyncGroupId.Value)
                ?? SelectTarget(targets, binding.Controller.TimeRange.Value)).ToArray();
            foreach (var assignment in assignments)
            {
                foreach (var binding in assignment) PsdLipSync.Connect(binding.Controller, assignment.Key, created);
                var range = TimeRange.FromRange(assignment.Min(x => x.Controller.TimeRange.Value.Start),
                    assignment.Max(x => x.Controller.TimeRange.Value.End));
                Extend(scene, assignment.Key, range, autoAdjustDuration: autoAdjustDuration);
            }
        }
    }

    // Plan character, speech and optional subtitle layers before adding clips.
    // The caller includes this entire operation in the batch's history transaction.
    public static void PlaceScript(Scene scene,
        IReadOnlyList<(Element Element, VoiceLipSyncPreset? Preset, Element? Subtitle)> speech, int firstLayer,
        bool autoAdjustDuration = true)
    {
        var scriptRange = TimeRange.FromRange(speech.Min(x => x.Element.Range.Start), speech.Max(x => x.Element.Range.End));
        var plain = speech.Where(x => x.Preset == null).GroupBy(x => x.Element.ZIndex.Value).ToArray();
        var planned = plain.Where(x => x.All(item => item.Subtitle == null)).SelectMany(x => x.Select(item => item.Element)).ToList();
        foreach (var group in plain.Where(x => x.Any(item => item.Subtitle != null)))
        {
            int layer = FreeLayer(scene, scriptRange, group.Key, planned: planned, layerCount: 2);
            foreach (var item in group) Plan(item.Element, item.Subtitle, layer);
        }
        var links = new List<(TtsController Controller, EngineObject Target, bool Created)>();
        int nextLayer = firstLayer;
        foreach (var group in speech.Where(x => x.Preset != null)
                     .GroupBy(x => FilePathComparison.ResolveCanonicalPath(x.Preset!.PsdPath), StringComparer.Ordinal))
        {
            var targets = FindTargets(scene, group.Key);
            bool created = targets.Length == 0;
            if (created)
                targets = [CreateCharacter(scene, group.First().Preset!, scriptRange,
                    FreeLayer(scene, scriptRange, nextLayer, planned: planned, layerCount: group.Any(x => x.Subtitle != null) ? 3 : 2),
                    autoAdjustDuration)];
            // Split parts share a group; independently linked characters keep their own speech intervals.
            bool oneGroup = targets.Select(PsdLipSync.GroupOf).Distinct().Count() == 1;
            var assignments = group.GroupBy(x => SelectTarget(targets, x.Element.Range)).ToArray();
            foreach (var assignment in assignments)
            {
                var target = assignment.Key;
                PsdLipSync.ValidateTarget(scene, target);
                var range = TimeRange.FromRange(assignment.Min(x => x.Element.Range.Start), assignment.Max(x => x.Element.Range.End));
                Extend(scene, target, oneGroup ? scriptRange : range, planned, autoAdjustDuration);
                int layerCount = assignment.Any(x => x.Subtitle != null) ? 2 : 1;
                int layer = FreeLayer(scene, range, checked(target.FindHierarchicalParent<Element>()!.ZIndex.Value + 1),
                    planned: planned, layerCount: layerCount);
                foreach (var item in assignment)
                {
                    Plan(item.Element, item.Subtitle, layer);
                    links.Add((item.Element.Objects.OfType<TtsController>().Single(), target, created));
                }
                nextLayer = Math.Max(nextLayer, checked(layer + layerCount));
            }
        }
        foreach (var item in speech)
        {
            scene.AddChild(item.Element, ElementOverlapHandling.ThrowException, autoAdjustDuration);
            if (item.Subtitle != null) scene.AddChild(item.Subtitle, ElementOverlapHandling.ThrowException, autoAdjustDuration);
        }
        foreach (var link in links) PsdLipSync.Connect(link.Controller, link.Target, link.Created);

        void Plan(Element element, Element? subtitle, int layer)
        {
            element.ZIndex.Value = layer;
            planned.Add(element);
            if (subtitle == null) return;
            subtitle.ZIndex.Value = checked(layer + 1);
            planned.Add(subtitle);
        }
    }

    private static EngineObject[] FindTargets(Scene scene, string canonicalPath) =>
        PsdLipSync.Targets(scene).Where(x => SourcePath(x) is { } path
            && FilePathComparison.ResolveCanonicalPath(path) == canonicalPath).ToArray();

    internal static IEnumerable<EngineObject> OrderByProximity(IEnumerable<EngineObject> targets, TimeRange range) => targets
        .OrderByDescending(x => x.TimeRange.Value.Intersects(range))
        .ThenBy(x => Distance(x.TimeRange.Value, range))
        .ThenBy(x => Math.Abs((x.TimeRange.Value.Start - range.Start).ToSeconds()));

    // The gap between two ranges, or zero when they overlap.
    private static double Distance(TimeRange first, TimeRange second) => first.Intersects(second) ? 0
        : first.End <= second.Start ? (second.Start - first.End).ToSeconds()
        : (first.Start - second.End).ToSeconds();

    internal static EngineObject SelectTarget(IEnumerable<EngineObject> targets, TimeRange range) =>
        OrderByProximity(targets, range).First();

    private static EngineObject CreateCharacter(Scene scene, VoiceLipSyncPreset preset, TimeRange range, int layer,
        bool autoAdjustDuration)
    {
        var json = JsonNode.Parse(preset.ObjectJson) as JsonObject
            ?? throw new InvalidOperationException("プリセットの立ち絵を読み込めませんでした。");
        var saved = CoreSerializer.DeserializeFromJsonObject(json, typeof(EngineObject)) as EngineObject;
        if (saved == null || !PsdLipSync.TryGetProperties(saved, out _, out _))
            throw new InvalidOperationException("プリセットの立ち絵を使うにはPsdTachie拡張をインストールしてください。");
        ObjectRegenerator.Regenerate(saved, saved.GetType(), out var copy);
        var target = (EngineObject)copy;
        var element = new Element
        {
            Name = { Value = Path.GetFileNameWithoutExtension(preset.PsdPath) },
            Start = { Value = range.Start }, Length = { Value = range.Duration },
            ZIndex = { Value = layer },
            Uri = RandomFileNameGenerator.GenerateUri(scene.Uri!, "belm"),
            AccentColor = { Value = ElementAccentColorGenerator.GenerateColor(target.GetType().FullName!) }
        };
        element.AddObject(target);
        scene.AddChild(element, ElementOverlapHandling.ThrowException, autoAdjustDuration);
        return target;
    }

    public static void Extend(Scene scene, EngineObject target, TimeRange range, IReadOnlyCollection<Element>? planned = null,
        bool autoAdjustDuration = true)
    {
        Guid group = PsdLipSync.GroupOf(target);
        // Split characters keep their interior boundaries; only extend the outer ends of the group.
        var elements = PsdLipSync.Targets(scene).Where(x => PsdLipSync.GroupOf(x) == group
                && PsdLipSync.TryGetProperties(x, out var audio, out _)
                && audio.Expression is VoiceLipSyncAudioExpression { ExtendToSpeech: true })
            .Select(x => x.FindHierarchicalParent<Element>()!).Distinct().OrderBy(x => x.Start.Value).ToArray();
        if (elements.Length == 0) return;
        ExtendElement(elements[0], elements[0].Start.Value < range.Start ? elements[0].Start.Value : range.Start, elements[0].Range.End);
        var last = elements.MaxBy(x => x.Range.End)!;
        ExtendElement(last, last.Start.Value, last.Range.End > range.End ? last.Range.End : range.End);

        void ExtendElement(Element element, MediaTime start, MediaTime end)
        {
            if (element.Start.Value == start && element.Range.End == end) return;
            if (scene.IsElementLocked(element))
                throw new InvalidOperationException("表示区間を延長する立ち絵の要素またはレイヤーがロックされています。");
            var expanded = TimeRange.FromRange(start, end);
            scene.MoveChild(FreeLayer(scene, expanded, element.ZIndex.Value, element, planned), start, expanded.Duration, element,
                autoAdjustDuration);
        }
    }

    // Beutl puts nothing into a locked group, whose rows are not locked layers. It answers only for an element,
    // so a probe stands for the clip that would go there.
    private static bool IsFree(Scene scene, TimeRange range, int layer, Element? except, IReadOnlyCollection<Element>? planned) =>
        !scene.IsElementLocked(new Element
        {
            Start = { Value = range.Start }, Length = { Value = range.Duration }, ZIndex = { Value = layer }
        })
        && !scene.Children.Concat(planned ?? []).Any(x => x != except
            && x.ZIndex.Value == layer && x.Range.Intersects(range));

    internal static int FreeLayer(Scene scene, TimeRange range, int preferred, Element? except = null,
        IReadOnlyCollection<Element>? planned = null, int layerCount = 1)
    {
        while (Enumerable.Range(0, layerCount).Any(offset => !IsFree(scene, range, checked(preferred + offset), except, planned)))
            preferred = checked(preferred + 1);
        return preferred;
    }
}
