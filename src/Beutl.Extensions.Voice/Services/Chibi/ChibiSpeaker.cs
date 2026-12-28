// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
using System.Text;
using System.Text.Json;
using Beutl.Extensions.Voice.Models;

namespace Beutl.Extensions.Voice.Services.Chibi;

// Text to speech with the chibi models: chibi-yomi reads each sentence into accent phrases, whose accents can be edited, and
// chibi-tts speaks the phrases.
internal sealed class ChibiSpeaker(byte[] voiceModel, byte[] readingModel, string words)
{
    // Speech louder than this is scaled down as a whole instead of being clipped.
    private const float Peak = 0.99f;

    private readonly ChibiVoiceModel _voice = new(voiceModel);
    private readonly ChibiReadingModel _reader = new(readingModel);

    // The words that chibi-yomi itself comes with.
    public ChibiWords Words { get; } = ChibiWords.Parse(words);

    public string Version => _voice.Version;
    public string[] Voices => _voice.Voices;
    public int SampleRate => _voice.SampleRate;

    public List<AccentPhraseModel> Read(string text, ChibiWords words)
    {
        var phrases = new List<AccentPhraseModel>();
        foreach (string sentence in ChibiSentences.Split(text)) ReadSentence(sentence, words, phrases);
        return phrases;
    }

    private void ReadSentence(string sentence, ChibiWords words, List<AccentPhraseModel> phrases)
    {
        var (text, spans) = words.Find(sentence.Normalize(NormalizationForm.FormKC).Trim());
        if (_reader.Read(text, spans) is not { } reading)
        {
            foreach (string piece in ChibiSentences.Shorten(sentence)) ReadSentence(piece, words, phrases);
            return;
        }
        int first = phrases.Count;
        var moras = ChibiKana.SpellLongVowels(reading.Moras, reading.IsLong);
        var phrase = new AccentPhraseModel();
        bool fallsAfter = false;
        for (int i = 0; i < moras.Length; i++)
        {
            if (moras[i] is { } mora)
            {
                phrase.Moras.Add(CreateMora(mora));
                fallsAfter = reading.Falls[i];
                if (fallsAfter && phrase.Accent == 0) phrase.Accent = phrase.Moras.Count;
            }
            if (i + 1 < moras.Length && reading.Boundaries[i].Length == 0 || phrase.Moras.Count == 0) continue;
            if (phrase.Accent == 0) phrase.Accent = phrase.Moras.Count;
            if (fallsAfter) phrase.SetFallsAfter();
            if (i + 1 < moras.Length && reading.Boundaries[i] == "_") phrase.PauseMora = new() { Text = "、", Vowel = "pau" };
            phrases.Add(phrase);
            phrase = new();
            fallsAfter = false;
        }
        if (phrases.Count > first) phrases[^1].EndSentence(FinalMark(text));
    }

    // A word on its own: katakana, and the number of morae before the pitch falls, 0 where it does not.
    public static AccentPhraseModel CreatePhrase(string kana, int accent)
    {
        var moras = ChibiKana.SplitMoras(kana);
        var phrase = new AccentPhraseModel
        {
            Moras = ChibiKana.SpellLongVowels(moras, new bool[moras.Count]).OfType<string>().Select(CreateMora).ToList()
        };
        phrase.Accent = accent == 0 ? phrase.Moras.Count : accent;
        if (accent == phrase.Moras.Count) phrase.SetFallsAfter();
        phrase.EndSentence("_");
        return phrase;
    }

    private static MoraModel CreateMora(string text)
    {
        string[] phones = ChibiKana.Phones(text)!;
        return new() { Text = text, Consonant = phones.Length > 1 ? phones[0] : null, Vowel = phones[^1] };
    }

    // The mark after a sentence's last word.
    private static string FinalMark(string sentence)
    {
        int end = sentence.Length;
        while (end > 0 && !char.IsLetterOrDigit(sentence[end - 1]) && sentence[end - 1] != '_') end--;
        string marks = sentence[end..];
        return marks.Contains('?') ? "?" : marks.Contains('!') ? "!" : string.IsNullOrWhiteSpace(marks) ? "" : "_";
    }

    // The samples of the phrases, sentence by sentence. The parameters are those of ChibiVoiceModel.Speak, and `volume` scales
    // the samples.
    public float[] Speak(IReadOnlyList<AccentPhraseModel> phrases, int voice, float speed, float pitchShift, float pitchRange, float volume)
    {
        var utterances = new List<float[]>();
        var sentence = new List<AccentPhraseModel>();
        foreach (var phrase in phrases.Where(phrase => phrase.Moras.Count > 0))
        {
            sentence.Add(phrase);
            if (phrase.SentenceEnd() is not { } mark) continue;
            SpeakSentence(sentence, mark);
            sentence = [];
        }
        // Phrases edited by an MCP client can come without the end of their sentence.
        if (sentence.Count > 0) SpeakSentence(sentence, sentence[^1].IsInterrogative ? "?" : "_");
        float[] audio = [.. utterances.SelectMany(samples => samples)];
        float loudest = 0;
        foreach (float sample in audio) loudest = MathF.Max(loudest, MathF.Abs(sample));
        float scale = loudest * volume > Peak ? Peak / loudest : volume;
        if (scale != 1) for (int i = 0; i < audio.Length; i++) audio[i] *= scale;
        return audio;

        void SpeakSentence(List<AccentPhraseModel> part, string mark)
        {
            var (symbols, pitch) = ChibiPhonemes.Create(part, mark);
            if (_voice.Speak(symbols, pitch, voice, speed, pitchShift, pitchRange) is { } samples)
            {
                utterances.Add(samples);
                return;
            }
            if (part.Count == 1) throw new InvalidOperationException("文が長すぎて読み上げられません。「、」や「。」で区切ってください。");
            // Longer than the model speaks at once: cut it at the pause, or else the phrase, nearest to its middle.
            int split = Enumerable.Range(1, part.Count - 1)
                .MinBy(i => Math.Abs(2 * i - part.Count) + (part[i - 1].PauseMora == null ? part.Count : 0));
            SpeakSentence(part[..split], "_");
            SpeakSentence(part[split..], mark);
        }
    }
}

// What chibi-tts reads of a phrase beyond VOICEVOX's accent phrases, kept with the phrase in its AudioQuery.
internal static class ChibiPhraseExtensions
{
    // "?", "!", "_" for any other mark, or nothing, on the last phrase of a sentence.
    private const string SentenceEndKey = "sentence_end";
    // The accent with which the pitch falls after the phrase's last mora, which that accent does not tell from a flat phrase. It says
    // nothing any more once the accent is moved.
    private const string FallsAfterKey = "falls_after";

    public static string? SentenceEnd(this AccentPhraseModel phrase) =>
        Find(phrase, SentenceEndKey) is { ValueKind: JsonValueKind.String } value && value.GetString() is "?" or "!" or "_" or ""
            ? value.GetString() : null;

    public static void EndSentence(this AccentPhraseModel phrase, string mark)
    {
        (phrase.AdditionalProperties ??= [])[SentenceEndKey] = JsonSerializer.SerializeToElement(mark);
        phrase.IsInterrogative = mark == "?";
    }

    public static bool FallsAfter(this AccentPhraseModel phrase) =>
        Find(phrase, FallsAfterKey) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out int accent) && accent == phrase.Accent;

    public static void SetFallsAfter(this AccentPhraseModel phrase) =>
        (phrase.AdditionalProperties ??= [])[FallsAfterKey] = JsonSerializer.SerializeToElement(phrase.Accent);

    private static JsonElement? Find(AccentPhraseModel phrase, string key) =>
        phrase.AdditionalProperties?.TryGetValue(key, out var value) == true ? value : null;
}
