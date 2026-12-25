// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
namespace Beutl.Extensions.Voice.Services.Chibi;

// Katakana as chibi-tts speaks it: the phones of each mora, by the tables of chibi-yomi's layer1.rs.
internal static class ChibiKana
{
    private const string SmallKana = "ァィゥェォャュョヮ";
    private const string Vowels = "aiueo";

    // Each row lists the kana of a consonant before a, i, u, e and o.
    private static readonly (string Consonant, string Kana)[] s_rows =
    [
        ("", "ア イ ウ エ オ"), ("k", "カ キ ク ケ コ"), ("g", "ガ ギ グ ゲ ゴ"), ("s", "サ スィ ス セ ソ"), ("z", "ザ ズィ ズ ゼ ゾ"),
        ("t", "タ ティ トゥ テ ト"), ("d", "ダ ディ ドゥ デ ド"), ("n", "ナ ニ ヌ ネ ノ"), ("h", "ハ ヒ - ヘ ホ"), ("b", "バ ビ ブ ベ ボ"),
        ("p", "パ ピ プ ペ ポ"), ("m", "マ ミ ム メ モ"), ("y", "ヤ - ユ イェ ヨ"), ("r", "ラ リ ル レ ロ"), ("w", "ワ ウィ - ウェ ウォ"),
        ("f", "ファ フィ フ フェ フォ"), ("v", "ヴァ ヴィ ヴ ヴェ ヴォ"), ("ts", "ツァ ツィ ツ ツェ ツォ"), ("sh", "シャ シ シュ シェ ショ"),
        ("j", "ジャ ジ ジュ ジェ ジョ"), ("ch", "チャ チ チュ チェ チョ"), ("ky", "キャ - キュ キェ キョ"), ("gy", "ギャ - ギュ ギェ ギョ"),
        ("ny", "ニャ - ニュ ニェ ニョ"), ("hy", "ヒャ - ヒュ ヒェ ヒョ"), ("by", "ビャ - ビュ ビェ ビョ"), ("py", "ピャ - ピュ ピェ ピョ"),
        ("my", "ミャ - ミュ ミェ ミョ"), ("ry", "リャ - リュ リェ リョ"), ("fy", "フャ - フュ - フョ"), ("ty", "テャ - テュ - テョ"),
        ("dy", "デャ - デュ - デョ"), ("kw", "クァ クィ - クェ クォ"), ("gw", "グァ グィ - グェ グォ")
    ];

    // Kana spoken as another, as pairs.
    private const string Aliases = "ヂジ ヅズ ヰイ ヱエ ヲオ ァア ィイ ゥウ ェエ ォオ ャヤ ュユ ョヨ ヮワ";

    private static readonly Dictionary<string, string[]> s_phones = CreatePhones();

    private static Dictionary<string, string[]> CreatePhones()
    {
        var phones = new Dictionary<string, string[]> { ["ン"] = ["N"], ["ッ"] = ["cl"] };
        foreach (var (consonant, row) in s_rows)
        {
            string[] kana = row.Split(' ');
            for (int i = 0; i < kana.Length; i++)
                if (kana[i] != "-") phones[kana[i]] = consonant.Length == 0 ? [$"{Vowels[i]}"] : [consonant, $"{Vowels[i]}"];
        }
        foreach (string pair in Aliases.Split(' ')) phones[pair[..1]] = phones[pair[1..]];
        foreach (var (kana, other) in new[]
                 {
                     ("ヂャ", "ジャ"), ("ヂュ", "ジュ"), ("ヂェ", "ジェ"), ("ヂョ", "ジョ"), ("クヮ", "クァ"), ("グヮ", "グァ"),
                     ("ヷ", "ヴァ"), ("ヸ", "ヴィ"), ("ヹ", "ヴェ"), ("ヺ", "ヴォ")
                 }) phones[kana] = phones[other];
        return phones;
    }

    // The consonant, if any, and the vowel, N or cl of a mora; null for what is not one.
    public static string[]? Phones(string mora) => s_phones.GetValueOrDefault(mora);

    public static bool IsKatakana(string text) => text.Length > 0 && text.All(c => c is >= 'ァ' and <= 'ヺ' or 'ー');

    public static bool StartsWithSmallKana(string kana) => kana.Length > 0 && SmallKana.Contains(kana[0]);

    // ー, ッ and ン are morae of their own.
    public static List<string> SplitMoras(string kana)
    {
        var moras = new List<string>();
        for (int i = 0; i < kana.Length;)
        {
            int length = i + 1 < kana.Length && SmallKana.Contains(kana[i + 1]) && s_phones.ContainsKey(kana.Substring(i, 2)) ? 2 : 1;
            moras.Add(kana.Substring(i, length));
            i += length;
        }
        return moras;
    }

    // The morae with each long vowel written as the vowel itself, as VOICEVOX spells them: ー, and where `isLong` says so ウ
    // after an o and イ after an e. A mora with nothing to say, such as a ー with no vowel before it, is null.
    public static string?[] SpellLongVowels(IReadOnlyList<string> moras, IReadOnlyList<bool> isLong)
    {
        var spelled = new string?[moras.Count];
        string? before = null, vowel = null;
        for (int i = 0; i < spelled.Length; i++)
        {
            string? mora = moras[i];
            if (mora == "ー") mora = before == "N" ? "ン" : vowel == null ? null : VowelKana(vowel);
            else if (isLong[i] && (mora == "ウ" && before == "o" || mora == "イ" && before == "e")) mora = VowelKana(before);
            if (mora == null || Phones(mora) is not { } phones) continue;
            spelled[i] = mora;
            before = phones[^1];
            if (before.Length == 1 && Vowels.Contains(before)) vowel = before;
        }
        return spelled;
    }

    private static string VowelKana(string vowel) => "アイウエオ".Substring(Vowels.IndexOf(vowel, StringComparison.Ordinal), 1);
}
