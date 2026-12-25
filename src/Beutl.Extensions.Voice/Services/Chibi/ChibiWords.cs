// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
using System.Text;

namespace Beutl.Extensions.Voice.Services.Chibi;

// Words whose readings are given, as chibi-yomi's words.rs reads them: units, its dictionary of English words, and the
// user's own words. An English word is replaced by its kana before the model reads the sentence; any other word stays as it
// is written, and its kana take the place of those the model reads for its characters.
internal sealed class ChibiWords
{
    // Units written in letters, read right after a number.
    private static readonly Dictionary<string, string> s_units = new()
    {
        ["ft"] = "フィート", ["yd"] = "ヤード", ["oz"] = "オンス", ["lb"] = "ポンド", ["lbs"] = "ポンド", ["kL"] = "キロリットル",
        ["ms"] = "ミリ秒", ["sec"] = "秒", ["min"] = "分", ["mph"] = "マイル毎時", ["kV"] = "キロボルト", ["mA"] = "ミリアンペア",
        ["Wh"] = "ワットアワー", ["mAh"] = "ミリアンペアアワー", ["mH"] = "ミリヘンリー", ["kPa"] = "キロパスカル",
        ["MPa"] = "メガパスカル", ["GPa"] = "ギガパスカル", ["atm"] = "気圧", ["bar"] = "バール", ["kB"] = "キロバイト",
        ["bps"] = "ビーピーエス", ["kbps"] = "キロビーピーエス", ["Mbps"] = "メガビーピーエス", ["Gbps"] = "ギガビーピーエス",
        ["kJ"] = "キロジュール", ["MJ"] = "メガジュール", ["cal"] = "カロリー", ["eV"] = "エレクトロンボルト",
        ["keV"] = "キロエレクトロンボルト", ["MeV"] = "メガエレクトロンボルト", ["GeV"] = "ギガエレクトロンボルト",
        ["TeV"] = "テラエレクトロンボルト", ["Da"] = "ダルトン", ["kDa"] = "キロダルトン", ["lx"] = "ルクス", ["lm"] = "ルーメン",
        ["px"] = "ピクセル", ["pt"] = "ポイント", ["Gy"] = "グレイ", ["mGy"] = "ミリグレイ", ["Sv"] = "シーベルト",
        ["mSv"] = "ミリシーベルト", ["Bq"] = "ベクレル", ["kBq"] = "キロベクレル", ["kN"] = "キロニュートン"
    };

    private readonly record struct Reading(string Kana, int? Accent);
    private readonly record struct Run(int Start, int End);

    // English words and phrases by their lower case, and other words as they are written.
    private readonly Dictionary<string, Reading> _english, _others;
    private int _longestPhrase, _longestOther;

    public ChibiWords() => (_english, _others) = ([], []);

    public ChibiWords(ChibiWords words) => (_english, _others, _longestPhrase, _longestOther) =
        (new(words._english), new(words._others), words._longestPhrase, words._longestOther);

    // A file of chibi-yomi's: its first line, then a word, a tab and its kana a line.
    public static ChibiWords Parse(string tsv)
    {
        var lines = tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines is not ["chibi-yomi-words 2", ..]) throw new InvalidDataException("chibi-yomiの単語辞書の形式に対応していません。");
        var words = new ChibiWords();
        foreach (string line in lines.AsSpan(1))
            if (line.Split('\t') is [var word, var kana]) words.Add(word, kana, null);
        return words;
    }

    // Adds a word, or replaces its reading: katakana, and the number of morae before the pitch falls, 0 where it does not or
    // null to leave it to the model. False for a reading that cannot be spoken.
    public bool Add(string word, string kana, int? accent)
    {
        word = word.Normalize(NormalizationForm.FormKC).Trim();
        if (word.Length == 0 || !ChibiKana.IsKatakana(kana) || ChibiKana.StartsWithSmallKana(kana)
            || ChibiKana.SpellLongVowels(ChibiKana.SplitMoras(kana), new bool[kana.Length]).Contains(null)) return false;
        if (IsEnglish(word))
        {
            _longestPhrase = Math.Max(_longestPhrase, word.Split(' ').Length);
            _english[word.ToLowerInvariant()] = new(kana, accent);
        }
        else
        {
            _longestOther = Math.Max(_longestOther, word.Length);
            _others[word] = new(kana, accent);
        }
        return true;
    }

    // Four or more ASCII letters, since shorter words can change their reading with their case (IT and it), or a phrase of
    // words of any length.
    private static bool IsEnglish(string word) => word.Contains(' ')
        ? word.Split(' ').All(part => part.Length > 0 && part.All(char.IsAsciiLetter))
        : word.Length >= 4 && word.All(char.IsAsciiLetter);

    // `text`, a sentence in NFKC, as the model reads it, and the words whose kana it does not read itself. From left to right,
    // the longest word at each place is taken.
    public (string Text, List<ChibiWordSpan> Spans) Find(string text)
    {
        var runs = AsciiRuns(text);
        var output = new StringBuilder();
        var spans = new List<ChibiWordSpan>();
        // How much of the text is in the output, how many characters that has, and the first run that has not begun yet.
        int done = 0, count = 0, run = 0;
        for (int at = 0; at < text.Length; at++)
        {
            if (at < done || char.IsLowSurrogate(text[at])) continue;
            while (run < runs.Count && runs[run].Start < at) run++;
            bool atRun = run < runs.Count && runs[run].Start == at;
            var unit = atRun ? UnitAt(text, runs[run]) : null;
            var english = atRun && unit == null ? EnglishAt(text, runs, run) : null;
            var other = OtherAt(text, at);
            if (other?.End < (unit?.End ?? english?.End)) other = null;
            int start = at, end;
            string kana;
            int? accent = null;
            if (other is { } word) (end, kana, accent) = (word.End, word.Reading.Kana, word.Reading.Accent);
            else if (unit is { } letters) (start, end, kana) = letters;
            else if (english is { } phrase) (end, kana, accent) = (phrase.End, phrase.Reading.Kana, phrase.Reading.Accent);
            else continue;
            string between = text[done..start], written = other != null ? text[start..end] : kana;
            output.Append(between).Append(written);
            count += Characters(between);
            int next = count + Characters(written);
            if (other != null || accent != null) spans.Add(new(count, next, kana, accent));
            (done, count) = (end, next);
        }
        return (output.Append(text, done, text.Length - done).ToString(), spans);
    }

    private static int Characters(string text) => text.Count(c => !char.IsLowSurrogate(c));

    private static bool IsOtherLatin(char c) => c is >= 'À' and <= 'Ö' or >= 'Ø' and <= 'ö' or >= 'ø' and <= 'ɏ'
        or >= 'Ḁ' and <= 'ỿ' or >= '\u0300' and <= '\u036F';

    private static bool IsLatinOrDigit(char c) => char.IsAsciiLetterOrDigit(c) || IsOtherLatin(c);

    private static bool IsInsideRun(string text, int at) => at > 0 && at < text.Length && IsLatinOrDigit(text[at - 1]) && IsLatinOrDigit(text[at]);

    // The runs of Latin letters whose letters are all ASCII; one with another, such as Zürich, is left to the model.
    private static List<Run> AsciiRuns(string text)
    {
        var runs = new List<Run>();
        for (int i = 0; i < text.Length;)
        {
            int start = i;
            while (i < text.Length && (char.IsAsciiLetter(text[i]) || IsOtherLatin(text[i]))) i++;
            if (i == start) i++;
            else if (!text.AsSpan(start..i).ContainsAnyExceptInRange('\0', '\x7F')) runs.Add(new(start, i));
        }
        return runs;
    }

    // A unit right after a digit, or a digit and a space, which it takes the place of too, and before anything but a digit.
    private static (int Start, int End, string Kana)? UnitAt(string text, Run run)
    {
        var (start, end) = run;
        if (!s_units.TryGetValue(text[start..end], out string? kana) || end < text.Length && char.IsAsciiDigit(text[end])) return null;
        if (start >= 1 && char.IsAsciiDigit(text[start - 1])) return (start, end, kana);
        return start >= 2 && text[start - 1] == ' ' && char.IsAsciiDigit(text[start - 2]) ? (start - 1, end, kana) : null;
    }

    // The longest English phrase or word that starts at runs[first]. Spaces alone join the words of a phrase.
    private (int End, Reading Reading)? EnglishAt(string text, List<Run> runs, int first)
    {
        for (int count = Math.Min(_longestPhrase, runs.Count - first); count > 0; count--)
        {
            var words = runs.GetRange(first, count);
            if (Enumerable.Range(1, count - 1).Any(i => text.AsSpan(words[i - 1].End..words[i].Start).ContainsAnyExcept(' '))) continue;
            string key = string.Join(' ', words.Select(word => text[word.Start..word.End].ToLowerInvariant()));
            if (_english.TryGetValue(key, out var reading)) return (words[^1].End, reading);
        }
        return null;
    }

    // The longest other word written at `start`. One that starts or ends with a Latin letter or a digit is not found beside
    // another: the GPT of GPTs, the 3月 of 13月.
    private (int End, Reading Reading)? OtherAt(string text, int start)
    {
        if (_longestOther == 0 || IsInsideRun(text, start)) return null;
        for (int end = Math.Min(text.Length, start + _longestOther); end > start; end--)
            if (_others.TryGetValue(text[start..end], out var reading) && !IsInsideRun(text, end)) return (end, reading);
        return null;
    }
}
