using Beutl.Extensibility;

namespace Beutl.Extensions.Voice.Services;

internal sealed record CoreInstallStatus(
    string State, bool IsInstalled, bool IsLoaded, double Progress, bool IsIndeterminate,
    string Status, string Error);

// Runs one VOICEVOX Core installation at a time and lets MCP start it without holding the tool call open.
// The installer already reports progress through its reactive properties; this only keeps the shared state.
internal static class CoreInstallService
{
    private static readonly object s_lock = new();
    private static VoiceVoxInstaller? s_installer;
    private static Task? s_installTask;
    private static CancellationTokenSource? s_cancellation;
    private static bool s_canceled;
    private static string s_error = "";

    internal static string InstallPath => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "voicevox");

    internal static CoreInstallStatus Start(bool force)
    {
        lock (s_lock)
        {
            // A call that arrives while another installation is running reports that installation instead of
            // starting a second one.
            if (s_installTask is { IsCompleted: false } || (IsInstalled() && !force))
                return DescribeLocked();

            var installer = new VoiceVoxInstaller();
            var cancellation = new CancellationTokenSource();
            s_installer = installer;
            s_cancellation = cancellation;
            s_canceled = false;
            s_error = "";
            Task install = installer.Install(cancellation.Token);
            s_installTask = install.ContinueWith(task =>
            {
                lock (s_lock)
                {
                    if (!ReferenceEquals(s_installer, installer)) return;
                    if (task.IsFaulted)
                        s_error = task.Exception!.GetBaseException().Message;
                    s_cancellation?.Dispose();
                    s_cancellation = null;
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return DescribeLocked();
        }
    }

    internal static (bool Cancelled, CoreInstallStatus Status) Cancel()
    {
        lock (s_lock)
        {
            bool running = s_installTask is { IsCompleted: false } && s_cancellation is { } cancellation;
            if (running)
            {
                s_canceled = true;
                s_cancellation!.Cancel();
            }
            return (running, DescribeLocked());
        }
    }

    internal static CoreInstallStatus Describe()
    {
        lock (s_lock) return DescribeLocked();
    }

    private static CoreInstallStatus DescribeLocked()
    {
        bool installed = IsInstalled();
        var loader = TtsLoader.VoiceVoxLoader.Value;
        bool loaded = loader?.IsLoaded == true;
        if (s_installer == null || s_installTask == null)
            return new(installed ? "installed" : "not_installed", installed, loaded, installed ? 1 : 0,
                false, installed ? "インストール済み" : "未インストール", "");

        var installer = s_installer;
        double max = installer.ProgressMax.Value;
        double progress = max > 0 && double.IsFinite(max)
            ? Math.Clamp(installer.Progress.Value / max, 0, 1) : 0;
        if (!s_installTask.IsCompleted)
            return new(s_canceled ? "cancelling" : "installing", installed, loaded, progress,
                installer.IsIndeterminate.Value, installer.Status.Value, "");
        if (s_canceled)
            return installed
                ? new("installed", true, loaded, 1, false, "インストール済み", "")
                : new("cancelled", false, loaded, progress, false, "キャンセルしました", "");

        string error = s_error.Length > 0 ? s_error : installer.Error.Value;
        if (error.Length > 0)
            return new("failed", installed, loaded, progress, false, installer.Status.Value, error);
        if (installed)
            return new("installed", true, loaded, 1, false, "完了", "");
        return new("failed", false, loaded, progress, false, installer.Status.Value,
            "VOICEVOX Coreのインストールを確認できませんでした。");
    }

    private static bool IsInstalled()
    {
        try { return VoiceVoxLoader.IsValidInstallation(InstallPath); }
        catch { return false; }
    }
}
