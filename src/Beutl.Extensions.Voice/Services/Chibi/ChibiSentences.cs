// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Beutl.Extensions.Voice.Services.Chibi;

// Cuts text into what chibi-yomi reads at a time, as chibi-tts's own front end does.
internal static partial class ChibiSentences
{
    private const string Ends = "。．！？!?…";
    private const string Opening = "「『（(【〈《“‘";
    private const string Closing = "」』）)】〉》\"'”’";

    // Sentences end after 。！？ and the like outside brackets, together with the closing brackets and marks right after them;
    // line breaks end one too. A text without a final mark ends as with 。.
    public static List<string> Split(string text)
    {
        var parts = new List<StringBuilder>();
        foreach (string line in Finished(text).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string chars = Spaces().Replace(line, " ").Trim();
            var current = new StringBuilder();
            int depth = 0;
            bool ended = false;
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (ended && (Closing.Contains(c) || Ends.Contains(c)))
                {
                    parts[^1].Append(c);
                    continue;
                }
                ended = false;
                current.Append(c);
                if (Opening.Contains(c)) depth++;
                else if (Closing.Contains(c) && depth > 0) depth--;
                else if (Ends.Contains(c) && depth == 0 && !IsDecimalPoint(chars, i))
                {
                    parts.Add(current);
                    current = new StringBuilder();
                    ended = true;
                }
            }
            if (!string.IsNullOrWhiteSpace(current.ToString())) parts.Add(current);
        }
        var sentences = new List<string>();
        foreach (var part in parts)
        {
            // Marks alone belong to the sentence before them.
            if (sentences.Count > 0 && !HasLetter(part.ToString())) sentences[^1] += part;
            else sentences.Add(part.ToString());
        }
        return sentences.Where(HasLetter).Select(sentence => sentence.Trim()).ToList();
    }

    // Smaller pieces of a sentence that is too long: after commas, or its two halves; none for a single character.
    public static string[] Shorten(string sentence)
    {
        string[] pieces = AfterCommas().Split(sentence).Where(piece => piece.Length > 0).ToArray();
        if (pieces.Length > 1) return pieces;
        int half = (sentence.Length + 1) / 2;
        if (half < sentence.Length && char.IsLowSurrogate(sentence[half])) half++;
        return half < sentence.Length ? [sentence[..half], sentence[half..]] : [];
    }

    private static string Finished(string text)
    {
        string body = text.TrimEnd();
        int end = body.Length;
        while (end > 0 && Closing.Contains(body[end - 1])) end--;
        return end == 0 || (Ends + "、，,").Contains(body[end - 1]) ? text : body + "。";
    }

    // A full-width ． between two digits (１．５) does not end a sentence.
    private static bool IsDecimalPoint(string text, int index) => text[index] == '．' && index > 0 && index + 1 < text.Length
        && char.IsDigit(text[index - 1]) && char.IsDigit(text[index + 1]);

    private static bool HasLetter(string text) => text.EnumerateRunes().Any(rune =>
        Rune.IsLetter(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber
            or UnicodeCategory.OtherNumber);

    [GeneratedRegex(@"[\s\uFEFF]+")]
    private static partial Regex Spaces();

    [GeneratedRegex("(?<=[、，,；;：:])")]
    private static partial Regex AfterCommas();
}
