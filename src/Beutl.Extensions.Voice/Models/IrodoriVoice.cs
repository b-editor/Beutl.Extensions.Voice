using System.Text.RegularExpressions;

namespace Beutl.Extensions.Voice.Models;

// What Irodori-TTS takes besides the text, the voice and the speed.
public sealed partial record IrodoriVoice
{
    // 話し方: how the whole text is spoken, in Japanese or English.
    public string StyleCaption { get; init; } = "";

    // 声の説明: who speaks, for a voice without reference audio.
    public string VoiceCaption { get; init; } = "";

    // The same seed gives the same speech, so what is added is what was previewed; another seed gives another take.
    public int Seed { get; init; }

    // Tags such as [soft breathy giggle] and <whisper>…</whisper> direct the delivery and are not read aloud.
    public static string RemoveTags(string text) => Tag().Replace(text, "");

    [GeneratedRegex(@"\[[^\[\]]*\]|</?(?:whisper|emphasis|soft|fast|slow|stress|forceful)>")]
    private static partial Regex Tag();
}
