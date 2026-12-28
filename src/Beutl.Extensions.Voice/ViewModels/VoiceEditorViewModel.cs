using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using Avalonia.Threading;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Extensions.Voice.ViewModels;

// Shared editing behavior for new speech and an existing TtsController.
public partial class VoiceEditorViewModel : IDisposable
{
    protected readonly CompositeDisposable _subscriptions = new();
    protected readonly TaskCompletionSource _initTcs = new();
    protected bool _disposed;
    private bool _updating;
    private VoiceSettings? _unavailableSettings;
    private CancellationTokenSource? _accentRequest;
    private int _dictionaryRevision;

    public VoiceEditorViewModel()
    {
        InitializeEngines();
        // AquesTalkPlayer takes accents only from VOICEVOX's analysis.
        CanEditAccent = EngineCapabilities.CombineLatest(IsAquesTalkPlayer, AquesTalkAnalyzeWithVoiceVox,
                (capabilities, aquesTalkPlayer, analyze) => capabilities.EditAccent && (!aquesTalkPlayer || analyze))
            .ToReadOnlyReactivePropertySlim().AddTo(_subscriptions);
        VoiceDictionaryService.Changed += OnDictionaryChanged;
        Disposable.Create(() => VoiceDictionaryService.Changed -= OnDictionaryChanged).AddTo(_subscriptions);
        Text.Subscribe(_ => { if (!_updating) InvalidateQuery(); }).AddTo(_subscriptions);
        SelectedVoice.Subscribe(voice =>
        {
            CanDescribeVoice.Value = voice?.AcceptsVoiceCaption == true;
            CanDeleteReference.Value = CanAddReference.Value && voice is { SpeakerUuid: not IrodoriTtsEngine.NoReferenceVoice };
            // The style choices change before a style is chosen from them: a style missing from the choices would be
            // cleared by the selector.
            if (_updating)
            {
                Styles.Value = voice?.Styles ?? [];
                return;
            }
            _unavailableSettings = null;
            UpdateSilently(() =>
            {
                Styles.Value = voice?.Styles ?? [];
                if (voice?.Styles.Contains(SelectedStyle.Value!) != true)
                    SelectedStyle.Value = voice?.Styles.FirstOrDefault();
                // Choosing an AquesTalkPlayer preset starts from its values, as choosing it in the app does.
                if (IsAquesTalkPlayer.Value) ShowAquesTalkPlayerVoice(voice?.AquesTalkPlayer);
            });
            InvalidateQuery();
            Edited?.Invoke();
            ConfirmEdit();
        }).AddTo(_subscriptions);
        SelectedStyle.Subscribe(_ =>
        {
            if (_updating) return;
            InvalidateQuery();
            Edited?.Invoke();
            ConfirmEdit();
        }).AddTo(_subscriptions);
        SubscribeTuning(() => { if (!_updating) Edited?.Invoke(); });
        AudioQuery.Subscribe(query =>
        {
            _accentRequest?.Cancel();
            HasAudioQuery.Value = query != null;
        }).AddTo(_subscriptions);
        TtsLoader.VoiceVoxLoader.Subscribe(async loader =>
        {
            if (loader == null) return;
            await loader.InitializationTcs.Task;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_disposed && ReferenceEquals(loader, TtsLoader.VoiceVoxLoader.Value))
                {
                    OnLoaded();
                    _initTcs.TrySetResult();
                }
            });
        }).AddTo(_subscriptions);
    }

    public ReactivePropertySlim<string> Text { get; } = new("");
    public ReactivePropertySlim<VoiceMetadata[]> Voice { get; } = new([]);
    public ReactivePropertySlim<VoiceMetadata?> SelectedVoice { get; } = new();
    public ReactivePropertySlim<VoiceStyle[]> Styles { get; } = new([]);
    public ReactivePropertySlim<VoiceStyle?> SelectedStyle { get; } = new();
    public ReactivePropertySlim<bool> IsGenerating { get; } = new();
    public ReactivePropertySlim<bool> IsEnabled { get; } = new();
    public ReactivePropertySlim<bool> IsVoiceVoxInstalled { get; } = new(true);
    public ReactivePropertySlim<AudioQueryModel?> AudioQuery { get; } = new();
    public ReactivePropertySlim<bool> HasAudioQuery { get; } = new();
    public ReadOnlyReactivePropertySlim<bool> CanEditAccent { get; }
    public ReactivePropertySlim<double> SpeedScale { get; } = new(1);
    public ReactivePropertySlim<double> PitchScale { get; } = new();
    public ReactivePropertySlim<double> IntonationScale { get; } = new(1);
    public ReactivePropertySlim<double> VolumeScale { get; } = new(1);
    public ReactivePropertySlim<double> PrePhonemeLength { get; } = new(0.1);
    public ReactivePropertySlim<double> PostPhonemeLength { get; } = new(0.1);
    public ReactivePropertySlim<double> TempoDynamicsScale { get; } = new(1);
    public ReactivePropertySlim<string> Message { get; } = new("");
    public ReactivePropertySlim<string> DictionaryNotice { get; } = new("");
    protected event Action? Edited;
    protected event Action? EditCompleted;

    public void ConfirmEdit() => EditCompleted?.Invoke();

    // Every value of the tuning section, for what has to follow a change to any of them.
    protected void SubscribeTuning(Action changed)
    {
        foreach (var property in new[]
                 {
                     SpeedScale, PitchScale, IntonationScale, VolumeScale, PrePhonemeLength, PostPhonemeLength, TempoDynamicsScale,
                     AquesTalkSpeed, AquesTalkVolume, AquesTalkHeight, AquesTalkAccent, AquesTalkQuality, AquesTalkFrequencyScale
                 })
            property.Subscribe(_ => changed()).AddTo(_subscriptions);
        foreach (var option in new[] { AquesTalkFlatReading, AquesTalkAnalyzeWithVoiceVox })
            option.Subscribe(_ => changed()).AddTo(_subscriptions);
        foreach (var caption in new[] { IrodoriStyleCaption, IrodoriVoiceCaption })
            caption.Subscribe(_ => changed()).AddTo(_subscriptions);
        IrodoriSeed.Subscribe(_ => changed()).AddTo(_subscriptions);
    }

    public void OnLoaded() => LoadCoreMetadata(restoreSettings: true);

    private void LoadCoreMetadata(bool restoreSettings)
    {
        try
        {
            var loader = TtsLoader.VoiceVoxLoader.Value;
            IsVoiceVoxInstalled.Value = loader?.IsInstalled == true;
            if (IsExternalEngine.Value) return;
            IsEnabled.Value = loader?.IsLoaded == true;
            if (loader?.IsLoaded != true) return;
            var previous = restoreSettings ? CaptureStoredSettings() : null;
            var query = AudioQuery.Value;
            UpdateSilently(() =>
            {
                Voice.Value = loader.GetVoices();
                if (previous != null) ApplySettings(previous, report: false);
                // Replacing the choices temporarily clears ComboBox selections, not the analyzed voice.
                AudioQuery.Value = query;
            });
        }
        catch (Exception ex) { Message.Value = $"VOICEVOXの初期化に失敗しました: {ex.Message}"; }
    }

    protected VoiceSettings? CaptureSettings()
    {
        var voice = SelectedVoice.Value;
        var style = SelectedStyle.Value;
        if (voice == null || style == null || !voice.Styles.Contains(style)) return null;
        return WithTuning(SelectedEngineSettings() with
        {
            SpeakerUuid = voice.SpeakerUuid, SpeakerName = voice.Name, StyleId = style.Id,
            StyleName = style.Name, ModelVersion = voice.Version
        });
    }

    protected VoiceSettings? CaptureStoredSettings() => CaptureSettings()
        ?? (_unavailableSettings == null ? null : WithTuning(_unavailableSettings));

    // Tuning can be edited and saved before a voice has been selected.
    protected VoiceSettings CaptureDraftSettings() => CaptureStoredSettings() ?? WithTuning(SelectedEngineSettings());

    // The sliders an engine hides keep their values for the next engine, but are saved only with the engine they suit.
    private VoiceSettings WithTuning(VoiceSettings settings) => (settings with
    {
        SpeedScale = SpeedScale.Value, PitchScale = PitchScale.Value, IntonationScale = IntonationScale.Value,
        VolumeScale = VolumeScale.Value, PrePhonemeLength = PrePhonemeLength.Value, PostPhonemeLength = PostPhonemeLength.Value,
        TempoDynamicsScale = EngineCapabilities.Value.TempoDynamics ? TempoDynamicsScale.Value : settings.TempoDynamicsScale,
        AquesTalkPlayerVoice = CaptureAquesTalkPlayerVoice(), AnalyzeWithVoiceVox = AquesTalkAnalyzeWithVoiceVox.Value,
        Irodori = CaptureIrodoriVoice()
    }).WithSupportedTuning();

    protected bool ApplySettings(VoiceSettings settings, bool report = true)
    {
        bool sameVoice = CaptureStoredSettings()?.UsesSameVoice(settings) == true;
        VoiceMetadata? voice = null;
        VoiceStyle? style = null;
        UpdateSilently(() =>
        {
            if (SelectedEngine.Value?.Id != settings.EngineId)
                UseEngine(FindEngine(settings));
            voice = Voice.Value.FirstOrDefault(x => x.SpeakerUuid == settings.SpeakerUuid);
            style = voice?.Styles.FirstOrDefault(x => x.Id == settings.StyleId);
            SelectedVoice.Value = voice;
            SelectedStyle.Value = style;
            SpeedScale.Value = settings.SpeedScale;
            PitchScale.Value = settings.PitchScale;
            IntonationScale.Value = settings.IntonationScale;
            VolumeScale.Value = settings.VolumeScale;
            PrePhonemeLength.Value = settings.PrePhonemeLength;
            PostPhonemeLength.Value = settings.PostPhonemeLength;
            TempoDynamicsScale.Value = settings.TempoDynamicsScale ?? 1;
            // Saved values win over the preset's, which the app may have changed since.
            if (settings.IsAquesTalkPlayer)
            {
                ShowAquesTalkPlayerVoice(settings.AquesTalkPlayerVoice ?? voice?.AquesTalkPlayer);
                AquesTalkAnalyzeWithVoiceVox.Value = settings.AnalyzeWithVoiceVox;
            }
            if (settings.Irodori is { } irodori) ShowIrodoriVoice(irodori);
            _unavailableSettings = style == null && !string.IsNullOrEmpty(settings.SpeakerUuid) ? settings : null;
        });
        if (!sameVoice) InvalidateQuery();
        if (report)
            Message.Value = style == null
                ? $"保存された声が見つかりません: {settings.EngineName} / {settings.SpeakerName} / {settings.StyleName}。接続先を再読み込みするか、話者を選び直してください。"
                : voice!.Version != settings.ModelVersion
                    ? $"モデルのバージョンが異なります（保存時 {settings.ModelVersion} → 現在 {voice.Version}）。"
                    : "声の設定を適用しました。";
        return style != null;
    }

    protected void RestoreState(string text, VoiceSettings? settings, string? queryJson)
    {
        UpdateSilently(() =>
        {
            Text.Value = text;
            ApplySettings(settings ?? new VoiceSettings(), report: false);
            if (settings == null) _unavailableSettings = null;
            AudioQuery.Value = null;
            if (!string.IsNullOrEmpty(queryJson))
            {
                try { AudioQuery.Value = JsonSerializer.Deserialize<AudioQueryModel>(queryJson); }
                catch (JsonException) { /* Older snapshots can be analyzed again. */ }
            }
        });
    }

    private void UpdateSilently(Action update)
    {
        bool previous = _updating;
        _updating = true;
        try { update(); }
        finally { _updating = previous; }
    }

    private void InvalidateQuery()
    {
        AudioQuery.Value = null;
        DictionaryNotice.Value = "";
    }

    private void OnDictionaryChanged(string engineId)
    {
        void Notify()
        {
            if (_disposed || SelectedEngine.Value?.Id != engineId) return;
            _dictionaryRevision++;
            if (AudioQuery.Value != null)
                DictionaryNotice.Value = "「テキストを解析」で辞書を反映できます。";
        }
        if (Dispatcher.UIThread.CheckAccess()) Notify();
        else Dispatcher.UIThread.Post(Notify);
    }

    protected (string Text, VoiceSettings Settings)? CaptureRequest()
    {
        if (string.IsNullOrWhiteSpace(Text.Value)) { Message.Value = "テキストを入力してください。"; return null; }
        if (CaptureSettings() is not { } settings) { Message.Value = "話者とスタイルを選択してください。"; return null; }
        return (Text.Value, settings);
    }

    public virtual async Task CreateQuery()
    {
        if (_disposed || IsGenerating.Value || CaptureRequest() is not { } request) return;
        IsGenerating.Value = true;
        Message.Value = "";
        int dictionaryRevision = _dictionaryRevision;
        try
        {
            var query = await VoiceSynthesisService.CreateQueryAsync(request.Text, request.Settings);
            PublishQuery(request.Text, request.Settings, query);
            if (dictionaryRevision == _dictionaryRevision && ReferenceEquals(AudioQuery.Value, query)) DictionaryNotice.Value = "";
        }
        catch (Exception ex) { Message.Value = $"テキストを解析できませんでした: {ex.Message}"; }
        finally { IsGenerating.Value = false; }
    }

    // An engine without a query, such as AquesTalkPlayer, leaves nothing to publish.
    protected void PublishQuery(string text, VoiceSettings settings, AudioQueryModel? query)
    {
        if (query == null || _disposed || Text.Value != text || CaptureSettings()?.UsesSameVoice(settings) != true) return;
        AudioQuery.Value = query;
        Edited?.Invoke();
        ConfirmEdit();
    }

    protected string SerializeQuery() => AudioQuery.Value is { } query
        ? JsonSerializer.Serialize(query, VoiceSynthesisService.JsonOptions) : "";

    protected AudioQueryModel? CopyCurrentQuery() => AudioQuery.Value == null ? null
        : JsonSerializer.Deserialize<AudioQueryModel>(SerializeQuery());

    public void OnAccentPhrasesUpdated()
    {
        AudioQuery.ForceNotify();
        Edited?.Invoke();
        ConfirmEdit();
    }

    public async Task ChangeAccent(int phraseIndex, int accent)
    {
        if (_disposed || IsGenerating.Value || !CanEditAccent.Value
            || AudioQuery.Value is not { } original || CaptureRequest() is not { } request) return;
        if ((uint)phraseIndex >= original.AccentPhrases.Count || accent < 1
            || accent > original.AccentPhrases[phraseIndex].Moras.Count
            || accent == original.AccentPhrases[phraseIndex].Accent) return;
        string originalJson = SerializeQuery();
        var query = JsonSerializer.Deserialize<AudioQueryModel>(originalJson)!;
        query.AccentPhrases[phraseIndex].Accent = accent;
        // Without pitches to follow the accent, the engine has nothing to recalculate.
        if (!EngineCapabilities.Value.EditPitch)
        {
            PublishQuery(request.Text, request.Settings, query);
            return;
        }
        using var cancellation = new CancellationTokenSource();
        _accentRequest = cancellation;
        IsGenerating.Value = true;
        Message.Value = "";
        try
        {
            // Send the phrase context, but retain manual pitches in all other phrases and all durations.
            var phrases = await VoiceSynthesisService.ReplaceMoraPitchAsync(query.AccentPhrases, request.Settings, cancellation.Token);
            if (_disposed || !ReferenceEquals(AudioQuery.Value, original) || SerializeQuery() != originalJson) return;
            var moras = query.AccentPhrases[phraseIndex].Moras;
            if (phrases.Count != query.AccentPhrases.Count || phrases[phraseIndex].Moras.Count != moras.Count)
                throw new JsonException("音声エンジンから異なるモーラ構成が返されました。");
            for (int i = 0; i < moras.Count; i++) moras[i].Pitch = phrases[phraseIndex].Moras[i].Pitch;
            _accentRequest = null;
            PublishQuery(request.Text, request.Settings, query);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { Message.Value = $"アクセントを変更できませんでした: {ex.Message}"; }
        finally
        {
            _accentRequest = null;
            IsGenerating.Value = false;
        }
    }

    public virtual void Dispose()
    {
        _disposed = true;
        _accentRequest?.Cancel();
        _subscriptions.Dispose();
        _initTcs.TrySetResult();
        Edited = null;
        EditCompleted = null;
    }
}
