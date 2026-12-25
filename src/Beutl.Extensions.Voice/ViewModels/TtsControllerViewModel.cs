using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Operators;
using Beutl.Extensions.Voice.Services;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Extensions.Voice.ViewModels;

public partial class TtsControllerViewModel : VoiceEditorViewModel, IPropertyEditorContext
{
    private readonly TtsController _controller;
    private readonly ILogger _logger = Log.CreateLogger<TtsControllerViewModel>();
    private HistoryManager? _history;
    private EditorConfig? _editorConfig;
    private DecoderRegistry? _decoders;
    protected override DecoderRegistry? Decoders => _decoders;
    private CancellationTokenSource? _regenerationCancellation;
    private bool _writingDraft;

    public TtsControllerViewModel(IPropertyEditorContext inner, PropertyEditorExtension extension, TtsController controller)
        : this(inner, extension, controller, null) { }

    internal TtsControllerViewModel(IPropertyEditorContext inner, PropertyEditorExtension extension, TtsController controller,
        Func<IEnumerable<ObjectTemplateItem>>? templates)
    {
        Inner = inner;
        Extension = extension;
        _controller = controller;
        _loadTemplates = templates;
        _lipSyncHistory.AddTo(_subscriptions);
        InitializeLipSync();
        SelectedPreset.Subscribe(value => HasSelectedPreset.Value = value != null).AddTo(_subscriptions);
        controller.AppliedPreset.GetObservable().Subscribe(preset =>
        {
            RefreshDetails();
            RefreshLipSyncChoices();
            // Applying a preset brings its saved character into the picker; linking still needs 連携 or 再生成.
            if (preset?.LipSync is { } lipSync)
                SelectedLipSyncChoice.Value = LipSyncChoices.Value.FirstOrDefault(x => x.Preset == lipSync);
        }).AddTo(_subscriptions);
        controller.Draft.GetObservable().Subscribe(_ => RefreshDetails()).AddTo(_subscriptions);
        controller.Generation.GetObservable().Subscribe(_ => RefreshDetails()).AddTo(_subscriptions);
        controller.Text.GetObservable().Subscribe(_ => RefreshDetails()).AddTo(_subscriptions);
        controller.LipSyncGroupId.GetObservable().Subscribe(_ => RefreshLipSyncStatus()).AddTo(_subscriptions);
        Edited += SaveDraft;
        EditCompleted += () => _history?.Commit();
        RefreshPresets();
    }

    public IPropertyEditorContext Inner { get; }
    public PropertyEditorExtension Extension { get; }

    public ReactivePropertySlim<VoicePreset[]> Presets { get; } = new([]);
    public ReactivePropertySlim<VoicePreset?> SelectedPreset { get; } = new();
    public ReactivePropertySlim<bool> HasSelectedPreset { get; } = new();
    public ReactivePropertySlim<bool> HasSettings { get; } = new();
    public ReactivePropertySlim<bool> HasEditor { get; } = new();
    public ReactivePropertySlim<string> GenerationSettings { get; } = new("");

    public void RefreshPresets()
    {
        var id = SelectedPreset.Value?.Id ?? _controller.AppliedPreset.Value?.Id ?? _controller.Generation.Value?.PresetId;
        try
        {
            Presets.Value = VoicePresetStore.Load(VoicePresetStore.GlobalPath);
            SelectedPreset.Value = Presets.Value.FirstOrDefault(x => x.Id == id);
            Message.Value = "";
        }
        catch (Exception ex)
        {
            Message.Value = $"プリセットを読み込めませんでした: {ex.Message}";
        }
    }

    public void ApplyPreset()
    {
        if (IsGenerating.Value || _disposed || SelectedPreset.Value is not { } preset) return;
        try
        {
            GetEditableTarget();
            var draft = new VoiceGeneration
            {
                Text = _controller.Text.Value, Settings = preset.Settings, PresetId = preset.Id, PresetName = preset.Name,
                AudioQueryJson = CaptureStoredSettings()?.UsesSameVoice(preset.Settings) == true ? SerializeQuery() : ""
            };
            _history!.ExecuteInTransaction(() =>
            {
                _controller.AppliedPreset.Value = preset;
                _controller.Draft.Value = draft;
            });
            Message.Value = preset.LipSync != null && PsdLipSyncPresets.CanRestore(preset.LipSync)
                ? "プリセットを適用しました。「再生成」で音声と立ち絵に反映します。"
                : "プリセットを適用しました。「再生成」で音声に反映します。";
        }
        catch (Exception ex)
        {
            Message.Value = ex.Message;
        }
    }

    private void RefreshDetails()
    {
        var generation = _controller.Generation.Value;
        var draft = _controller.Draft.Value;
        var settings = draft?.Settings ?? _controller.AppliedPreset.Value?.Settings ?? generation?.Settings;
        HasSettings.Value = !string.IsNullOrEmpty(settings?.SpeakerUuid);
        GenerationSettings.Value = generation == null ? "生成時の設定が保存されていません。"
            : $"プリセット: {generation.PresetName ?? "なし"}\n{generation.Settings.Describe()}\n本文: {generation.Text}";
        if (_writingDraft) return;
        // Editing text invalidates the visible query, but Undo can restore its saved accents.
        var query = new[] { draft, generation }.FirstOrDefault(x => x != null && settings != null
            && x.Text == _controller.Text.Value && x.Settings.UsesSameVoice(settings));
        RestoreState(_controller.Text.Value, settings, query?.AudioQueryJson);
    }

    private void SaveDraft()
    {
        if (_disposed) return;
        try
        {
            GetEditableTarget();
            var settings = CaptureDraftSettings();
            _writingDraft = true;
            _controller.Draft.Value = new VoiceGeneration
            {
                Text = _controller.Text.Value, Settings = settings, AudioQueryJson = SerializeQuery(),
                PresetId = _controller.AppliedPreset.Value?.Id ?? _controller.Generation.Value?.PresetId,
                PresetName = _controller.AppliedPreset.Value?.Name ?? _controller.Generation.Value?.PresetName
            };
        }
        catch (Exception ex)
        {
            _writingDraft = false;
            RefreshDetails();
            Message.Value = ex.Message;
        }
        finally { _writingDraft = false; }
    }

    public override Task CreateQuery()
    {
        try
        {
            GetEditableTarget();
            _history!.Commit();
            return base.CreateQuery();
        }
        catch (Exception ex)
        {
            Message.Value = ex.Message;
            return Task.CompletedTask;
        }
    }

    private (Element Element, Scene Scene) GetEditableTarget()
    {
        var element = _controller.FindHierarchicalParent<Element>();
        var scene = element?.FindHierarchicalParent<Scene>();
        if (_history == null || element == null || scene == null || !element.Objects.Contains(_controller))
            throw new InvalidOperationException("編集する読み上げ要素が見つかりません。");
        if (scene.IsElementLocked(element))
            throw new InvalidOperationException("読み上げ要素またはレイヤーがロックされています。");
        return (element, scene);
    }

    public async Task Regenerate()
    {
        if (IsGenerating.Value || _disposed) return;
        IsGenerating.Value = true;
        Message.Value = "";
        using var cancellation = new CancellationTokenSource();
        _regenerationCancellation = cancellation;
        try
        {
            var (_, scene) = GetEditableTarget();
            var preset = _controller.AppliedPreset.Value;
            var generation = _controller.Generation.Value;
            var settings = CaptureStoredSettings()
                ?? throw new InvalidOperationException("話者を選ぶか、声のプリセットを適用してください。");
            var request = new VoiceGeneration
            {
                Text = _controller.Text.Value, Settings = settings,
                PresetId = preset?.Id ?? generation?.PresetId, PresetName = preset?.Name ?? generation?.PresetName
            };
            // A chosen character is applied together with the new audio, in the same undo transaction.
            var character = SelectedLipSyncChoice.Value;
            var lipSyncPreset = character?.Preset;
            bool characterUnavailable = false;
            if (lipSyncPreset == null && character?.Id is { } id)
            {
                try { lipSyncPreset = PsdLipSyncPresets.Capture(LoadTemplates(), id); }
                catch (InvalidOperationException)
                {
                    // The template can disappear while the picker still holds it; keep regeneration audio-only.
                    characterUnavailable = true;
                    SelectedLipSyncChoice.Value = null;
                }
            }
            // A saved character that cannot be restored (for example, PsdTachie is not installed) must not block audio.
            if (lipSyncPreset != null && character?.Target == null && !PsdLipSyncPresets.CanRestore(lipSyncPreset))
            {
                lipSyncPreset = null;
                characterUnavailable = true;
            }
            var lipSyncTarget = character?.Target;
            bool createNew = CreateNewLipSyncCharacter && lipSyncPreset != null;
            Guid lipSyncGroup = _controller.LipSyncGroupId.Value;
            Action? updateLipSync = lipSyncTarget != null || lipSyncPreset != null
                ? () =>
                {
                    if (lipSyncTarget != null) PsdLipSync.Connect(_controller, lipSyncTarget);
                    else PsdLipSyncPresets.Connect(scene, [(_controller, lipSyncPreset!)],
                        VoicePlacement.AutoAdjustsDuration(_editorConfig), createNewCharacter: createNew);
                }
                : null;
            await VoiceRegenerationService.RegenerateAsync(_controller, request, CopyCurrentQuery(),
                () =>
                {
                    var (_, current) = GetEditableTarget();
                    return (current, _history!);
                }, cancellation.Token,
                autoAdjustDuration: VoicePlacement.AutoAdjustsDuration(_editorConfig),
                updateLipSync: updateLipSync,
                expectedLipSyncGroup: lipSyncGroup);
            // Creating happens once; the next regeneration reuses the character it made.
            if (createNew) CreateNewLipSyncCharacter = false;
            Message.Value = characterUnavailable
                ? "選択した立ち絵を使用できないため、音声のみ再生成しました。"
                : "音声を再生成しました。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to regenerate TTS");
            Message.Value = $"再生成できませんでした: {ex.Message}";
        }
        finally
        {
            _regenerationCancellation = null;
            IsGenerating.Value = false;
        }
    }

    public override void Dispose()
    {
        _regenerationCancellation?.Cancel();
        base.Dispose();
        Inner.Dispose();
    }

    public void WriteToJson(JsonObject json)
    {
        Inner.WriteToJson(json);
    }

    public void ReadFromJson(JsonObject json)
    {
        Inner.ReadFromJson(json);
    }

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
        visitor.Visit(this);
        Inner.Accept(visitor);
        if (visitor is IServiceProvider services)
        {
            _history = services.GetService(typeof(HistoryManager)) as HistoryManager;
            // The target expressions and the group can replay in either order during Undo/Redo.
            _lipSyncHistory.Disposable = _history?.StateChanged.Subscribe(_ => RefreshLipSyncStatus());
            HasEditor.Value = _history != null;
            _editorConfig = (services.GetService(typeof(GlobalConfiguration)) as GlobalConfiguration)?.EditorConfig;
            _decoders = services.GetService(typeof(DecoderRegistry)) as DecoderRegistry;
            _editorTemplates = VoiceTemplates.Loader(services);
            RefreshLipSyncStatus();
            RefreshLipSyncChoices();
        }
    }
}
