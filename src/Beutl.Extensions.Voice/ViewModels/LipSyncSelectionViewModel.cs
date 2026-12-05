using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services;
using Reactive.Bindings;

namespace Beutl.Extensions.Voice.ViewModels;

// A scene character is chosen by Target; a saved template or preset by Id or Preset.
public sealed record LipSyncChoice(Guid? Id, string Name, VoiceLipSyncPreset? Preset = null, EngineObject? Target = null);

// Whether placement reuses the scene's character showing the same PSD or adds a new one from the template.
public sealed record LipSyncCharacterMode(bool CreateNew, string Name);

public static class LipSyncCharacterModes
{
    public static LipSyncCharacterMode Existing { get; } = new(false, "既存の立ち絵を使う");
    public static LipSyncCharacterMode New { get; } = new(true, "新しい立ち絵を生成する");
    public static LipSyncCharacterMode[] All { get; } = [Existing, New];
}

// The character comes from a saved template, as a caption does; characters on the timeline are not offered.
// Placement links the scene's character showing the same PSD, or adds the template's.
public sealed class LipSyncSelectionViewModel
{
    private readonly Func<IEnumerable<ObjectTemplateItem>>? _loadTemplates;

    public LipSyncSelectionViewModel(Func<IEnumerable<ObjectTemplateItem>>? loadTemplates = null)
    {
        _loadTemplates = loadTemplates;
        SelectedCharacterMode.Value = LipSyncCharacterModes.Existing;
        // A scene character is never offered here, so only a template or preset has a choice.
        Selected.Subscribe(choice =>
        {
            bool template = choice?.Id != null || choice?.Preset != null;
            CanChooseCharacterMode.Value = template;
            if (!template) CreateNewCharacter = false;
        });
        Refresh();
    }

    public ReactivePropertySlim<LipSyncChoice[]> Choices { get; } = new([]);
    public ReactivePropertySlim<LipSyncChoice?> Selected { get; } = new();
    public LipSyncCharacterMode[] CharacterModes => LipSyncCharacterModes.All;
    public ReactivePropertySlim<LipSyncCharacterMode?> SelectedCharacterMode { get; } = new();
    public ReactivePropertySlim<bool> CanChooseCharacterMode { get; } = new();

    public bool CreateNewCharacter
    {
        get => SelectedCharacterMode.Value?.CreateNew == true;
        set => SelectedCharacterMode.Value = value ? LipSyncCharacterModes.New : LipSyncCharacterModes.Existing;
    }

    public Guid? SelectedId
    {
        get => Selected.Value?.Id;
        set => Refresh(value, null);
    }

    public VoiceLipSyncPreset? Preset
    {
        get => Selected.Value?.Preset;
        set => Refresh(null, value);
    }

    public void Refresh() => Refresh(SelectedId, Preset);

    private void Refresh(Guid? selectedId, VoiceLipSyncPreset? preset)
    {
        List<LipSyncChoice> choices = [new(null, "連携しない")];
        if (preset != null) choices.Add(new(null, $"プリセット: {Path.GetFileNameWithoutExtension(preset.PsdPath)}", preset));
        choices.AddRange(PsdLipSyncPresets.CharacterTemplates(GetTemplates()).Select(x => new LipSyncChoice(x.Id, x.Name.Value)));
        if (selectedId != null && choices.All(x => x.Id != selectedId)) choices.Add(new(selectedId, "テンプレートを使用できません"));
        Choices.Value = choices.ToArray();
        Selected.Value = choices.First(x => x.Id == selectedId && x.Preset == preset);
    }

    internal VoiceLipSyncPreset? CapturePreset() =>
        Preset ?? (SelectedId is { } id ? PsdLipSyncPresets.Capture(GetTemplates(), id) : null);

    private IEnumerable<ObjectTemplateItem> GetTemplates() => _loadTemplates?.Invoke() ?? [];
}
