using System.Net.Http;
using System.Text.Json;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services;
using Reactive.Bindings;

namespace Beutl.Extensions.Voice.ViewModels;

public sealed class LocalEngineCandidateViewModel(LocalVoiceEngine engine)
{
    internal const string UseText = "読み上げで使う";
    internal const string StartText = "起動して使う";
    internal const string DownloadText = "ダウンロードして使う";

    public LocalVoiceEngine Engine { get; } = engine;
    public ReactivePropertySlim<string?> ApplicationPath { get; } = new();
    public ReactivePropertySlim<string> Status { get; } = new("確認前");
    // Using an engine registers it, or brings its registration up to date, and chooses it in the speech tab; an engine
    // that is not running is started first.
    public ReactivePropertySlim<string> ActionText { get; } = new(UseText);
    public ReactivePropertySlim<bool> CanUse { get; } = new();
    public ReactivePropertySlim<bool> IsRegistered { get; } = new();
    // Of an engine that this extension downloads: whether it is doing that, and how much of it is done, from 0 to 1.
    public ReactivePropertySlim<bool> IsDownloading { get; } = new();
    public ReactivePropertySlim<double> DownloadProgress { get; } = new();
    internal bool IsUserSelected { get; set; }
    internal VoiceEngineConnection? Connection { get; set; }
    internal bool Started { get; set; }

    public void CancelDownload() => DownloadedEngine.Of(Engine)?.Cancel();
}

public sealed class LocalEngineSetupViewModel : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<LocalVoiceEngine, string?> _findApplication;
    private readonly Action<string> _startApplication;
    private bool _disposed;

    public LocalEngineSetupViewModel() : this(LocalVoiceEngines.Available) { }

    internal LocalEngineSetupViewModel(IEnumerable<LocalVoiceEngine> engines,
        Func<LocalVoiceEngine, string?>? findApplication = null, Action<string>? startApplication = null)
    {
        Engines = engines.Select(x => new LocalEngineCandidateViewModel(x)).ToArray();
        _findApplication = findApplication ?? LocalVoiceEngines.FindApplication;
        _startApplication = startApplication ?? LocalVoiceEngines.StartApplication;
    }

    public LocalEngineCandidateViewModel[] Engines { get; }
    public ReactivePropertySlim<bool> IsBusy { get; } = new();
    public ReactivePropertySlim<string> Message { get; } = new("");
    public VoiceEngineConnection? SelectedConnection { get; private set; }

    public async Task Refresh(CancellationToken cancellationToken = default)
    {
        if (_disposed || IsBusy.Value) return;
        IsBusy.Value = true;
        Message.Value = "";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var token = linked.Token;
        try
        {
            var aquesTalkPlayer = AquesTalkPlayerEngine.Registered();
            await Task.WhenAll(Engines.Select(async entry =>
            {
                if (DownloadedEngine.Of(entry.Engine) is { } downloaded)
                {
                    CheckDownloaded(entry, downloaded);
                    // A download that was started before goes on, and can be stopped here too.
                    if (downloaded.IsDownloading) _ = Install(entry, downloaded, CancellationToken.None);
                    return;
                }
                entry.Status.Value = "確認中…";
                var registered = entry.Engine.IsAquesTalkPlayer ? aquesTalkPlayer : FindStoredConnection(entry);
                // A registered app stays where the user put it, even when another copy is found; a moved or removed
                // one is looked for again.
                string? path = entry.IsUserSelected ? entry.ApplicationPath.Value
                    : registered?.ApplicationPath is { Length: > 0 } stored && (File.Exists(stored) || Directory.Exists(stored)) ? stored
                    : await Task.Run(() => _findApplication(entry.Engine), token);
                token.ThrowIfCancellationRequested();
                entry.ApplicationPath.Value = path;
                entry.IsRegistered.Value = registered != null;
                if (entry.Engine.IsAquesTalkPlayer)
                {
                    await CheckAquesTalkPlayer(entry, registered, token);
                    return;
                }
                await Check(entry, registered ?? new VoiceEngineConnection { Url = entry.Engine.Url }, token);
            }));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex) { if (!_disposed) Message.Value = $"確認できませんでした: {ex.Message}"; }
        finally { IsBusy.Value = false; }
    }

    private static VoiceEngineConnection? FindStoredConnection(LocalEngineCandidateViewModel entry) =>
        VoiceEngineStore.FindByUrl(VoiceEngineStore.Load(), entry.Engine.Url);

    // Its files are all there is to check of an engine that this extension speaks itself.
    private static void CheckDownloaded(LocalEngineCandidateViewModel entry, DownloadedEngine engine)
    {
        bool installed = engine.IsInstalled;
        entry.IsRegistered.Value = engine.Registered() != null;
        entry.IsDownloading.Value = false;
        entry.ActionText.Value = installed ? LocalEngineCandidateViewModel.UseText : LocalEngineCandidateViewModel.DownloadText;
        entry.CanUse.Value = engine.Unsupported == null;
        entry.Status.Value = engine.Unsupported ?? (installed ? "使用できます。"
            : $"モデル（約{EngineFile.DescribeSize(engine.DownloadSize)}）をダウンロードすると使えます。");
    }

    // AquesTalkPlayer runs only to speak, so finding it and reading its presets is all there is to check.
    private static async Task CheckAquesTalkPlayer(LocalEngineCandidateViewModel entry, VoiceEngineConnection? stored,
        CancellationToken cancellationToken)
    {
        entry.ActionText.Value = LocalEngineCandidateViewModel.UseText;
        if (entry.ApplicationPath.Value is not { } path)
        {
            entry.Status.Value = "アプリが見つかりません。場所を指定してください。";
            entry.CanUse.Value = false;
            return;
        }
        try
        {
            var connection = await Task.Run(() => AquesTalkPlayerEngine.Discover(path, stored), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            entry.Status.Value = $"使用できます（{Version(connection)}プリセット {connection.Voices.Length} 件）";
            entry.CanUse.Value = true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            entry.Status.Value = ex.Message;
            entry.CanUse.Value = false;
        }
    }

    private async Task<bool> Check(LocalEngineCandidateViewModel entry, VoiceEngineConnection seed,
        CancellationToken cancellationToken)
    {
        entry.Connection = null;
        try
        {
            var connection = await HttpVoiceEngine.DiscoverAsync(seed, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            entry.Connection = connection;
            entry.Status.Value = connection.Version.Length > 0 ? $"起動しています（バージョン {connection.Version}）" : "起動しています。";
            entry.ActionText.Value = LocalEngineCandidateViewModel.UseText;
            entry.CanUse.Value = true;
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            entry.Status.Value = entry.ApplicationPath.Value != null
                ? "起動していません。" : "起動していません。アプリの場所を指定するか、起動してから再検索してください。";
            entry.ActionText.Value = LocalEngineCandidateViewModel.StartText;
            entry.CanUse.Value = entry.ApplicationPath.Value != null;
            return false;
        }
    }

    // The card already names the engine.
    private static string Version(VoiceEngineConnection connection) =>
        connection.Version.Length > 0 ? $"バージョン {connection.Version}・" : "";

    public void SelectApplication(LocalEngineCandidateViewModel entry, string path)
    {
        if (_disposed || IsBusy.Value) return;
        if (LocalVoiceEngines.ResolveChosenApplication(entry.Engine, path, LocalVoiceEngines.CurrentPlatform) is not { } application)
        {
            entry.Status.Value = "選択したフォルダーにアプリが見つかりません。";
            return;
        }
        entry.ApplicationPath.Value = application;
        entry.IsUserSelected = true;
        if (entry.Engine.IsAquesTalkPlayer)
        {
            // The presets are read when it is used.
            entry.Status.Value = "アプリを指定しました。";
            entry.CanUse.Value = true;
        }
        else if (entry.Connection == null)
        {
            entry.Status.Value = "アプリを指定しました。";
            entry.ActionText.Value = LocalEngineCandidateViewModel.StartText;
            entry.CanUse.Value = true;
        }
    }

    public async Task<bool> Use(LocalEngineCandidateViewModel entry, bool launch = true,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || IsBusy.Value) return false;
        // The other engines can still be used while one is downloaded.
        if (DownloadedEngine.Of(entry.Engine) is { } downloaded) return await Install(entry, downloaded, cancellationToken);
        IsBusy.Value = true;
        Message.Value = "";
        entry.Started = false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var token = linked.Token;
        try
        {
            if (entry.Engine.IsAquesTalkPlayer) return await UseAquesTalkPlayer(entry, cancellationToken, token);
            // Keep the original identity and creation permission throughout startup polling.
            var stored = FindStoredConnection(entry);
            // The app is kept with the engine, so that the next search starts it from there.
            var seed = (stored ?? new VoiceEngineConnection { Url = entry.Engine.Url }) with
            {
                ApplicationPath = entry.ApplicationPath.Value ?? stored?.ApplicationPath ?? ""
            };
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            waiting.CancelAfter(TimeSpan.FromSeconds(60));
            // Recheck before launch: another application may have started the same engine since the search.
            if (!await Check(entry, seed, waiting.Token))
            {
                if (entry.ApplicationPath.Value is not { } path)
                    throw new InvalidOperationException("アプリを起動してから再検索してください。");
                if (!launch)
                    throw new InvalidOperationException("エンジンが起動していません。アプリを起動するか、launch=trueを指定してください。");
                _startApplication(path);
                entry.Started = true;
                while (true)
                {
                    entry.Status.Value = "エンジンの起動を待っています…";
                    await Task.Delay(1000, waiting.Token);
                    if (await Check(entry, seed, waiting.Token)) break;
                }
            }
            waiting.Token.ThrowIfCancellationRequested();
            SelectedConnection = VoiceEngineStore.RegisterDiscovered(entry.Connection!, allowCreate: stored == null);
            entry.IsRegistered.Value = true;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            if (!_disposed) Message.Value = entry.Status.Value = "アプリの初期設定と起動状態を確認して、再検索してください。";
        }
        catch (Exception ex) { if (!_disposed) Message.Value = entry.Status.Value = $"接続できませんでした: {ex.Message}"; }
        finally { IsBusy.Value = false; }
        return false;
    }

    private async Task<bool> UseAquesTalkPlayer(LocalEngineCandidateViewModel entry, CancellationToken cancellationToken,
        CancellationToken token)
    {
        try
        {
            string path = entry.ApplicationPath.Value
                ?? throw new InvalidOperationException("AquesTalkPlayerの場所を「アプリの場所を指定…」で指定してください。");
            // Read the presets again: they may have changed in the app since the search. The fixed ID replaces an
            // earlier registration, so there is one AquesTalkPlayer.
            var connection = await Task.Run(() => AquesTalkPlayerEngine.Discover(path, AquesTalkPlayerEngine.Registered()), token);
            token.ThrowIfCancellationRequested();
            VoiceEngineStore.Save(connection);
            SelectedConnection = connection;
            entry.IsRegistered.Value = true;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex) { if (!_disposed) Message.Value = entry.Status.Value = $"追加できませんでした: {ex.Message}"; }
        return false;
    }

    // Downloads what the engine lacks and registers it. Leaving this page only stops showing it.
    private async Task<bool> Install(LocalEngineCandidateViewModel entry, DownloadedEngine engine, CancellationToken cancellationToken)
    {
        if (entry.IsDownloading.Value) return false;
        bool installed = engine.IsInstalled;
        Message.Value = "";
        entry.IsDownloading.Value = true;
        entry.CanUse.Value = false;
        IProgress<double> progress = new Progress<double>(value => { if (entry.IsDownloading.Value) Show(value); });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        using var watching = engine.Watch(progress.Report);
        string? problem = null;
        try
        {
            var installation = engine.InstallAsync();
            Show(engine.Progress);
            SelectedConnection = await installation.WaitAsync(linked.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { problem = "ダウンロードを中止しました。次は続きからダウンロードします。"; }
        catch (Exception ex) { problem = Message.Value = $"追加できませんでした: {ex.Message}"; }
        finally
        {
            if (!_disposed)
            {
                CheckDownloaded(entry, engine);
                if (problem != null) entry.Status.Value = problem;
            }
        }
        return false;

        void Show(double value)
        {
            entry.DownloadProgress.Value = value;
            entry.Status.Value = installed || value >= 1 ? "動作を確認しています…"
                : $"ダウンロードしています… {value:P0}（約{EngineFile.DescribeSize(engine.DownloadSize)}）";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
