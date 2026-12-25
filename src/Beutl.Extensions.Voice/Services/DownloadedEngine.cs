using Avalonia.Threading;
using Beutl.Extensions.Voice.Models;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.Voice.Services;

// An engine that this extension speaks itself, from files that it downloads when the user asks to use it. A download goes on
// after the page that started it is left, and whoever asks for the engine meanwhile waits for the same download.
internal sealed class DownloadedEngine(string id, string name, Func<string?> unsupported, Func<bool> isInstalled, Func<long> size,
    Func<Action<double>, CancellationToken, Task<VoiceEngineConnection>> install)
{
    public static DownloadedEngine ChibiTts { get; } = new(VoiceSettings.ChibiTtsEngineId, ChibiTtsEngine.Name, () => null,
        () => ChibiTtsEngine.IsInstalled, () => ChibiTtsEngine.Sources.Sum(source => source.Size), ChibiTtsEngine.InstallAsync);
    public static DownloadedEngine IrodoriTts { get; } = new(VoiceSettings.IrodoriTtsEngineId, IrodoriTtsEngine.Name, () => IrodoriTtsEngine.Unsupported,
        () => IrodoriTtsEngine.IsInstalled, () => IrodoriTtsEngine.DownloadSize, IrodoriTtsEngine.InstallAsync);

    private readonly object _lock = new();
    private Task<VoiceEngineConnection>? _install;
    private CancellationTokenSource? _cancellation;
    private Action<double>? _watchers;

    public static DownloadedEngine? Of(LocalVoiceEngine engine) =>
        engine.IsChibiTts ? ChibiTts : engine.IsIrodoriTts ? IrodoriTts : null;

    // Why the engine does not run on this computer, or null.
    public string? Unsupported => unsupported();
    public bool IsInstalled => isInstalled();
    public long DownloadSize => size();
    public bool IsDownloading { get { lock (_lock) return _install is { IsCompleted: false }; } }
    // Between 0 and 1, where 1 is a finished download that is being checked and started.
    public double Progress { get; private set; }

    public VoiceEngineConnection? Registered() => VoiceEngineStore.Load().FirstOrDefault(connection => connection.Id == id);

    // Downloads what is missing and registers the engine.
    public Task<VoiceEngineConnection> InstallAsync()
    {
        lock (_lock)
        {
            if (_install is { IsCompleted: false }) return _install;
            Progress = 0;
            _cancellation = new();
            var token = _cancellation.Token;
            return _install = Task.Run(() => RunAsync(token));
        }
    }

    public void Cancel()
    {
        lock (_lock)
            if (IsDownloading) _cancellation!.Cancel();
    }

    // Reports the progress, on any thread, until it is disposed.
    public IDisposable Watch(Action<double> report)
    {
        lock (_lock) _watchers += report;
        return new Watching(() => { lock (_lock) _watchers -= report; });
    }

    private async Task<VoiceEngineConnection> RunAsync(CancellationToken cancellationToken)
    {
        bool installed = IsInstalled;
        try
        {
            var connection = await install(Report, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            VoiceEngineStore.Save(connection);
            if (!installed) Notify(NotificationType.Success, $"{name}を使えるようになりました", "「読み上げ」のエンジンで選べます。");
            return connection;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Log.CreateLogger<DownloadedEngine>().LogError(ex, "Failed to install {Engine}", name);
            Notify(NotificationType.Error, $"{name}を使えるようにできませんでした", ex.Message);
            throw;
        }
    }

    private void Report(double value)
    {
        // Tenths of a percent are enough to show.
        bool same = (int)(value * 1000) == (int)(Progress * 1000);
        Progress = value;
        if (same) return;
        Action<double>? watchers;
        lock (_lock) watchers = _watchers;
        watchers?.Invoke(value);
    }

    // The page that shows the download says how it ended itself.
    private void Notify(NotificationType type, string title, string message)
    {
        lock (_lock)
            if (_watchers != null) return;
        if (TtsLoader.Notifications is { } notifications)
            Dispatcher.UIThread.Post(() => notifications.Show(new Notification(title, message, type)));
    }

    private sealed class Watching(Action stop) : IDisposable
    {
        private Action? _stop = stop;
        public void Dispose() => Interlocked.Exchange(ref _stop, null)?.Invoke();
    }
}
