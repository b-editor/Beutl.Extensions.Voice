using Beutl.Extensibility;
using Reactive.Bindings;

namespace Beutl.Extensions.Voice.Services;

internal sealed record CoreInstallStatus(
    string State, bool IsInstalled, bool IsLoaded, double Progress, bool IsIndeterminate,
    string Status, string Error);

// Runs one VOICEVOX Core installation at a time and lets MCP start it without holding the tool call open.
// The UI dialog and MCP both go through this coordinator, so they join the same installation instead of
// writing the Core directory from two installers.
internal static class CoreInstallService
{
    private static readonly object s_lock = new();
    private static VoiceVoxInstaller? s_installer;
    private static Task? s_installTask;
    private static CancellationTokenSource? s_cancellation;
    private static IDisposable[] s_bindings = [];
    private static bool s_canceled;
    private static string s_error = "";

    internal static ReactiveProperty<double> Progress { get; } = new(0);
    internal static ReactiveProperty<double> ProgressMax { get; } = new(1);
    internal static ReactiveProperty<bool> IsIndeterminate { get; } = new();
    internal static ReactiveProperty<string> Status { get; } = new("準備中");
    internal static ReactiveProperty<string> Error { get; } = new("");
    internal static ReactiveProperty<bool> IsCompleted { get; } = new();

    internal static string InstallPath => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "voicevox");

    internal static Task StartOrJoin(bool force)
    {
        lock (s_lock) return StartOrJoinLocked(force);
    }

    internal static CoreInstallStatus Start(bool force)
    {
        lock (s_lock)
        {
            StartOrJoinLocked(force);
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

    private static Task StartOrJoinLocked(bool force)
    {
        // A call that arrives while another installation is running reports that installation instead of
        // starting a second one. The UI and MCP share this state.
        if (s_installTask is { IsCompleted: false }) return s_installTask;
        if (IsInstalled() && !force)
        {
            // The files are already usable. Do not keep a previous failed or cancelled run as the current state.
            s_installTask = null;
            s_installer = null;
            s_canceled = false;
            s_error = "";
            Unbind();
            Reset();
            Status.Value = "インストール済み";
            IsCompleted.Value = true;
            return Task.CompletedTask;
        }

        Unbind();
        var installer = new VoiceVoxInstaller();
        var cancellation = new CancellationTokenSource();
        s_installer = installer;
        s_cancellation = cancellation;
        s_canceled = false;
        s_error = "";
        Reset();
        Bind(installer);
        Task install = installer.Install(cancellation.Token);
        s_installTask = install.ContinueWith(task =>
        {
            lock (s_lock)
            {
                if (!ReferenceEquals(s_installer, installer)) return;
                if (task.IsFaulted)
                    s_error = task.Exception!.GetBaseException().Message;
                if (s_canceled) Status.Value = "キャンセルしました";
                IsCompleted.Value = true;
                s_cancellation?.Dispose();
                s_cancellation = null;
                Unbind();
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return s_installTask;
    }

    private static void Bind(VoiceVoxInstaller installer)
    {
        s_bindings =
        [
            installer.Progress.Subscribe(value => Progress.Value = value),
            installer.ProgressMax.Subscribe(value => ProgressMax.Value = value),
            installer.IsIndeterminate.Subscribe(value => IsIndeterminate.Value = value),
            installer.Status.Subscribe(value => Status.Value = value ?? ""),
            installer.Error.Subscribe(value => Error.Value = value ?? ""),
            installer.IsCompleted.Subscribe(value => IsCompleted.Value = value)
        ];
    }

    private static void Unbind()
    {
        foreach (var binding in s_bindings) binding.Dispose();
        s_bindings = [];
    }

    private static void Reset()
    {
        Progress.Value = 0;
        ProgressMax.Value = 1;
        IsIndeterminate.Value = false;
        Status.Value = "準備中";
        Error.Value = "";
        IsCompleted.Value = false;
    }

    private static CoreInstallStatus DescribeLocked()
    {
        bool installed = IsInstalled();
        var loader = TtsLoader.VoiceVoxLoader.Value;
        bool loaded = loader?.IsLoaded == true;
        if (s_installTask == null)
            return new(installed ? "installed" : "not_installed", installed, loaded, installed ? 1 : 0,
                false, installed ? "インストール済み" : "未インストール", "");

        double max = ProgressMax.Value;
        double progress = max > 0 && double.IsFinite(max)
            ? Math.Clamp(Progress.Value / max, 0, 1) : 0;
        if (!s_installTask.IsCompleted)
            return new(s_canceled ? "cancelling" : "installing", installed, loaded, progress,
                IsIndeterminate.Value, Status.Value, "");
        if (s_canceled)
            return installed
                ? new("installed", true, loaded, 1, false, "インストール済み", "")
                : new("cancelled", false, loaded, progress, false, "キャンセルしました", "");

        string error = s_error.Length > 0 ? s_error : Error.Value ?? "";
        if (error.Length > 0)
            return new("failed", installed, loaded, progress, false, Status.Value, error);
        if (installed)
            return new("installed", true, loaded, 1, false, "完了", "");
        return new("failed", false, loaded, progress, false, Status.Value,
            "VOICEVOX Coreのインストールを確認できませんでした。");
    }

    private static bool IsInstalled()
    {
        try { return VoiceVoxLoader.IsValidInstallation(InstallPath); }
        catch { return false; }
    }
}
