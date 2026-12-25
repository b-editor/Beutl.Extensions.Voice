// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
using Beutl.Extensions.Voice.Models;

namespace Beutl.Extensions.Voice.Services.Chibi;

// Accent phrases as the symbols and pitch values that chibi-tts reads (its layout ja-l1-1).
internal static class ChibiPhonemes
{
    private const int Low = 1, High = 2, Falling = 3;

    private static readonly HashSet<string> s_voiceless =
        ["k", "s", "t", "h", "p", "f", "sh", "ch", "ts", "ky", "hy", "py", "fy", "ty", "kw"];
    private static readonly HashSet<string> s_fricatives = ["s", "sh", "h", "f", "hy", "fy"];

    // `mark` ends the sentence: "?", "!", "_" for any other mark, or nothing. The first mora of a phrase is low and the rest
    // high, or only the first high, up to the one the pitch falls after.
    public static (string[] Symbols, int[] Pitch) Create(IReadOnlyList<AccentPhraseModel> phrases, string mark)
    {
        var symbols = new List<string> { "<bos>" };
        var pitch = new List<int> { 0 };
        for (int p = 0; p < phrases.Count; p++)
        {
            var phrase = phrases[p];
            int count = phrase.Moras.Count;
            // VOICEVOX writes a flat phrase as one accented on its last mora.
            int nucleus = phrase.Accent > 0 && phrase.Accent < count ? phrase.Accent : 0;
            for (int i = 0; i < count; i++)
            {
                int value = !IsHigh(i, nucleus) ? Low : i + 1 < count && !IsHigh(i + 1, nucleus) ? Falling : High;
                if (i + 1 == count && phrase.FallsAfter()) value = Falling;
                string mora = phrase.Moras[i].Text;
                foreach (string phone in ChibiKana.Phones(mora) ?? throw new InvalidOperationException($"Chibi-TTSが読めないモーラです: {mora}"))
                    Add(phone, value);
            }
            if (p + 1 < phrases.Count) Add(phrase.PauseMora == null ? "<sp>" : "_", 0);
        }
        if (mark.Length > 0) Add(mark, 0);
        Add("<eos>", 0);
        return (Devoice(symbols, pitch), pitch.ToArray());

        void Add(string symbol, int value)
        {
            symbols.Add(symbol);
            pitch.Add(value);
        }
    }

    private static bool IsHigh(int mora, int nucleus) => nucleus == 1 ? mora == 0 : mora > 0 && (nucleus == 0 || mora < nucleus);

    private sealed record Mora(string? Onset, int End, int Pitch)
    {
        public bool IsFinal { get; set; }
    }

    // chibi-tts's rule devoice-v2: i and u between voiceless consonants, and the u of a final す, lose their voice and are
    // written in capitals.
    private static string[] Devoice(List<string> symbols, List<int> pitch)
    {
        var moras = new List<Mora>();
        string? onset = null;
        for (int i = 1; i < symbols.Count; i++)
        {
            string symbol = symbols[i];
            if (symbol is "_" or "?" or "!" or "<eos>")
            {
                if (moras.Count > 0) moras[^1].IsFinal = true;
            }
            else if (symbol is "a" or "i" or "u" or "e" or "o" or "N" or "cl")
            {
                moras.Add(new(onset, i, pitch[i]));
                onset = null;
            }
            else if (symbol != "<sp>") onset = symbol;
        }
        var spoken = symbols.ToArray();
        bool previous = false;
        for (int k = 0; k < moras.Count; k++)
        {
            if (previous || !CanDevoice(k))
            {
                previous = false;
                continue;
            }
            // Of two in a row the second goes where a fricative begins it.
            if (!moras[k].IsFinal && k + 1 < moras.Count && s_fricatives.Contains(moras[k + 1].Onset ?? "") && CanDevoice(k + 1)) k++;
            spoken[moras[k].End] = spoken[moras[k].End].ToUpperInvariant();
            previous = true;
        }
        return spoken;

        bool CanDevoice(int k)
        {
            var mora = moras[k];
            string vowel = symbols[mora.End];
            if (vowel is not ("i" or "u") || !s_voiceless.Contains(mora.Onset ?? "")) return false;
            if (mora.IsFinal || k + 1 == moras.Count) return mora.Onset == "s" && vowel == "u";
            return mora.Pitch != Falling && symbols[moras[k + 1].End] != "cl" && s_voiceless.Contains(moras[k + 1].Onset ?? "");
        }
    }
}
