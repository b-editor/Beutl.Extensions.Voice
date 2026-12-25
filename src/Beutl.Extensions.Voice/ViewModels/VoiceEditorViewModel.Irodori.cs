using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services;
using Beutl.Media.Decoding;
using Reactive.Bindings;

namespace Beutl.Extensions.Voice.ViewModels;

// Irodori-TTS's own values: captions that describe the delivery and, without a recording, the voice, and the seed; and the
// recordings whose voices it imitates.
public partial class VoiceEditorViewModel
{
    public ReactivePropertySlim<bool> IsIrodoriTts { get; } = new();
    // A server keeps its recordings itself.
    public ReactivePropertySlim<bool> CanAddReference { get; } = new();
    public ReactivePropertySlim<bool> CanDeleteReference { get; } = new();
    // Only a voice without a recording can be described.
    public ReactivePropertySlim<bool> CanDescribeVoice { get; } = new();
    public ReactivePropertySlim<string> IrodoriStyleCaption { get; } = new("");
    public ReactivePropertySlim<string> IrodoriVoiceCaption { get; } = new("");
    public ReactivePropertySlim<int> IrodoriSeed { get; } = new();

    // The host's decoders, which read recordings in any format that Beutl opens.
    protected virtual DecoderRegistry? Decoders => null;

    // Another seed gives another take of the same text.
    public void ChangeIrodoriSeed()
    {
        IrodoriSeed.Value = Random.Shared.Next();
        ConfirmEdit();
    }

    // Adds the voice of a recording and chooses it.
    public Task AddReference(string path) => ChangeReferences("追加", () =>
    {
        var decoders = Decoders ?? throw new InvalidOperationException("プロジェクトを開いてから追加してください。");
        return IrodoriTtsEngine.AddReference(Path.GetFileNameWithoutExtension(path),
            VoiceWave.Read(path, decoders, IrodoriTtsEngine.MaxReferenceSeconds));
    });

    public Task DeleteReference()
    {
        if (!CanDeleteReference.Value || SelectedVoice.Value?.SpeakerUuid is not { } name) return Task.CompletedTask;
        return ChangeReferences("削除", () =>
        {
            IrodoriTtsEngine.DeleteReference(name);
            return IrodoriTtsEngine.NoReferenceVoice;
        });
    }

    // `change` gives the voice to choose after it.
    private async Task ChangeReferences(string action, Func<string> change)
    {
        if (!CanAddReference.Value || IsConnecting.Value || _disposed) return;
        IsConnecting.Value = true;
        try
        {
            string voice = await Task.Run(() =>
            {
                string name = change();
                VoiceEngineStore.UpdateMetadata(IrodoriTtsEngine.Discover());
                return name;
            });
            if (_disposed || !CanAddReference.Value) return;
            RefreshEngines();
            SelectedVoice.Value = Voice.Value.FirstOrDefault(x => x.SpeakerUuid == voice);
            Message.Value = $"参照音声を{action}しました。";
        }
        catch (Exception ex) { Message.Value = $"参照音声を{action}できませんでした: {ex.Message}"; }
        finally { IsConnecting.Value = false; }
    }

    private IrodoriVoice? CaptureIrodoriVoice() => !IsIrodoriTts.Value ? null : new()
    {
        StyleCaption = IrodoriStyleCaption.Value?.Trim() ?? "", Seed = IrodoriSeed.Value,
        VoiceCaption = SelectedVoice.Value is { AcceptsVoiceCaption: false } ? "" : IrodoriVoiceCaption.Value?.Trim() ?? ""
    };

    private void ShowIrodoriVoice(IrodoriVoice voice)
    {
        IrodoriStyleCaption.Value = voice.StyleCaption;
        IrodoriVoiceCaption.Value = voice.VoiceCaption;
        IrodoriSeed.Value = voice.Seed;
    }
}
