using System.Text.Json.Nodes;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;

namespace Beutl.Extensions.Voice.Services;

// Irodori-TTS v5 (https://github.com/Aratako/Irodori-TTS) on this computer's GPU, or its CPU without one, by speech.cpp
// (https://github.com/nyosegawa/speech.cpp): a program and a model, which IrodoriTtsComponent installs. The program runs only
// while it is used.
internal static class IrodoriTtsEngine
{
    public const string Name = "Irodori-TTS";
    public const string ModelVersion = "v5-Small";
    public const string NoReferenceVoice = "none";
    public const string NotInstalled = "Irodori-TTSのモデルがありません。「設定」の「音声エンジンを探す」からダウンロードしてください。";

    // The longest recording the model takes a voice from.
    public const int MaxReferenceSeconds = 120;

    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static readonly Timer s_idle = new(_ => StopIfIdle());
    private static Session? s_session;
    // Set once the GPU has failed, until Beutl is restarted or the program is installed again.
    private static bool s_usesCpu;

    // How long the program stays, with some 2 GB of memory, after it spoke.
    internal static TimeSpan IdleTime { get; set; } = TimeSpan.FromMinutes(5);

    // The model generates speech at a speed; its delivery is directed with captions and tags instead of numbers.
    public static VoiceEngineCapabilities Capabilities { get; } = new()
    {
        AdjustPitch = false, AdjustIntonation = false, AdjustVolume = false, EditAccent = false, EditPitch = false
    };

    public static string InstallPath => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "irodori-tts");
    // The user's recordings, which stay when the engine is uninstalled.
    public static string VoicesDirectory => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "voice", "irodori-voices");
    public static bool IsInstalled => File.Exists(ProgramIn(InstallPath)) && File.Exists(ModelIn(InstallPath));

    public static string ProgramIn(string directory) =>
        Path.Combine(directory, "speech", OperatingSystem.IsWindows() ? "speech.exe" : "speech");
    public static string ModelIn(string directory) => Path.Combine(directory, "model.gguf");

    internal static VoiceEngineConnection? Registered() => VoiceEngineStore.Load().FirstOrDefault(connection => connection.IsLocalIrodoriTts);

    public static VoiceEngineConnection Discover(VoiceEngineConnection? registered = null) => new()
    {
        Id = VoiceSettings.IrodoriTtsEngineId, Name = string.IsNullOrWhiteSpace(registered?.Name) ? Name : registered.Name,
        ApplicationPath = InstallPath, IsIrodoriTts = true, Version = ModelVersion, Capabilities = Capabilities,
        Voices = [CreateVoice(NoReferenceVoice, true), .. References().Select(name => CreateVoice(name, false))]
    };

    // Of the voices of a model or a server, "none" lets it choose one, which a caption can describe.
    public static VoiceMetadata CreateVoice(string id, bool acceptsVoiceCaption) => new()
    {
        Name = id == NoReferenceVoice ? "参照音声なし" : id, SpeakerUuid = id, Version = "", AcceptsVoiceCaption = acceptsVoiceCaption,
        Styles = [new() { Id = 0, Name = "ノーマル" }]
    };

    // The recordings whose voices the model imitates, by their file names.
    private static string[] References() => !Directory.Exists(VoicesDirectory) ? []
        : Directory.EnumerateFiles(VoicesDirectory, "*.wav").Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(name => name != NoReferenceVoice).Order(StringComparer.CurrentCulture).ToArray();

    // Adds a recording as 16-bit PCM and returns the name of its voice.
    public static string AddReference(string name, byte[] wave)
    {
        name = string.Join("_", name.Split(Path.GetInvalidFileNameChars())).Trim();
        if (name.Length == 0) name = "参照音声";
        var names = References().ToHashSet(StringComparer.OrdinalIgnoreCase);
        names.Add(NoReferenceVoice);
        string unique = name;
        for (int i = 2; names.Contains(unique); i++) unique = $"{name} {i}";
        Directory.CreateDirectory(VoicesDirectory);
        File.WriteAllBytes(Path.Combine(VoicesDirectory, unique + ".wav"), wave);
        return unique;
    }

    public static void DeleteReference(string name)
    {
        if (References().Contains(name)) File.Delete(Path.Combine(VoicesDirectory, name + ".wav"));
    }

    public static async Task<VoiceSynthesisResult> SynthesizeAsync(string text, VoiceSettings settings, CancellationToken cancellationToken)
    {
        if (!IsInstalled) throw new InvalidOperationException(NotInstalled);
        string speaker = settings.SpeakerUuid;
        if (speaker != NoReferenceVoice && !References().Contains(speaker))
            throw new InvalidOperationException($"{Name}に参照音声が見つかりません: {speaker}。話者を選び直すか、参照音声を追加してください。");
        var voice = settings.Irodori ?? new();
        // A voice comes either from a recording or from a description.
        if (speaker != NoReferenceVoice) voice = voice with { VoiceCaption = "" };
        double speed = Math.Clamp(settings.SpeedScale, 0.25, 4);
        var (samples, sampleRate) = await UseAsync(async (session, token) =>
        {
            var request = new JsonObject
            {
                ["text"] = text, ["voice"] = await session.AddVoiceAsync(speaker, token), ["seed"] = voice.Seed, ["speed"] = speed
            };
            if (!string.IsNullOrWhiteSpace(voice.StyleCaption)) request["instructions"] = voice.StyleCaption.Trim();
            if (!string.IsNullOrWhiteSpace(voice.VoiceCaption)) request["voice_caption"] = voice.VoiceCaption.Trim();
            return (await session.Worker.SynthesizeAsync(request, token), session.Worker.SampleRate);
        }, cancellationToken);
        byte[] wave = VoiceWave.AdjustNoisySilence(VoiceWave.Create(samples, sampleRate), settings.PrePhonemeLength, settings.PostPhonemeLength);
        var engine = Discover(Registered());
        return new(wave, null, "", (settings with
        {
            EngineName = engine.Name, EngineUuid = "", EngineVersion = engine.Version, ModelVersion = "",
            SpeakerName = engine.Voices.FirstOrDefault(x => x.SpeakerUuid == speaker)?.Name ?? speaker, StyleName = "ノーマル",
            SpeedScale = speed, Irodori = voice
        }).WithSupportedTuning());
    }

    // Runs `change`, which replaces or deletes the installed files, while the program does not have them open.
    internal static async Task ReplaceAsync(Func<Task> change, CancellationToken cancellationToken)
    {
        await s_gate.WaitAsync(cancellationToken);
        try
        {
            Reset();
            await change();
        }
        finally { s_gate.Release(); }
    }

    // Speaks once within ReplaceAsync. It shows whether the installed files work here, and lets a GPU compile what it keeps for
    // the next times.
    internal static async Task TryAsync(CancellationToken cancellationToken)
    {
        try
        {
            await UseLockedAsync((session, token) => session.Worker.SynthesizeAsync(
                new() { ["text"] = "テスト。", ["voice"] = NoReferenceVoice, ["seed"] = 0 }, token), cancellationToken);
        }
        catch
        {
            // The files go away again.
            Reset();
            throw;
        }
    }

    // Runs one use at a time.
    private static async Task<T> UseAsync<T>(Func<Session, CancellationToken, Task<T>> use, CancellationToken cancellationToken)
    {
        await s_gate.WaitAsync(cancellationToken);
        try { return await UseLockedAsync(use, cancellationToken); }
        finally { s_gate.Release(); }
    }

    // Uses the program that the last one left or a new one. Not every GPU or driver can run the model, so what fails there runs on
    // the CPU, more slowly.
    private static async Task<T> UseLockedAsync<T>(Func<Session, CancellationToken, Task<T>> use, CancellationToken cancellationToken)
    {
        try
        {
            s_idle.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            try { return await RunAsync(); }
            catch (SpeechWorkerException) when (!s_usesCpu && !cancellationToken.IsCancellationRequested)
            {
                s_usesCpu = true;
                try { return await RunAsync(); }
                catch (SpeechWorkerException)
                {
                    // It is not the GPU that fails.
                    s_usesCpu = false;
                    throw;
                }
            }
        }
        catch (SpeechWorkerException ex) { throw new InvalidOperationException($"{Name}を動かせませんでした: {ex.Message}", ex); }
        catch (SpeechRequestException ex) { throw new InvalidOperationException(DescribeRefusal(ex), ex); }
        finally { s_idle.Change(IdleTime, Timeout.InfiniteTimeSpan); }

        async Task<T> RunAsync()
        {
            string program = ProgramIn(InstallPath);
            if (s_session is { } last && (last.Worker.HasEnded || last.Program != program)) Stop();
            // Warming up would only delay the first speech, by seconds, and no speech is faster after it.
            string[] options = s_usesCpu ? ["--no-warmup", "--device", "cpu"] : ["--no-warmup"];
            s_session ??= new(program, await SpeechWorker.StartAsync(program, ModelIn(InstallPath), options, cancellationToken));
            try { return await use(s_session, cancellationToken); }
            catch (SpeechWorkerException)
            {
                Stop();
                throw;
            }
        }
    }

    private static string DescribeRefusal(SpeechRequestException refusal) => refusal.Option switch
    {
        "text" => "この本文は読み上げられません。読める文字があるか確かめ、長い場合は分けてください。",
        "instructions" => "「話し方」が長すぎます。短くしてください。",
        "voice_caption" => "「声の説明」が長すぎます。短くしてください。",
        "path" => "参照音声を読み込めませんでした。",
        _ => Name
    } + $"（{refusal.Message}）";

    // Ends the program, unless it is in use. It also ends with Beutl.
    public static void StopIfIdle()
    {
        if (!s_gate.Wait(0)) return;
        try { Stop(); }
        finally { s_gate.Release(); }
    }

    internal static bool IsRunning => s_session is { Worker.HasEnded: false };

    // Other files are used from here on.
    internal static void Reset()
    {
        Stop();
        s_usesCpu = false;
    }

    private static void Stop()
    {
        s_session?.Worker.Dispose();
        s_session = null;
    }

    // The program and the voices it was given, each a recording as it was then.
    private sealed class Session(string program, SpeechWorker worker)
    {
        private readonly Dictionary<(string Path, long Length, DateTime Changed), string> _voices = [];
        public string Program { get; } = program;
        public SpeechWorker Worker { get; } = worker;

        public async Task<string> AddVoiceAsync(string speaker, CancellationToken cancellationToken)
        {
            if (speaker == NoReferenceVoice) return speaker;
            var file = new FileInfo(Path.Combine(VoicesDirectory, speaker + ".wav"));
            var key = (file.FullName, file.Length, file.LastWriteTimeUtc);
            if (_voices.TryGetValue(key, out string? name)) return name;
            name = $"voice{_voices.Count + 1}";
            await Worker.AddVoiceAsync(name, file.FullName, cancellationToken);
            return _voices[key] = name;
        }
    }
}
