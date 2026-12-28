using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Beutl.Extensions.Voice.Models;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.Voice.Services;

// Irodori-TTS v5 with the program that speaks it, speech.cpp (https://github.com/nyosegawa/speech.cpp). Beutl installs both into
// ~/.beutl/irodori-tts.
internal sealed class IrodoriTtsComponent : EngineComponent
{
    // Saved by Beutl, so it stays the same.
    public const string ComponentId = "Beutl.Extensions.Voice.IrodoriTts";

    private const string ProgramVersion = "0.20.1";

    private static readonly ILogger s_logger = Log.CreateLogger<IrodoriTtsComponent>();

    // The program for this computer, or null where there is none. Replaced by tests, as the model is.
    internal Func<RuntimeComponentDownload?> FindProgram { get; init; } = FindReleasedProgram;

    // DeNA's distillation of v5-Small into 4 steps, which takes the same options and reads as accurately, several times faster.
    internal RuntimeComponentDownload Model { get; init; } = VoiceVoxComponent.CreateDownload(
        "https://huggingface.co/sakasegawa/Irodori-TTS-v5-Small-PDD-4step-GGUF/resolve/555e378bc9b97d75ea17888bfc2c03dcd256d479/Irodori-TTS-1.3B-PDD-4step-v5-Q8_0.gguf",
        1759757216, "33b87bec3b9bcc7d777b7ecdaebd2b987584883098e119949f9aaf40cb3ad25d");

    // How long the server may send nothing of the model, as in Beutl's own downloads.
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // How long to wait before it is asked again, and as much longer after each failure.
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public override string Id => ComponentId;

    public override string DisplayName => IrodoriTtsEngine.Name;

    public override bool IsInstalled => IrodoriTtsEngine.IsInstalled;

    public override long DownloadSize => (FindProgram()?.Size ?? 0) + (Model.Size ?? 0);

    protected override string Version => $"{IrodoriTtsEngine.ModelVersion} (speech.cpp {ProgramVersion})";

    protected override string EngineId => VoiceSettings.IrodoriTtsEngineId;

    protected override string InstallPath => IrodoriTtsEngine.InstallPath;

    public override RuntimeComponentFailure? FindObstacle()
        => FindProgram() is null
            ? new RuntimeComponentFailure(RuntimeComponentFailureKind.Unsupported,
                "このパソコンでは使えません。Windows（x64）、Linux（x64）、macOS 15以降のAppleシリコンに対応しています。")
            : null;

    protected override VoiceEngineConnection Discover(VoiceEngineConnection? registered) => IrodoriTtsEngine.Discover(registered);

    protected override async Task PrepareAsync(
        RuntimeComponentInstallContext context, string work, string files, CancellationToken cancellationToken)
    {
        RuntimeComponentDownload program = FindProgram() ?? throw new PlatformNotSupportedException();
        string archive = Path.Combine(work, VoiceVoxComponent.GetFileName(program));
        await context.DownloadAsync(program, archive, cancellationToken);
        await context.ExtractAsync(archive, Path.GetDirectoryName(IrodoriTtsEngine.ProgramIn(files))!, cancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                IrodoriTtsEngine.ProgramIn(files), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await DownloadModelAsync(context, IrodoriTtsEngine.ModelIn(files), cancellationToken);
    }

    // Beutl's own download gives a file up when nothing arrives any more, and begins it again the next time. With the 1.8 GB of the
    // model that happens too often, so this one goes on from there with another connection.
    private async Task DownloadModelAsync(RuntimeComponentInstallContext context, string path, CancellationToken cancellationToken)
    {
        long size = Model.Size!.Value, before = DownloadSize - size, reportedAt = 0;
        byte[] buffer = new byte[1 << 17];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true))
        {
            long furthest = 0;
            int failures = 0;
            while (file.Length < size)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                stall.CancelAfter(StallTimeout);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, Model.Url) { Headers = { Range = new RangeHeaderValue(file.Length, null) } };
                    using HttpResponseMessage response = await context.HttpClient
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                    response.EnsureSuccessStatusCode();
                    // The whole file comes from a server, or through a proxy, that does not go on from there.
                    if (response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        file.SetLength(0);
                        hash.GetHashAndReset();
                    }

                    await using Stream source = await response.Content.ReadAsStreamAsync(stall.Token);
                    for (int read; (read = await source.ReadAsync(buffer, stall.Token)) > 0;)
                    {
                        stall.CancelAfter(StallTimeout);
                        if (file.Length + read > size)
                            throw Damaged($"More than the expected {size} bytes arrived from {Model.Url}.");
                        await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        hash.AppendData(buffer, 0, read);
                        if (Stopwatch.GetElapsedTime(reportedAt) < TimeSpan.FromMilliseconds(100)) continue;
                        reportedAt = Stopwatch.GetTimestamp();
                        context.Report(new RuntimeComponentProgress(RuntimeComponentInstallStage.Downloading, before + file.Length, DownloadSize));
                    }

                    // A server that does not say how much it sends can end early as if that was all.
                    if (file.Length < size)
                        throw new HttpIOException(HttpRequestError.ResponseEnded);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                    && ex is OperationCanceledException or IOException or HttpRequestException)
                {
                    s_logger.LogWarning(ex, "The download of {Url} broke off at {Bytes} bytes", Model.Url, file.Length);
                    // A connection that got further is worth another one, and when none does the network can just be coming back.
                    failures = file.Length > furthest ? 0 : failures + 1;
                    furthest = Math.Max(furthest, file.Length);
                    if (failures == 3)
                    {
                        // What the server answered, or the disk.
                        if (ex is not (OperationCanceledException or HttpIOException or { InnerException: SocketException })) throw;
                        throw new RuntimeComponentException($"The server stopped sending {Model.Url}.", ex)
                        {
                            Kind = RuntimeComponentFailureKind.Stalled, Host = new Uri(Model.Url).Host,
                        };
                    }
                    await Task.Delay(RetryDelay * (failures + 1), cancellationToken);
                }
            }
        }

        string checksum = $"SHA256 {Convert.ToHexStringLower(hash.GetHashAndReset())}";
        if (checksum != Model.Checksum!.ToString())
            throw Damaged($"The checksum of the file from {Model.Url} is {checksum}, not the expected {Model.Checksum}.");

        static RuntimeComponentException Damaged(string message) => new(message) { Kind = RuntimeComponentFailureKind.Damaged };
    }

    protected override Task ReplaceAsync(Func<Task> change, CancellationToken cancellationToken)
        => IrodoriTtsEngine.ReplaceAsync(change, cancellationToken);

    protected override Task TryAsync(CancellationToken cancellationToken) => IrodoriTtsEngine.TryAsync(cancellationToken);

    private static RuntimeComponentDownload? FindReleasedProgram()
    {
        // That of the computer, also when Beutl itself is emulated.
        Architecture architecture = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsMacOSVersionAtLeast(15) && architecture == Architecture.Arm64)
            return Create("macos-arm64-metal", 7117107, "bb232656cb29c705590288d855c7182725324fa5dbc2852a921f301adfa4e690");
        if (OperatingSystem.IsWindows() && architecture == Architecture.X64)
            return Create("windows-x64-vulkan", 21354414, "a90f76ba7594bdb220557a745602df0082bc1742bcba5fee61fd108233b4ffc9");
        if (!OperatingSystem.IsLinux() || architecture != Architecture.X64)
            return null;
        // The build for GPUs does not start without the Vulkan loader.
        if (!NativeLibrary.TryLoad("libvulkan.so.1", out nint vulkan))
            return Create("linux-x64-cpu", 7603662, "109af4a49ecb208b0e9e725ee2e64e1835319d469a4932335efceaa02727a15c");
        NativeLibrary.Free(vulkan);
        return Create("linux-x64-vulkan", 33843355, "b1a2efefd7887ccd2f1891a4e0e92a69b626ed6094a7d7bae32d3d86cf59002a");

        static RuntimeComponentDownload Create(string platform, long size, string checksum) => VoiceVoxComponent.CreateDownload(
            $"https://github.com/nyosegawa/speech.cpp/releases/download/v{ProgramVersion}/speech-{ProgramVersion}-{platform}.zip", size, checksum);
    }
}
