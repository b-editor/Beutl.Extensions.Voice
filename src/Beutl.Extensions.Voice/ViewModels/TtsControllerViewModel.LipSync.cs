using System.Reactive.Disposables;
using Beutl.Editor.Services;
using Beutl.Extensions.Voice.Services;
using Beutl.ProjectSystem;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Extensions.Voice.ViewModels;

// The picker offers the scene's characters nearest the speech first, then saved templates. Choosing a character
// links that object; choosing a template links the scene's character showing the same PSD, or adds the template's.
// The status names the character the speech moves now.
public partial class TtsControllerViewModel
{
    private readonly SerialDisposable _lipSyncHistory = new();
    private readonly Func<IEnumerable<ObjectTemplateItem>>? _loadTemplates;
    // The template library of the editor showing this property, known once the editor visits it.
    private Func<IEnumerable<ObjectTemplateItem>>? _editorTemplates;

    public ReactivePropertySlim<LipSyncChoice[]> LipSyncChoices { get; } = new([]);
    public ReactivePropertySlim<LipSyncChoice?> SelectedLipSyncChoice { get; } = new();
    public ReactivePropertySlim<bool> HasLipSync { get; } = new();
    public ReactivePropertySlim<bool> HasLipSyncChoices { get; } = new();
    public ReactivePropertySlim<string> LipSyncStatus { get; } = new("");
    public LipSyncCharacterMode[] CharacterModes => LipSyncCharacterModes.All;
    public ReactivePropertySlim<LipSyncCharacterMode?> SelectedLipSyncCharacterMode { get; } = new();
    public ReactivePropertySlim<bool> CanChooseLipSyncCharacterMode { get; } = new();

    // A scene character is always reused; a template or preset can add a new character instead.
    public bool CreateNewLipSyncCharacter
    {
        get => SelectedLipSyncCharacterMode.Value?.CreateNew == true;
        set => SelectedLipSyncCharacterMode.Value = value ? LipSyncCharacterModes.New : LipSyncCharacterModes.Existing;
    }

    private void InitializeLipSync()
    {
        SelectedLipSyncCharacterMode.Value = LipSyncCharacterModes.Existing;
        SelectedLipSyncChoice.Subscribe(choice =>
        {
            bool template = choice?.Id != null || choice?.Preset != null;
            CanChooseLipSyncCharacterMode.Value = template;
            if (!template) CreateNewLipSyncCharacter = false;
        }).AddTo(_subscriptions);
    }

    // Keep the names an older extension compiled against; both now include scene characters.
    [Obsolete("Use LipSyncChoices.")]
    public ReactivePropertySlim<LipSyncChoice[]> LipSyncTemplates => LipSyncChoices;
    [Obsolete("Use SelectedLipSyncChoice.")]
    public ReactivePropertySlim<LipSyncChoice?> SelectedLipSyncTemplate => SelectedLipSyncChoice;
    [Obsolete("Use HasLipSyncChoices.")]
    public ReactivePropertySlim<bool> HasLipSyncTemplates => HasLipSyncChoices;
    [Obsolete("Use RefreshLipSyncChoices.")]
    public void RefreshLipSyncTemplates() => RefreshLipSyncChoices();

    public void RefreshLipSyncChoices()
    {
        if (_disposed) return;
        var selected = SelectedLipSyncChoice.Value;
        var scene = _controller.FindHierarchicalParent<Scene>();
        var characters = scene == null ? [] : PsdLipSyncPresets
            .OrderByProximity(PsdLipSync.Targets(scene), _controller.TimeRange.Value)
            // A locked character that is not linked yet cannot change, so offering it only leads to a lock error.
            .Where(x => x.FindHierarchicalParent<Element>() is not { } element
                || !scene.IsElementLocked(element) || PsdLipSync.HasLink(x))
            .Select(x => new LipSyncChoice(null, $"シーン: {PsdLipSync.TargetName(x)}", Target: x)).ToArray();
        // The applied preset's saved character comes before templates, as it belongs to this voice.
        // Without PsdTachie it cannot be restored, so it is left out and the speech stays unlinked.
        LipSyncChoice[] preset = _controller.AppliedPreset.Value?.LipSync is { } lipSync
            && PsdLipSyncPresets.CanRestore(lipSync)
            ? [new LipSyncChoice(null, $"プリセット: {Path.GetFileNameWithoutExtension(lipSync.PsdPath)}", lipSync)]
            : [];
        var templates = PsdLipSyncPresets.CharacterTemplates(LoadTemplates())
            .Select(x => new LipSyncChoice(x.Id, $"テンプレート: {x.Name.Value}")).ToArray();
        LipSyncChoices.Value = [.. characters, .. preset, .. templates];
        HasLipSyncChoices.Value = LipSyncChoices.Value.Length > 0;
        SelectedLipSyncChoice.Value = selected switch
        {
            { Target: { } target } => LipSyncChoices.Value.FirstOrDefault(x => x.Target?.Id == target.Id),
            { Id: { } id } => LipSyncChoices.Value.FirstOrDefault(x => x.Id == id),
            { Preset: { } saved } => LipSyncChoices.Value.FirstOrDefault(x => x.Preset == saved),
            _ => null
        };
    }

    private void RefreshLipSyncStatus()
    {
        if (_disposed) return;
        var group = _controller.LipSyncGroupId.Value;
        HasLipSync.Value = group != Guid.Empty;
        var characters = group == Guid.Empty || _controller.FindHierarchicalParent<Scene>() is not { } scene ? []
            : PsdLipSync.Targets(scene).Where(x => PsdLipSync.GroupOf(x) == group).ToArray();
        LipSyncStatus.Value = group == Guid.Empty ? "立ち絵と連携していません。"
            : characters.Length == 0 ? "連携中の立ち絵がシーンにありません。"
            // A split character has several parts; name the one this speech moves.
            : $"連携中: {PsdLipSync.TargetName(PsdLipSyncPresets.SelectTarget(characters, _controller.TimeRange.Value))}";
    }

    public void ConnectLipSync()
    {
        if (IsGenerating.Value || _disposed) return;
        bool createdNew = false;
        try
        {
            var (_, scene) = GetEditableTarget();
            if (SelectedLipSyncChoice.Value is { Target: { } target })
                // Keep a manually placed character's timing; only characters added from a template are extended.
                _history!.ExecuteInTransaction(() => PsdLipSync.Connect(_controller, target));
            else if (SelectedLipSyncChoice.Value is { } choice && (choice.Id != null || choice.Preset != null))
            {
                var preset = choice.Preset ?? PsdLipSyncPresets.Capture(LoadTemplates(), choice.Id!.Value);
                bool createNew = CreateNewLipSyncCharacter;
                _history!.ExecuteInTransaction(() => PsdLipSyncPresets.Connect(scene, [(_controller, preset)],
                    VoicePlacement.AutoAdjustsDuration(_editorConfig), createNewCharacter: createNew));
                // Creating happens once; the next link reuses the character it made.
                if (createNew) CreateNewLipSyncCharacter = false;
                createdNew = createNew;
            }
            else
                throw new InvalidOperationException("連携する立ち絵を選択してください。");
            RefreshLipSyncStatus();
            Message.Value = createdNew ? "新しい立ち絵を生成して連携しました。" : "立ち絵を読み上げ音声に連携しました。";
        }
        catch (Exception ex) { Message.Value = ex.Message; }
    }

    public void DisconnectLipSync()
    {
        if (IsGenerating.Value || _disposed) return;
        try
        {
            var (_, scene) = GetEditableTarget();
            _history!.ExecuteInTransaction(() => PsdLipSync.Disconnect(_controller, scene));
            // Regeneration must not treat the disconnected choice as a new link request.
            SelectedLipSyncChoice.Value = null;
            RefreshLipSyncStatus();
            Message.Value = "口パクの連携を解除しました。";
        }
        catch (Exception ex) { Message.Value = ex.Message; }
    }

    private IEnumerable<ObjectTemplateItem> LoadTemplates() => (_loadTemplates ?? _editorTemplates)?.Invoke() ?? [];
}
