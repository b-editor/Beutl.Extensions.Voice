using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Services;

// VOICEVOX Core with what it needs to speak: ONNX Runtime, the Open JTalk dictionary and the voice models. Beutl installs all of it into
// ~/.beutl/voicevox.
internal sealed class VoiceVoxComponent : RuntimeComponent
{
    // Saved by Beutl, so it stays the same.
    public const string ComponentId = "Beutl.Extensions.Voice.VoicevoxCore";

    // The one that VoicevoxCoreSharp is written for.
    private const string CoreVersion = "0.16.3";

    private static readonly RuntimeComponentDownload s_dictionary = CreateDownload(
        "https://github.com/r9y9/open_jtalk/releases/download/v1.11.1/open_jtalk_dic_utf_8-1.11.tar.gz",
        23646843, "fe6ba0e43542cef98339abdffd903e062008ea170b04e7e2a35da805902f382a");

    public static string InstallPath => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "voicevox");

    // Replaced by tests, which ask no server.
    internal Func<HttpClient, CancellationToken, Task<RuntimeComponentDownload[]>> FindModelsAsync { get; init; } = AskForModelsAsync;

    private CancellationToken _installation;

    // Whether the installation that runs, or that ran last, was stopped. The MCP tools tell it: an agent that waits for one is not to
    // start it again then.
    public bool IsCanceled => _installation.IsCancellationRequested;

    public override string Id => ComponentId;

    public override string DisplayName => "VOICEVOX Core";

    // Only when the user, or an agent, asks for it: other voice engines do without it.
    public override RuntimeComponentAutoInstall AutoInstall => RuntimeComponentAutoInstall.Never;

    public override RuntimeComponentFailure? FindObstacle()
        => FindParts() is null
            ? new RuntimeComponentFailure(RuntimeComponentFailureKind.Unsupported, "このOSとプロセッサ向けのVOICEVOX Coreは配布されていません。")
            : null;

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(VoiceVoxLoader.IsValidInstallation(InstallPath) ? new RuntimeComponentInfo(ReadVersion(), InstallPath) : null);

    private static string? ReadVersion()
    {
        string path = Path.Combine(InstallPath, "core", "VERSION");
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    public override async Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed, HttpClient httpClient, CancellationToken cancellationToken)
    {
        // Another version of this package can need another one.
        if (installed is not null)
            return new RuntimeComponentRelease(CoreVersion, null, IsUpdate: installed.Version is { } version && version != CoreVersion);
        return FindParts() is { } parts
            ? new RuntimeComponentRelease(CoreVersion, Measure(parts, await FindModelsAsync(httpClient, cancellationToken)))
            : null;
    }

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        _installation = cancellationToken;
        string work = context.CreateWorkDirectory(Path.GetDirectoryName(InstallPath)!);
        string files = await PrepareAsync(context, work, cancellationToken);
        context.Report("読み込み中");
        await ReplaceAsync(() => context.MoveIntoPlaceAsync(files, InstallPath, LoadAsync, cancellationToken));
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
    {
        _installation = default;
        return ReplaceAsync(async () =>
        {
            await RuntimeComponentFiles.DeleteDirectoryAsync(InstallPath, cancellationToken);
            // Open tabs offer to install it again.
            await TtsLoader.StaticLoad();
        });
    }

    // Earlier versions of this package left folders with all the voice models when their installation was stopped.
    public override Task CleanUpAsync(CancellationToken cancellationToken)
    {
        string home = BeutlEnvironment.GetHomeDirectoryPath();
        // A Beutl that still has such a version can be installing into a newer one.
        DateTime old = DateTime.UtcNow.AddDays(-1);
        foreach (string directory in Directory.GetDirectories(home, ".voicevox-*.tmp"))
        {
            if (Directory.GetLastWriteTimeUtc(directory) < old)
                Directory.Delete(directory, recursive: true);
        }

        foreach (string file in Directory.GetFiles(home, ".voicevox-*.tmp.lock"))
        {
            if (File.GetLastWriteTimeUtc(file) < old)
                File.Delete(file);
        }

        return Task.CompletedTask;
    }

    // Downloads and unpacks everything into one folder, which is returned.
    private async Task<string> PrepareAsync(RuntimeComponentInstallContext context, string work, CancellationToken cancellationToken)
    {
        Part[] parts = FindParts() ?? throw new PlatformNotSupportedException();
        RuntimeComponentDownload[] models = await FindModelsAsync(context.HttpClient, cancellationToken);
        context.TotalDownloadSize = Measure(parts, models);

        string files = Path.Combine(work, "voicevox");
        foreach ((string name, RuntimeComponentDownload download) in parts)
        {
            string archive = Path.Combine(work, GetFileName(download));
            await context.DownloadAsync(download, archive, cancellationToken);
            string unpacked = Path.Combine(work, name);
            await context.ExtractAsync(archive, unpacked, cancellationToken);
            // Each archive has everything in one folder, which is named after its version.
            await context.MoveIntoPlaceAsync(Directory.GetDirectories(unpacked).Single(), Path.Combine(files, name), cancellationToken);
        }

        string modelDirectory = Path.Combine(files, "models");
        Directory.CreateDirectory(modelDirectory);
        foreach (RuntimeComponentDownload model in models)
            await context.DownloadAsync(model, Path.Combine(modelDirectory, GetFileName(model)), cancellationToken);

        return VoiceVoxLoader.IsValidInstallation(files)
            ? files
            : throw new RuntimeComponentException("ダウンロードしたファイルに、VOICEVOX Coreに必要なものが足りません。");
    }

    // Changes the folder while nothing in it is open: Windows does not rename one with an open file in it, as the voice models are for as
    // long as Core is loaded. When that fails, what was there before is there again, and is loaded again.
    private static async Task ReplaceAsync(Func<Task> change)
    {
        if (TtsLoader.VoiceVoxLoader.Value is { } loader)
        {
            // It can still be loading, right after Beutl has started.
            await loader.InitializationTcs.Task;
            loader.Unload();
        }

        try
        {
            await change();
        }
        catch
        {
            await TtsLoader.StaticLoad().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    private static async Task LoadAsync()
    {
        await TtsLoader.StaticLoad();
        if (TtsLoader.VoiceVoxLoader.Value is { IsLoaded: false } loader)
        {
            loader.Unload();
            throw new RuntimeComponentException("VOICEVOX Coreを読み込めませんでした。");
        }
    }

    // Core, ONNX Runtime and the dictionary, or null where there is no build of them, such as for Windows on Arm.
    private static Part[]? FindParts()
    {
        string system = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux" : "";
        return (system, RuntimeInformation.ProcessArchitecture) switch
        {
            ("windows", Architecture.X64) => Create(
                "windows-x64", 1483422, "a06965e1167d4554c5caa61b5bab6879fed8091a9574cd46c050d1693c8663e1",
                "win-x64", 4650448, "32b07e7c6c59030434b54eb0255912510942faf193c7a14e0e1a168db5796265"),
            ("linux", Architecture.X64) => Create(
                "linux-x64", 1481803, "26c0860e26aa1120c6f3a554adb5455925410de965f704062fff88cfd0307cd6",
                "linux-x64", 6765720, "72b5287fdd48dc833a9929f6e9e3826e793b54ce1202181be93f63823a222f58"),
            ("linux", Architecture.Arm64) => Create(
                "linux-arm64", 1453640, "da18e53d73ffcadcf52b2fe183103302ac86b7753851d6a741ccf31f218201dc",
                "linux-arm64", 6177662, "276eedc007b694324f59bc35c2cf9041724eb786608437a649f096edea3943a9"),
            ("osx", Architecture.X64) => Create(
                "osx-x64", 1239145, "ba7bb8975473758601bd9326a33ec89bf0f318815705a8dc5010fcd1c51720ba",
                "osx-x86_64", 5886886, "59edc860252dbb7f64cc2eb72bd4b2904a6df7c35f33dc8082435b9f15a505df"),
            ("osx", Architecture.Arm64) => Create(
                "osx-arm64", 1194878, "73c57f6c4949ef50fdce1b674f90f9e5498a9df162ef89b57dd186a88d82dedf",
                "osx-arm64", 5061505, "96d7ea1928a0a15485492d37621387df50f40a792e2a6817d4df73ecd18571f2"),
            _ => null,
        };

        static Part[] Create(
            string core, long coreSize, string coreChecksum, string onnxRuntime, long onnxRuntimeSize, string onnxRuntimeChecksum)
            =>
            [
                new("core", CreateDownload(
                    $"https://github.com/VOICEVOX/voicevox_core/releases/download/{CoreVersion}/voicevox_core-{core}-{CoreVersion}.zip",
                    coreSize, coreChecksum)),
                new("onnxruntime", CreateDownload(
                    $"https://github.com/VOICEVOX/onnxruntime-builder/releases/download/voicevox_onnxruntime-1.17.3/voicevox_onnxruntime-{onnxRuntime}-1.17.3.tgz",
                    onnxRuntimeSize, onnxRuntimeChecksum)),
                new("open_jtalk", s_dictionary),
            ];
    }

    private static async Task<RuntimeComponentDownload[]> AskForModelsAsync(HttpClient httpClient, CancellationToken cancellationToken)
    {
        await using Stream stream = await httpClient.GetStreamAsync(
            "https://api.github.com/repos/VOICEVOX/voicevox_vvm/releases?per_page=100", cancellationToken);
        using JsonDocument releases = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return FindModels(releases.RootElement);
    }

    // The voice models of the newest release that Core 0.16 can read, from what GitHub's API says of all the releases.
    internal static RuntimeComponentDownload[] FindModels(JsonElement releases)
    {
        Version? newest = null;
        RuntimeComponentDownload[] models = [];
        foreach (JsonElement release in releases.EnumerateArray())
        {
            if (!Version.TryParse(release.GetProperty("tag_name").GetString(), out Version? version)
                || version is not { Major: 0, Minor: 16 } || version < newest)
                continue;

            newest = version;
            models =
            [
                .. release.GetProperty("assets").EnumerateArray()
                    .Where(asset => asset.GetProperty("name").GetString()!.EndsWith(".vvm", StringComparison.OrdinalIgnoreCase))
                    .Select(asset => CreateDownload(
                        asset.GetProperty("browser_download_url").GetString()!, asset.GetProperty("size").GetInt64(), FindChecksum(asset))),
            ];
        }

        return models.Length > 0 ? models : throw new RuntimeComponentException("VOICEVOX Core 0.16向けの音声モデルが見つかりません。");
    }

    // GitHub has made one of each file since 2025.
    private static string? FindChecksum(JsonElement asset)
    {
        const string prefix = "sha256:";
        return asset.TryGetProperty("digest", out JsonElement digest)
            && digest.GetString() is { } value && value.StartsWith(prefix, StringComparison.Ordinal)
                ? value[prefix.Length..]
                : null;
    }

    internal static RuntimeComponentDownload CreateDownload(string url, long size, string? checksum) => new(url)
    {
        Size = size,
        Checksum = checksum is null ? null : RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, checksum),
    };

    internal static string GetFileName(RuntimeComponentDownload download) => Path.GetFileName(new Uri(download.Url).LocalPath);

    private static long Measure(Part[] parts, RuntimeComponentDownload[] models)
        => parts.Select(part => part.Download).Concat(models).Sum(download => download.Size ?? 0);

    // An archive, and the folder that its files go into.
    private sealed record Part(string Folder, RuntimeComponentDownload Download);
}
