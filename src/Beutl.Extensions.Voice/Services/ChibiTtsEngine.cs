using System.Text.Json;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services.Chibi;

namespace Beutl.Extensions.Voice.Services;

// chibi-tts, which this extension speaks itself, without another application or a native library, from the model files that
// ChibiTtsComponent installs.
internal static class ChibiTtsEngine
{
    public const string Name = "Chibi-TTS";
    public const string NotInstalled = "Chibi-TTSのモデルがありません。「設定」の「音声エンジンを探す」からダウンロードしてください。";

    private const string VoiceModel = "chibi-tts-int8.gguf", ReadingModel = "chibi-yomi-int8.gguf", Words = "words.tsv";
    private static readonly object s_lock = new();
    private static ((string Path, DateTime Changed) Model, ChibiSpeaker Speaker)? s_loaded;

    // Accents are taken with the readings; the voice model decides the pitch of each mora itself.
    public static VoiceEngineCapabilities Capabilities { get; } = new() { EditPitch = false };

    public static string InstallPath => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "chibi-tts");
    public static bool IsInstalled => new[] { VoiceModel, ReadingModel, Words }.All(name => File.Exists(PathOf(name)));

    private static string PathOf(string name) => Path.Combine(InstallPath, name);

    internal static VoiceEngineConnection? Registered() => VoiceEngineStore.Load().FirstOrDefault(connection => connection.IsChibiTts);

    public static VoiceEngineConnection Discover(VoiceEngineConnection? registered = null)
    {
        var speaker = Load();
        return new()
        {
            Id = VoiceSettings.ChibiTtsEngineId, Name = string.IsNullOrWhiteSpace(registered?.Name) ? Name : registered.Name,
            ApplicationPath = InstallPath, Version = speaker.Version, Capabilities = Capabilities,
            Voices = speaker.Voices.Select(voice => new VoiceMetadata
            {
                Name = voice, SpeakerUuid = voice, Version = speaker.Version, Styles = [new() { Id = 0, Name = "ノーマル" }]
            }).ToArray()
        };
    }

    // The models stay loaded once they were used, until others are installed.
    private static ChibiSpeaker Load()
    {
        lock (s_lock)
        {
            if (!IsInstalled) throw new InvalidOperationException(NotInstalled);
            var model = (PathOf(VoiceModel), File.GetLastWriteTimeUtc(PathOf(VoiceModel)));
            if (s_loaded is { } loaded && loaded.Model == model) return loaded.Speaker;
            var speaker = new ChibiSpeaker(File.ReadAllBytes(PathOf(VoiceModel)), File.ReadAllBytes(PathOf(ReadingModel)), File.ReadAllText(PathOf(Words)));
            s_loaded = (model, speaker);
            return speaker;
        }
    }

    public static AudioQueryModel CreateQuery(string text)
    {
        var speaker = Load();
        var phrases = speaker.Read(text, ChibiUserDictionary.AddTo(speaker.Words));
        if (phrases.Count == 0) throw new InvalidOperationException("Chibi-TTSが読める文字がありません。日本語の文を入力してください。");
        return new() { AccentPhrases = phrases, OutputSamplingRate = speaker.SampleRate };
    }

    public static VoiceSynthesisResult Synthesize(string text, VoiceSettings settings, AudioQueryModel? query)
    {
        var speaker = Load();
        int voice = Array.IndexOf(speaker.Voices, settings.SpeakerUuid);
        if (voice < 0) throw new InvalidOperationException($"Chibi-TTSに声が見つかりません: {settings.SpeakerName}。話者を選び直してください。");
        query ??= CreateQuery(text);
        settings.ApplyTo(query, Capabilities);
        // VOICEVOX multiplies the logarithm of the pitch, about 5.3 at chibi-tts's reference of 200 Hz, by 2 to this power.
        double pitchShift = Math.Log(200) * (Math.Pow(2, query.PitchScale) - 1);
        var samples = speaker.Speak(query.AccentPhrases, voice, (float)Math.Clamp(query.SpeedScale, 0.25, 4), (float)pitchShift,
            (float)Math.Clamp(query.IntonationScale, 0, 3), (float)Math.Max(query.VolumeScale, 0));
        byte[] wave = VoiceWave.AdjustNoisySilence(VoiceWave.Create(samples, speaker.SampleRate), query.PrePhonemeLength, query.PostPhonemeLength);
        return new(wave, query, JsonSerializer.Serialize(query, VoiceSynthesisService.JsonOptions), settings.WithSupportedTuning() with
        {
            EngineName = Registered()?.Name ?? Name, EngineUuid = "", EngineVersion = speaker.Version, SpeakerName = settings.SpeakerUuid,
            StyleName = "ノーマル", ModelVersion = speaker.Version
        });
    }
}
