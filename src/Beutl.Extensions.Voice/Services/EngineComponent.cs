using Beutl.Extensions.Voice.Models;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Services;

// A voice engine that this extension speaks itself, from files that Beutl installs into a folder of its home. It is one of the
// registered engines from when it is installed until it is uninstalled.
internal abstract class EngineComponent : RuntimeComponent
{
    private const string VersionFile = "VERSION";

    private CancellationToken _installation;

    // Whether the installation that runs, or that ran last, was stopped, as in VoiceVoxComponent.
    public bool IsCanceled => _installation.IsCancellationRequested;

    // Only when the user, or an agent, asks for it: other voice engines do without it.
    public override RuntimeComponentAutoInstall AutoInstall => RuntimeComponentAutoInstall.Never;

    // The one that this version of the extension installs.
    protected abstract string Version { get; }

    protected abstract string EngineId { get; }

    protected abstract string InstallPath { get; }

    public abstract bool IsInstalled { get; }

    public abstract long DownloadSize { get; }

    public VoiceEngineConnection? Registered() => VoiceEngineStore.Load().FirstOrDefault(connection => connection.Id == EngineId);

    // Registers the installed engine, or brings its registration up to date.
    public VoiceEngineConnection Register()
    {
        var connection = Discover(Registered());
        VoiceEngineStore.Save(connection);
        return connection;
    }

    protected abstract VoiceEngineConnection Discover(VoiceEngineConnection? registered);

    // Downloads what the engine needs into `files`. `work` is for what is only needed until then.
    protected abstract Task PrepareAsync(RuntimeComponentInstallContext context, string work, string files, CancellationToken cancellationToken);

    // Runs `change`, which replaces or deletes the installed files, while the engine does not use them.
    protected virtual Task ReplaceAsync(Func<Task> change, CancellationToken cancellationToken) => change();

    // Throws where the installed files do not work on this computer.
    protected virtual Task TryAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(IsInstalled ? new RuntimeComponentInfo(ReadVersion(), InstallPath) : null);

    private string? ReadVersion()
    {
        string path = Path.Combine(InstallPath, VersionFile);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    public override Task<RuntimeComponentRelease?> FindReleaseAsync(
        RuntimeComponentInfo? installed, HttpClient httpClient, CancellationToken cancellationToken)
        => Task.FromResult(FindObstacle() is null
            ? new RuntimeComponentRelease(Version, DownloadSize, IsUpdate: installed?.Version is { } version && version != Version)
            : null);

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        _installation = cancellationToken;
        string work = context.CreateWorkDirectory(Path.GetDirectoryName(InstallPath)!);
        string files = Directory.CreateDirectory(Path.Combine(work, "files")).FullName;
        context.TotalDownloadSize = DownloadSize;
        await PrepareAsync(context, work, files, cancellationToken);
        File.WriteAllText(Path.Combine(files, VersionFile), Version);
        context.Report("動作を確認中");
        await ReplaceAsync(
            () => context.MoveIntoPlaceAsync(files, InstallPath, () => TryAsync(cancellationToken), cancellationToken), cancellationToken);
        Register();
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
    {
        _installation = default;
        return ReplaceAsync(async () =>
        {
            await RuntimeComponentFiles.DeleteDirectoryAsync(InstallPath, cancellationToken);
            VoiceEngineStore.Delete(EngineId);
        }, cancellationToken);
    }
}
