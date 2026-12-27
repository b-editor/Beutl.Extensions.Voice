using System.Runtime.InteropServices;
using Beutl.Extensions.Voice.Models;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Services;

// Irodori-TTS v5 with the program that speaks it, speech.cpp (https://github.com/nyosegawa/speech.cpp). Beutl installs both into
// ~/.beutl/irodori-tts.
internal sealed class IrodoriTtsComponent : EngineComponent
{
    // Saved by Beutl, so it stays the same.
    public const string ComponentId = "Beutl.Extensions.Voice.IrodoriTts";

    private const string ProgramVersion = "0.20.1";

    // The program for this computer, or null where there is none. Replaced by tests, as the model is.
    internal Func<RuntimeComponentDownload?> FindProgram { get; init; } = FindReleasedProgram;

    // DeNA's distillation of v5-Small into 4 steps, which takes the same options and reads as accurately, several times faster.
    internal RuntimeComponentDownload Model { get; init; } = VoiceVoxComponent.CreateDownload(
        "https://huggingface.co/sakasegawa/Irodori-TTS-v5-Small-PDD-4step-GGUF/resolve/555e378bc9b97d75ea17888bfc2c03dcd256d479/Irodori-TTS-1.3B-PDD-4step-v5-Q8_0.gguf",
        1759757216, "33b87bec3b9bcc7d777b7ecdaebd2b987584883098e119949f9aaf40cb3ad25d");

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

        await context.DownloadAsync(Model, IrodoriTtsEngine.ModelIn(files), cancellationToken);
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
