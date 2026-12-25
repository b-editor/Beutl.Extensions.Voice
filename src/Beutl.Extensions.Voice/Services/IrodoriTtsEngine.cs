using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;

namespace Beutl.Extensions.Voice.Services;

// Irodori-TTS v5 (https://github.com/Aratako/Irodori-TTS) on this computer's GPU, or its CPU without one, by speech.cpp
// (https://github.com/nyosegawa/speech.cpp): a program and a model that this extension downloads when the user asks to use it.
// The program runs only while it is used.
internal static class IrodoriTtsEngine
{
    public const string Name = "Irodori-TTS";
    public const string NoReferenceVoice = "none";
    public const string NotInstalled = "Irodori-TTSのモデルがありません。「設定」の「音声エンジンを探す」からダウンロードしてください。";

    // The longest recording the model takes a voice from.
    public const int MaxReferenceSeconds = 120;

    private const string Release = "https://github.com/nyosegawa/speech.cpp/releases/download/v0.20.1/";

    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static readonly Timer s_idle = new(_ => StopIfIdle());
    private static Session? s_session;
    // Set once the GPU has failed, until Beutl is restarted.
    private static bool s_usesCpu;

    // DeNA's distillation of v5-Small into 4 steps, which takes the same options and reads as accurately, several times faster.
    internal static EngineFile Model { get; set; } = new("Irodori-TTS-1.3B-PDD-4step-v5-Q8_0.gguf",
        "https://huggingface.co/sakasegawa/Irodori-TTS-v5-Small-PDD-4step-GGUF/resolve/555e378bc9b97d75ea17888bfc2c03dcd256d479/Irodori-TTS-1.3B-PDD-4step-v5-Q8_0.gguf",
        1759757216, "33b87bec3b9bcc7d777b7ecdaebd2b987584883098e119949f9aaf40cb3ad25d");

    // The program for this computer, or null where there is none.
    internal static EngineFile? Program { get; set; } = FindProgram();

    // How long the program stays, with some 2 GB of memory, after it spoke.
    internal static TimeSpan IdleTime { get; set; } = TimeSpan.FromMinutes(5);

    // The model generates speech at a speed; its delivery is directed with captions and tags instead of numbers.
    public static VoiceEngineCapabilities Capabilities { get; } = new()
    {
        AdjustPitch = false, AdjustIntonation = false, AdjustVolume = false, EditAccent = false, EditPitch = false
    };

    public static string ModelDirectory => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "irodori-tts");
    public static string VoicesDirectory => Path.Combine(ModelDirectory, "voices");
    public static string? Unsupported => Program != null ? null
        : "このパソコンでは使えません。Windows（x64）、Linux（x64）、macOS 15以降のAppleシリコンに対応しています。";
    public static long DownloadSize => Model.Size + (Program?.Size ?? 0);
    public static bool IsInstalled => Program is { } program && File.Exists(ProgramPath(program)) && Model.IsIn(ModelDirectory);

    private static string ProgramPath(EngineFile program) =>
        Path.Combine(ModelDirectory, Path.GetFileNameWithoutExtension(program.Name), OperatingSystem.IsWindows() ? "speech.exe" : "speech");

    private static EngineFile? FindProgram()
    {
        // That of the computer, also when Beutl itself is emulated.
        var architecture = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsMacOSVersionAtLeast(15) && architecture == Architecture.Arm64)
            return Archive("macos-arm64-metal", 7117107, "bb232656cb29c705590288d855c7182725324fa5dbc2852a921f301adfa4e690");
        if (OperatingSystem.IsWindows() && architecture == Architecture.X64)
            return Archive("windows-x64-vulkan", 21354414, "a90f76ba7594bdb220557a745602df0082bc1742bcba5fee61fd108233b4ffc9");
        if (!OperatingSystem.IsLinux() || architecture != Architecture.X64) return null;
        // The build for GPUs does not start without the Vulkan loader.
        if (!NativeLibrary.TryLoad("libvulkan.so.1", out nint vulkan))
            return Archive("linux-x64-cpu", 7603662, "109af4a49ecb208b0e9e725ee2e64e1835319d469a4932335efceaa02727a15c");
        NativeLibrary.Free(vulkan);
        return Archive("linux-x64-vulkan", 33843355, "b1a2efefd7887ccd2f1891a4e0e92a69b626ed6094a7d7bae32d3d86cf59002a");

        static EngineFile Archive(string platform, long size, string sha256)
        {
            string name = $"speech-0.20.1-{platform}.zip";
            return new(name, Release + name, size, sha256);
        }
    }

    internal static VoiceEngineConnection? Registered() => VoiceEngineStore.Load().FirstOrDefault(connection => connection.IsLocalIrodoriTts);

    // Downloads what is missing or damaged, and gives the engine to register. `report` gets the fraction downloaded.
    public static async Task<VoiceEngineConnection> InstallAsync(Action<double> report, CancellationToken cancellationToken)
    {
        var program = Program ?? throw new PlatformNotSupportedException(Unsupported);
        bool installed = IsInstalled;
        double total = DownloadSize;
        if (!File.Exists(ProgramPath(program)))
        {
            await program.DownloadAsync(ModelDirectory, received => report(received / total), cancellationToken);
            await Task.Run(() => Extract(program), cancellationToken);
        }
        await Model.DownloadAsync(ModelDirectory, received => report((program.Size + received) / total), cancellationToken);
        report(1);
        // Shows whether it speaks here, and lets a GPU compile what it keeps for the next times.
        if (!installed)
            await UseAsync((session, token) => session.Worker.SynthesizeAsync(
                new() { ["text"] = "テスト。", ["voice"] = NoReferenceVoice, ["seed"] = 0 }, token), cancellationToken);
        return Discover(Registered());
    }

    private static void Extract(EngineFile program)
    {
        string archive = Path.Combine(ModelDirectory, program.Name), target = Path.GetDirectoryName(ProgramPath(program))!;
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ZipFile.ExtractToDirectory(archive, temporary);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(temporary, "speech"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // What is there lacks the program.
            if (Directory.Exists(target)) Directory.Delete(target, true);
            EngineFile.Retry(() => Directory.Move(temporary, target));
            File.Delete(archive);
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        }
    }

    public static VoiceEngineConnection Discover(VoiceEngineConnection? registered = null) => new()
    {
        Id = VoiceSettings.IrodoriTtsEngineId, Name = string.IsNullOrWhiteSpace(registered?.Name) ? Name : registered.Name,
        ApplicationPath = ModelDirectory, IsIrodoriTts = true, Version = "v5-Small", Capabilities = Capabilities,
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
        if (Unsupported is { } unsupported) throw new PlatformNotSupportedException($"{Name}は{unsupported}");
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

    // Runs one use at a time, with the program that the last one left or a new one. Not every GPU or driver can run the model,
    // so what fails there runs on the CPU, more slowly.
    private static async Task<T> UseAsync<T>(Func<Session, CancellationToken, Task<T>> use, CancellationToken cancellationToken)
    {
        await s_gate.WaitAsync(cancellationToken);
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
        finally
        {
            s_idle.Change(IdleTime, Timeout.InfiniteTimeSpan);
            s_gate.Release();
        }

        async Task<T> RunAsync()
        {
            string program = ProgramPath(Program!), model = Path.Combine(ModelDirectory, Model.Name);
            if (s_session is { } last && (last.Worker.HasEnded || last.Program != program)) Stop();
            // Warming up would only delay the first speech, by seconds, and no speech is faster after it.
            string[] options = s_usesCpu ? ["--no-warmup", "--device", "cpu"] : ["--no-warmup"];
            s_session ??= new(program, await SpeechWorker.StartAsync(program, model, options, cancellationToken));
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

    // For tests, which give it other programs.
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
