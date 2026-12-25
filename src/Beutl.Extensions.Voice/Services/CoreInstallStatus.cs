using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Services;

// What the MCP tools say of the installation of VOICEVOX Core.
internal sealed record CoreInstallStatus(
    string State, bool IsInstalled, bool IsLoaded, double Progress, bool IsIndeterminate,
    string Status, string Error)
{
    public static CoreInstallStatus Describe(RuntimeComponentInstaller? installer)
    {
        bool installed = VoiceVoxLoader.IsValidInstallation(VoiceVoxComponent.InstallPath);
        bool loaded = TtsLoader.VoiceVoxLoader.Value?.IsLoaded == true;
        bool canceled = installer?.Component is VoiceVoxComponent { IsCanceled: true };
        return installer?.Status switch
        {
            { State: RuntimeComponentState.Installing, Progress: var progress }
                => new(canceled ? "cancelling" : "installing", installed, loaded,
                    progress.Fraction ?? 0, progress.Fraction is null, DescribeProgress(progress), ""),
            { Failure: { } failure } => new("failed", installed, loaded, 0, false, "インストールできませんでした", failure.Message),
            _ when installed => new("installed", true, loaded, 1, false, "インストール済み", ""),
            _ when canceled => new("cancelled", false, loaded, 0, false, "キャンセルしました", ""),
            _ => new("not_installed", false, loaded, 0, false, "未インストール", ""),
        };
    }

    // In the words that the dialog shows as well.
    public static string DescribeProgress(RuntimeComponentProgress progress) => progress switch
    {
        { Text: { } text } => text,
        { Stage: RuntimeComponentInstallStage.Downloading, BytesTotal: { } total }
            => $"ダウンロード中 ({progress.BytesDone >> 20} / {total >> 20} MB)",
        _ => "準備中",
    };
}
