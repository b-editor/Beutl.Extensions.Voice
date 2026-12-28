using Beutl.Extensions.Voice.Models;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Services;

// The models of Chibi-TTS, in the revisions that chibi-runtime 0.6.0 was released with. Beutl installs them into ~/.beutl/chibi-tts.
internal sealed class ChibiTtsComponent : EngineComponent
{
    // Saved by Beutl, so it stays the same.
    public const string ComponentId = "Beutl.Extensions.Voice.ChibiTts";

    // Replaced by tests.
    internal RuntimeComponentDownload[] Downloads { get; init; } =
    [
        VoiceVoxComponent.CreateDownload(
            "https://huggingface.co/simulacra-inc/chibi-tts/resolve/f1d97065f3bd87586e2af41aef24e9acc8569c95/chibi-runtime/chibi-tts-int8.gguf",
            5050656, "38b778d93e4defa6567f4ecf976be129b7e39ae456b16996d4a2fe670a248b66"),
        VoiceVoxComponent.CreateDownload(
            "https://huggingface.co/simulacra-inc/chibi-yomi/resolve/d76d99c3c193db5bdd3086cb1723e80fb70749fd/chibi-runtime/chibi-yomi-int8.gguf",
            11232544, "340682bf27f951d72f36e963c93589c1267a05eaee698f82f9c539dc345feebc"),
        VoiceVoxComponent.CreateDownload(
            "https://huggingface.co/simulacra-inc/chibi-yomi/resolve/d76d99c3c193db5bdd3086cb1723e80fb70749fd/words.tsv",
            193974, "81fe65501b38d1428b8b23b721163d4cd80a2add9789f30fa1b66f799c0e5c3e"),
    ];

    public override string Id => ComponentId;

    public override string DisplayName => ChibiTtsEngine.Name;

    public override bool IsInstalled => ChibiTtsEngine.IsInstalled;

    public override long DownloadSize => Downloads.Sum(download => download.Size ?? 0);

    protected override string Version => "0.1.0";

    protected override string EngineId => VoiceSettings.ChibiTtsEngineId;

    protected override string InstallPath => ChibiTtsEngine.InstallPath;

    protected override VoiceEngineConnection Discover(VoiceEngineConnection? registered) => ChibiTtsEngine.Discover(registered);

    protected override async Task PrepareAsync(
        RuntimeComponentInstallContext context, string work, string files, CancellationToken cancellationToken)
    {
        foreach (RuntimeComponentDownload download in Downloads)
            await context.DownloadAsync(download, Path.Combine(files, VoiceVoxComponent.GetFileName(download)), cancellationToken);
    }
}
