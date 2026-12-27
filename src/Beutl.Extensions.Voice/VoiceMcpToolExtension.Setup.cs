using System.Text.Json;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services;
using Beutl.Extensions.Voice.ViewModels;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.Voice;

public sealed partial class VoiceMcpToolExtension
{
    // Replaced by tests to point discovery and setup at a local test engine.
    internal IReadOnlyList<LocalVoiceEngine> LocalEngines { get; set; } = LocalVoiceEngines.Available;
    internal Func<LocalVoiceEngine, string?> FindLocalEngineApplication { get; set; } = LocalVoiceEngines.FindApplication;
    internal Action<string> StartLocalEngine { get; set; } = LocalVoiceEngines.StartApplication;
    // A large download outlasts a tool call, which hosts and agents end after a minute or so.
    internal TimeSpan InstallWait { get; set; } = TimeSpan.FromSeconds(45);

    private async Task<McpToolResult> DiscoverEngines(CancellationToken cancellationToken)
    {
        using var model = new LocalEngineSetupViewModel(LocalEngines, FindLocalEngineApplication, _ => { });
        await model.Refresh(cancellationToken);
        var registered = VoiceEngineStore.Load();
        var aquesTalk = registered.FirstOrDefault(connection => connection.IsAquesTalkPlayer);
        return Json(new
        {
            platform = LocalVoiceEngines.CurrentPlatform,
            message = model.Message.Value,
            engines = model.Engines.Select(entry => DescribeLocalEngine(entry, registered, aquesTalk)).ToArray(),
            core = DescribeCoreInstall()
        });
    }

    private static object DescribeLocalEngine(LocalEngineCandidateViewModel entry, VoiceEngineConnection[] registered,
        VoiceEngineConnection? aquesTalk)
    {
        var engine = entry.Engine;
        if (!engine.HasApplication) return DescribeInstalledEngine(entry, engine.GetInstaller());
        var stored = engine.IsAquesTalkPlayer ? aquesTalk : VoiceEngineStore.FindByUrl(registered, engine.Url);
        // AquesTalkPlayer is not a running service. Its presets are read directly so setup can report how many exist.
        var live = engine.IsAquesTalkPlayer && entry.ApplicationPath.Value is { } path
            ? TryDiscoverAquesTalk(path, aquesTalk) : entry.Connection;
        string state = engine.IsAquesTalkPlayer
            ? entry.ApplicationPath.Value == null ? "not_found" : live != null ? "ready" : "error"
            : entry.Connection != null ? "running" : entry.ApplicationPath.Value != null ? "stopped" : "not_found";
        return new
        {
            engineKey = engine.Key, engine.Name, engine.ApplicationName, engine.Kind,
            url = engine.IsAquesTalkPlayer ? null : engine.Url,
            downloadUrl = engine.DownloadUrl,
            applicationPath = entry.ApplicationPath.Value,
            isRegistered = entry.IsRegistered.Value,
            engineId = stored?.Id,
            isRunning = engine.IsAquesTalkPlayer ? (bool?)null : entry.Connection != null,
            state,
            action = state is "running" or "ready" ? "use" : entry.ApplicationPath.Value != null ? "start" : "install",
            canSetUp = entry.CanUse.Value,
            version = (live ?? stored)?.Version,
            voiceCount = (live ?? stored)?.Voices.Length,
            detail = entry.Status.Value
        };
    }

    // This extension speaks these engines itself, from files that setup has Beutl install.
    private static object DescribeInstalledEngine(LocalEngineCandidateViewModel entry, RuntimeComponentInstaller installer)
    {
        var component = (EngineComponent)installer.Component;
        var stored = component.Registered();
        var status = installer.Status;
        bool installing = status.State == RuntimeComponentState.Installing;
        var (state, action) = component.FindObstacle() != null ? ("unsupported", null) : installing ? ("installing", "wait")
            : component.IsInstalled ? ("ready", "use") : (status.Failure != null ? "failed" : component.IsCanceled ? "cancelled" : "not_installed", (string?)"download");
        return new
        {
            engineKey = entry.Engine.Key, entry.Engine.Name, entry.Engine.ApplicationName, entry.Engine.Kind,
            url = (string?)null, downloadUrl = entry.Engine.DownloadUrl, applicationPath = (string?)null,
            isRegistered = stored != null, engineId = stored?.Id, isRunning = (bool?)null, state, action,
            downloadMegabytes = (long)Math.Ceiling(component.DownloadSize / 1e6),
            downloadProgress = installing ? DescribeProgress(status) : null,
            canSetUp = entry.CanUse.Value || installing, version = stored?.Version, voiceCount = stored?.Voices.Length, detail = entry.Status.Value
        };
    }

    // Null while something else than the download is done.
    private static double? DescribeProgress(RuntimeComponentStatus status) =>
        status.Progress.Fraction is { } fraction ? Math.Round(fraction, 3) : null;

    private async Task<McpToolResult> InstallEngine(LocalVoiceEngine engine, RuntimeComponentInstaller installer, CancellationToken cancellationToken)
    {
        var installation = installer.InstallAsync(reinstall: false, CancellationToken.None);
        await Task.WhenAny(installation, Task.Delay(InstallWait, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (!installation.IsCompleted)
            return Json(new
            {
                engineKey = engine.Key, engine.Kind, engine.Name, isRegistered = false, state = "installing",
                downloadProgress = DescribeProgress(installer.Status), detail = CoreInstallStatus.DescribeProgress(installer.Status.Progress),
                note = Listed("インストールはバックグラウンドで続きます。voice_discover_enginesで進捗を確認し、終わったら、voice_setup_engineをもう一度呼び出してください。")
            });
        var result = await installation;
        if (!result.IsInstalled)
            throw new InvalidOperationException(result.Failure is { Kind: RuntimeComponentFailureKind.Declined }
                ? $"{engine.Name}のインストールは中止されました。続けるかどうかをユーザーに確認してください。"
                : $"{engine.Name}をインストールできませんでした。{result.Failure?.Message}");
        var connection = await Task.Run(((EngineComponent)installer.Component).Register, cancellationToken);
        return Registered(engine, connection, isRunning: false, started: false, "使用できます。");
    }

    private static VoiceEngineConnection? TryDiscoverAquesTalk(string path, VoiceEngineConnection? registered)
    {
        try { return AquesTalkPlayerEngine.Discover(path, registered); }
        catch (Exception ex)
        {
            s_logger.LogDebug(ex, "Could not read the AquesTalkPlayer presets at {Path}", path);
            return null;
        }
    }

    private async Task<McpToolResult> SetupEngine(JsonElement arguments, CancellationToken cancellationToken)
    {
        string key = arguments.GetProperty("engineKey").GetString()!.Trim();
        var engine = LocalEngines.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"音声エンジン '{key}' は見つかりません。利用できるキー: {string.Join(", ", LocalEngines.Select(item => item.Key))}");
        bool launch = !arguments.TryGetProperty("launch", out var launchValue) || launchValue.GetBoolean();
        string? requestedPath = arguments.TryGetProperty("applicationPath", out var pathValue)
            ? pathValue.GetString()?.Trim() : null;
        if (requestedPath is { Length: 0 })
            throw new ArgumentException("applicationPathにはアプリまたはエンジンの場所を指定してください。");
        if (requestedPath != null && !engine.HasApplication)
            throw new ArgumentException($"{engine.Name}にはアプリの場所がありません。applicationPathを指定せずに呼び出してください。");
        if (!engine.HasApplication) return await InstallEngine(engine, engine.GetInstaller(), cancellationToken);
        if (requestedPath != null)
        {
            var resolved = LocalVoiceEngines.ResolveChosenApplication(engine, requestedPath, LocalVoiceEngines.CurrentPlatform);
            if (resolved == null || !LocalVoiceEngines.IsSupportedApplication(engine, resolved, LocalVoiceEngines.CurrentPlatform))
                throw new ArgumentException($"指定した場所に{engine.ApplicationName}が見つかりません: {requestedPath}");
        }

        using var model = new LocalEngineSetupViewModel([engine], FindLocalEngineApplication, StartLocalEngine);
        await model.Refresh(cancellationToken);
        var entry = model.Engines[0];
        if (requestedPath != null)
        {
            model.SelectApplication(entry, requestedPath);
            if (entry.ApplicationPath.Value == null)
                throw new InvalidOperationException(entry.Status.Value);
        }
        if (!entry.CanUse.Value)
        {
            string detail = model.Message.Value is { Length: > 0 } message ? message : entry.Status.Value;
            throw new InvalidOperationException(
                $"{engine.Name}をセットアップできません。{detail} 入手先: {engine.DownloadUrl}");
        }
        if (!engine.IsAquesTalkPlayer && entry.Connection == null && !launch)
            throw new InvalidOperationException(
                $"{engine.Name}は起動していません。アプリを起動するか、launch=trueでセットアップしてください。");

        // Use() rechecks the engine, applies the launch permission, waits for the app and registers it.
        if (!await model.Use(entry, launch, cancellationToken))
        {
            string detail = model.Message.Value is { Length: > 0 } message ? message : entry.Status.Value;
            throw new InvalidOperationException($"{engine.Name}をセットアップできません。{detail}");
        }

        var connection = model.SelectedConnection
            ?? throw new InvalidOperationException($"{engine.Name}を登録できませんでした。");
        return Registered(engine, connection, connection.IsHttp && entry.Connection != null, entry.Started, entry.Status.Value);
    }

    private static McpToolResult Registered(LocalVoiceEngine engine, VoiceEngineConnection connection, bool isRunning, bool started, string detail) =>
        Json(new
        {
            engineId = connection.Id, engineKey = engine.Key, connection.Kind,
            connection.Name, url = connection.IsHttp ? connection.Url : null,
            connection.ApplicationPath, connection.Version, connection.Capabilities,
            voiceCount = connection.Voices.Length,
            isRegistered = true, isRunning, started, detail
        });

    private static McpToolResult InstallCore(JsonElement arguments)
    {
        if (VoiceVoxComponentExtension.Installer is not { } installer)
            throw new InvalidOperationException("VOICEVOX Coreをインストールする拡張機能が読み込まれていません。");
        bool force = arguments.TryGetProperty("force", out var value) && value.GetBoolean();
        var installation = installer.InstallAsync(reinstall: force, CancellationToken.None);
        if (installation is { IsCompletedSuccessfully: true, Result.Failure: { } failure })
            throw new InvalidOperationException(failure.Message);
        var status = CoreInstallStatus.Describe(installer);
        // One that has just begun does not say so yet.
        if (!installation.IsCompleted && status.State != "installing")
            status = new("installing", status.IsInstalled, status.IsLoaded, 0, true, "準備中", "");
        return Json(new
        {
            state = status.State, status.IsInstalled, status.IsLoaded,
            status.Progress, status.IsIndeterminate, status.Status, status.Error,
            note = status.State == "installing"
                ? Listed("インストールはバックグラウンドで続きます。voice_list_enginesのcoreInstallで進捗を確認してください。")
                : null
        });
    }

    private static McpToolResult CancelCoreInstall()
    {
        var installer = VoiceVoxComponentExtension.Installer;
        bool cancelled = CoreInstallStatus.Describe(installer).State == "installing";
        // Also one that has just begun and does not say so yet.
        installer?.Cancel();
        var status = CoreInstallStatus.Describe(installer);
        return Json(new
        {
            cancelled, state = status.State, status.IsInstalled, status.IsLoaded,
            status.Progress, status.IsIndeterminate, status.Status, status.Error
        });
    }

    private static object DescribeCoreInstall()
    {
        var status = CoreInstallStatus.Describe(VoiceVoxComponentExtension.Installer);
        return new
        {
            state = status.State, status.IsInstalled, status.IsLoaded,
            status.Progress, status.IsIndeterminate, status.Status, status.Error
        };
    }
}
