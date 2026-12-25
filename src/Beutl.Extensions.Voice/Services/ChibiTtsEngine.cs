using System.Text.Json;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services.Chibi;

namespace Beutl.Extensions.Voice.Services;

// chibi-tts, which this extension speaks itself, without another application or a native library, from model files that it
// downloads when the user asks to use it.
internal static class ChibiTtsEngine
{
    public const string Name = "Chibi-TTS";
    public const string NotInstalled = "Chibi-TTSのモデルがありません。「設定」の「音声エンジンを探す」からダウンロードしてください。";

    private const string VoiceModel = "chibi-tts-int8.gguf", ReadingModel = "chibi-yomi-int8.gguf", Words = "words.tsv";
    private static readonly object s_lock = new();
    private static (string Key, ChibiSpeaker Speaker)? s_loaded;

    // The files, revisions and hashes that chibi-runtime 0.6.0 was released with.
    internal static EngineFile[] Sources { get; set; } =
    [
        new(VoiceModel, "https://huggingface.co/simulacra-inc/chibi-tts/resolve/f1d97065f3bd87586e2af41aef24e9acc8569c95/chibi-runtime/chibi-tts-int8.gguf",
            5050656, "38b778d93e4defa6567f4ecf976be129b7e39ae456b16996d4a2fe670a248b66"),
        new(ReadingModel, "https://huggingface.co/simulacra-inc/chibi-yomi/resolve/d76d99c3c193db5bdd3086cb1723e80fb70749fd/chibi-runtime/chibi-yomi-int8.gguf",
            11232544, "340682bf27f951d72f36e963c93589c1267a05eaee698f82f9c539dc345feebc"),
        new(Words, "https://huggingface.co/simulacra-inc/chibi-yomi/resolve/d76d99c3c193db5bdd3086cb1723e80fb70749fd/words.tsv",
            193974, "81fe65501b38d1428b8b23b721163d4cd80a2add9789f30fa1b66f799c0e5c3e")
    ];

    // Accents are taken with the readings; the voice model decides the pitch of each mora itself.
    public static VoiceEngineCapabilities Capabilities { get; } = new() { EditPitch = false };

    public static string ModelDirectory => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "chibi-tts");
    public static bool IsInstalled => Sources.All(source => source.IsIn(ModelDirectory));

    private static string PathOf(string name) => Path.Combine(ModelDirectory, name);

    internal static VoiceEngineConnection? Registered() => VoiceEngineStore.Load().FirstOrDefault(connection => connection.IsChibiTts);

    // Downloads what is missing or damaged, and gives the engine to register. `report` gets the fraction downloaded.
    public static async Task<VoiceEngineConnection> InstallAsync(Action<double> report, CancellationToken cancellationToken)
    {
        long done = 0;
        double total = Sources.Sum(source => source.Size);
        foreach (var source in Sources)
        {
            await source.DownloadAsync(ModelDirectory, received => report((done + received) / total), cancellationToken);
            report((done += source.Size) / total);
        }
        return Discover(Registered());
    }

    public static VoiceEngineConnection Discover(VoiceEngineConnection? registered = null)
    {
        var speaker = Load();
        return new()
        {
            Id = VoiceSettings.ChibiTtsEngineId, Name = string.IsNullOrWhiteSpace(registered?.Name) ? Name : registered.Name,
            ApplicationPath = ModelDirectory, Version = speaker.Version, Capabilities = Capabilities,
            Voices = speaker.Voices.Select(voice => new VoiceMetadata
            {
                Name = voice, SpeakerUuid = voice, Version = speaker.Version, Styles = [new() { Id = 0, Name = "ノーマル" }]
            }).ToArray()
        };
    }

    // The models stay loaded once they were used.
    private static ChibiSpeaker Load()
    {
        lock (s_lock)
        {
            string key = ModelDirectory + "\n" + string.Join('\n', Sources.Select(source => source.Sha256));
            if (s_loaded is { } loaded && loaded.Key == key) return loaded.Speaker;
            if (!Sources.All(source => source.IsIntactIn(ModelDirectory))) throw new InvalidOperationException(NotInstalled);
            var speaker = new ChibiSpeaker(File.ReadAllBytes(PathOf(VoiceModel)), File.ReadAllBytes(PathOf(ReadingModel)), File.ReadAllText(PathOf(Words)));
            s_loaded = (key, speaker);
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
