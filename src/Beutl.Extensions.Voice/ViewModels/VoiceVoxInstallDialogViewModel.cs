using Beutl.Extensions.Voice.Services;
using Beutl.RuntimeComponents;
using Reactive.Bindings;

namespace Beutl.Extensions.Voice.ViewModels;

// Shows what the installer of VOICEVOX Core does. Beutl's settings, its title bar and MCP show the same installation.
public class VoiceVoxInstallDialogViewModel
{
    public ReactiveProperty<bool> IsInstalling { get; } = new(false);
    public ReactivePropertySlim<bool> DoNotShowAgain { get; } = new(TtsLoader.Preferences.HideCoreInstallPrompt.Value);

    // From 0 to 1.
    public ReactiveProperty<double> Progress { get; } = new(0);

    public ReactiveProperty<bool> IsIndeterminate { get; } = new();

    public ReactiveProperty<string> Status { get; } = new("準備中");

    public ReactiveProperty<string> Error { get; } = new("");

    public ReactiveProperty<bool> IsCompleted { get; } = new();

    public async Task Install()
    {
        if (VoiceVoxComponentExtension.Installer is not { } installer) return;

        IsInstalling.Value = true;
        IsIndeterminate.Value = true;
        installer.StatusChanged += ShowProgress;
        RuntimeComponentResult result;
        try
        {
            // One that is under way already is joined.
            ShowProgress(installer.Status);
            // This dialog is also the repair path for an existing but damaged Core installation, so it is installed over what is there.
            result = await installer.InstallAsync(reinstall: true, CancellationToken.None);
        }
        finally
        {
            installer.StatusChanged -= ShowProgress;
        }

        IsIndeterminate.Value = false;
        if (result.IsInstalled)
        {
            Progress.Value = 1;
            Status.Value = "完了";
        }
        else if (result.Failure is { Kind: not RuntimeComponentFailureKind.Declined } failure)
        {
            Status.Value = "インストールできませんでした";
            Error.Value = failure.Message;
        }
        else
        {
            Status.Value = "キャンセルしました";
        }

        IsInstalling.Value = false;
        IsCompleted.Value = true;
    }

    public void Cancel()
    {
        if (IsInstalling.Value) VoiceVoxComponentExtension.Installer?.Cancel();
    }

    // Called on a thread of the pool.
    private void ShowProgress(RuntimeComponentStatus status)
    {
        if (status.State != RuntimeComponentState.Installing) return;

        Status.Value = CoreInstallStatus.DescribeProgress(status.Progress);
        IsIndeterminate.Value = status.Progress.Fraction is null;
        Progress.Value = status.Progress.Fraction ?? 0;
    }
}
