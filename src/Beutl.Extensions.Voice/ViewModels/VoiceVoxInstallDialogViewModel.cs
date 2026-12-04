using System.Reactive.Disposables;
using Beutl.Extensions.Voice.Services;
using Reactive.Bindings;

namespace Beutl.Extensions.Voice.ViewModels;

public class VoiceVoxInstallDialogViewModel
{
    public ReactiveProperty<bool> IsInstalling { get; } = new(false);
    public ReactivePropertySlim<bool> DoNotShowAgain { get; } = new(TtsLoader.Preferences.HideCoreInstallPrompt.Value);

    public ReactiveProperty<double> Progress { get; } = new(0);

    public ReactiveProperty<double> ProgressMax { get; } = new(1);

    public ReactiveProperty<bool> IsIndeterminate { get; } = new();

    public ReactiveProperty<string> Status { get; } = new("準備中");

    public ReactiveProperty<string> Error { get; } = new("");

    public ReactiveProperty<bool> IsCompleted { get; } = new();

    // The UI and MCP share one installation. Joining forwards the active installer's state into this dialog.
    public async Task Install()
    {
        IsInstalling.Value = true;
        try
        {
            using var subscriptions = new CompositeDisposable(
                CoreInstallService.Progress.Subscribe(value => Progress.Value = value),
                CoreInstallService.ProgressMax.Subscribe(value => ProgressMax.Value = value),
                CoreInstallService.IsIndeterminate.Subscribe(value => IsIndeterminate.Value = value),
                CoreInstallService.Status.Subscribe(value => Status.Value = value ?? ""),
                CoreInstallService.Error.Subscribe(value => Error.Value = value ?? ""),
                CoreInstallService.IsCompleted.Subscribe(value => IsCompleted.Value = value));
            CopyStatus();
            // This dialog is also the repair path for an existing but damaged Core installation, so keep the
            // installer's original behavior and reinstall when the user asks for it.
            await CoreInstallService.StartOrJoin(force: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Error.Value = ex.Message;
            IsCompleted.Value = true;
        }
        finally
        {
            IsInstalling.Value = false;
        }
    }

    public void Cancel()
    {
        if (IsInstalling.Value) CoreInstallService.Cancel();
    }

    private void CopyStatus()
    {
        Progress.Value = CoreInstallService.Progress.Value;
        ProgressMax.Value = CoreInstallService.ProgressMax.Value;
        IsIndeterminate.Value = CoreInstallService.IsIndeterminate.Value;
        Status.Value = CoreInstallService.Status.Value;
        Error.Value = CoreInstallService.Error.Value ?? "";
        IsCompleted.Value = CoreInstallService.IsCompleted.Value;
    }
}
