using System.Text.Json;
using Beutl.Audio.Effects;
using Beutl.Extensions.Voice.Models;
using Beutl.ProjectSystem;
using VoicevoxCoreSharp.Core.Enum;
using VoicevoxCoreSharp.Core.Struct;

namespace Beutl.Extensions.Voice.Services;

// Query and Json are empty for an engine that reads the text itself without an editable query. Resampling is how speech
// at an engine's own rate is converted to the scene's, on the timeline and in the preview alike.
internal sealed record VoiceSynthesisResult(byte[] Wave, AudioQueryModel? Query, string Json, VoiceSettings Settings,
    ResamplingMethod? Resampling = null);

internal static class VoiceSynthesisService
{
    internal const string NoIrodoriAnalysis = "Irodori-TTSは読みとアクセントの解析に対応していません。";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static string GetOutputDirectory(Scene scene)
    {
        var uri = scene.FindHierarchicalParent<Project>()?.Uri ?? scene.Uri;
        if (uri is not { IsFile: true })
            throw new InvalidOperationException("先にプロジェクトまたはシーンを保存してください。");
        return Path.Combine(Path.GetDirectoryName(uri.LocalPath)!, "resources", "tts");
    }

    public static Task<AudioQueryModel> CreateQueryAsync(string text, VoiceSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (settings.IsAquesTalkPlayer) return Task.Run(() => AnalyzeAccents(text), cancellationToken);
        if (settings.IsChibiTts) return Task.Run(() => ChibiTtsEngine.CreateQuery(text), cancellationToken);
        if (settings.IsLocalIrodoriTts) throw new NotSupportedException(NoIrodoriAnalysis);
        if (settings.EngineId != VoiceSettings.CoreEngineId)
            return HttpVoiceEngine.CreateQueryAsync(text, settings, cancellationToken);
        return Task.Run(() => CreateCoreQuery(text, settings), cancellationToken);
    }

    // AquesTalkPlayer reads the text itself, or with VOICEVOX's analysis on, the analysis given or one made here. Starting
    // the app and writing its preset file stay off the caller's thread, as Core's synthesis does.
    public static Task<VoiceSynthesisResult> SynthesizeAsync(string text, VoiceSettings settings, AudioQueryModel? query,
        CancellationToken cancellationToken = default)
    {
        if (settings.IsAquesTalkPlayer)
            return Task.Run(() => AquesTalkPlayerEngine.SynthesizeAsync(text, settings,
                settings.AnalyzeWithVoiceVox ? query ?? AnalyzeAccents(text) : null, cancellationToken), cancellationToken);
        if (settings.IsChibiTts) return Task.Run(() => ChibiTtsEngine.Synthesize(text, settings, query), cancellationToken);
        if (settings.IsLocalIrodoriTts)
            return Task.Run(() => IrodoriTtsEngine.SynthesizeAsync(text, settings, cancellationToken), cancellationToken);
        if (settings.EngineId != VoiceSettings.CoreEngineId)
            return HttpVoiceEngine.SynthesizeAsync(text, settings, query, cancellationToken);
        return Task.Run(() => SynthesizeCore(text, settings, query), cancellationToken);
    }

    public static Task<List<AccentPhraseModel>> ReplaceMoraPitchAsync(List<AccentPhraseModel> phrases,
        VoiceSettings settings, CancellationToken cancellationToken = default)
    {
        // AquesTalkPlayer and Chibi-TTS take the accents without pitches, which stay as they are.
        if (settings.IsAquesTalkPlayer || settings.IsChibiTts) return Task.FromResult(phrases);
        if (settings.EngineId != VoiceSettings.CoreEngineId)
            return HttpVoiceEngine.ReplaceMoraPitchAsync(phrases, settings, cancellationToken);
        return Task.Run(() =>
        {
            var (loader, _) = ResolveVoice(settings);
            var result = loader.RequireSynthesizer().ReplaceMoraPitch(JsonSerializer.Serialize(phrases, JsonOptions),
                checked((uint)settings.StyleId), out var json);
            if (result != ResultCode.RESULT_OK) throw new InvalidOperationException(result.ToMessage());
            return JsonSerializer.Deserialize<List<AccentPhraseModel>>(json!, JsonOptions)
                ?? throw new JsonException("VOICEVOXの応答を解析できませんでした。");
        }, cancellationToken);
    }

    // A registered engine's voices as the engine has them now: AquesTalkPlayer's presets, those of Chibi-TTS's model, the
    // recordings Irodori-TTS imitates or an HTTP engine's speakers.
    public static Task<VoiceEngineConnection> DiscoverAsync(VoiceEngineConnection connection,
        CancellationToken cancellationToken = default) => connection.IsAquesTalkPlayer
        ? Task.Run(() => AquesTalkPlayerEngine.Discover(connection.ApplicationPath, connection), cancellationToken)
        : connection.IsChibiTts ? Task.Run(() => ChibiTtsEngine.Discover(connection), cancellationToken)
        : connection.IsLocalIrodoriTts ? Task.Run(() => IrodoriTtsEngine.Discover(connection), cancellationToken)
        : HttpVoiceEngine.DiscoverAsync(connection, cancellationToken);

    private static AudioQueryModel CreateCoreQuery(string text, VoiceSettings settings)
    {
        var (loader, _) = ResolveVoice(settings);
        return CreateQuery(loader, text, checked((uint)settings.StyleId));
    }

    private static VoiceSynthesisResult SynthesizeCore(
        string text, VoiceSettings settings, AudioQueryModel? query)
    {
        var (loader, resolved) = ResolveVoice(settings);
        query ??= CreateQuery(loader, text, checked((uint)resolved.StyleId));
        resolved.ApplyTo(query);
        string json = JsonSerializer.Serialize(query, JsonOptions);
        var result = loader.RequireSynthesizer().Synthesis(json, checked((uint)resolved.StyleId), SynthesisOptions.Default(), out _, out var wave);
        if (result != ResultCode.RESULT_OK || wave == null) throw new InvalidOperationException(result.ToMessage());
        return new(wave, query, json, resolved);
    }

    // AquesTalkPlayer takes only the readings and accents of VOICEVOX's text analysis, which needs no voice model and
    // leaves the pitches and lengths empty.
    private static AudioQueryModel AnalyzeAccents(string text)
    {
        if (TtsLoader.VoiceVoxLoader.Value is not { IsLoaded: true, OpenJtalk: { } openJtalk })
            throw new InvalidOperationException(AquesTalkPlayerEngine.AnalysisNeedsCore);
        var result = openJtalk.Analyze(text, out var json);
        if (result != ResultCode.RESULT_OK) throw new InvalidOperationException(result.ToMessage());
        return new AudioQueryModel
        {
            AccentPhrases = JsonSerializer.Deserialize<List<AccentPhraseModel>>(json!, JsonOptions)
                ?? throw new JsonException("VOICEVOXの応答を解析できませんでした。")
        };
    }

    private static (VoiceVoxLoader Loader, VoiceSettings Settings) ResolveVoice(VoiceSettings settings)
    {
        var loader = TtsLoader.VoiceVoxLoader.Value;
        if (loader?.IsLoaded != true || loader.Synthesizer == null)
            throw new InvalidOperationException("VOICEVOXの音声モデルを利用できません。");
        var voice = settings.EngineId == VoiceSettings.CoreEngineId
            ? loader.VoiceSets.SelectMany(x => x.Metadata).FirstOrDefault(x =>
                x.SpeakerUuid == settings.SpeakerUuid && x.Styles.Any(s => s.Id == settings.StyleId))
            : null;
        var style = voice?.Styles.FirstOrDefault(x => x.Id == settings.StyleId);
        if (voice == null || style == null)
            throw new InvalidOperationException($"保存された声が見つかりません: {settings.SpeakerName} / {settings.StyleName}。別のプリセットを適用してください。");
        if (!loader.EnsureVoiceModelLoaded(checked((uint)settings.StyleId)))
            throw new InvalidOperationException("VOICEVOXの音声モデルを読み込めませんでした。");
        return (loader, settings with { SpeakerName = voice.Name, StyleName = style.Name, ModelVersion = voice.Version });
    }

    private static AudioQueryModel CreateQuery(VoiceVoxLoader loader, string text, uint styleId)
    {
        var result = loader.RequireSynthesizer().CreateAudioQuery(text, styleId, out var json);
        if (result != ResultCode.RESULT_OK) throw new InvalidOperationException(result.ToMessage());
        return JsonSerializer.Deserialize<AudioQueryModel>(json!, JsonOptions)
            ?? throw new JsonException("VOICEVOXの応答を解析できませんでした。");
    }
}
