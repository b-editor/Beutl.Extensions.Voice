using System.Text.Json.Nodes;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Services.Chibi;

namespace Beutl.Extensions.Voice.Services;

// The user's words for Chibi-TTS, which has no application to keep them, in VOICEVOX's format. It reads a word's reading and
// accent; the part of speech and priority are only kept.
internal static class ChibiUserDictionary
{
    private static readonly object s_lock = new();
    public static string FilePath => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "voice", "chibi-user-dictionary.json");

    public static JsonObject Load()
    {
        lock (s_lock)
        {
            if (!File.Exists(FilePath)) return [];
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonNode.Parse(stream) as JsonObject ?? throw new FormatException("Chibi-TTSのユーザー辞書を読み込めませんでした。");
        }
    }

    // Re-read under the mutex, so edits from other Beutl processes survive each change.
    public static T Change<T>(Func<JsonObject, T> change)
    {
        lock (s_lock)
        {
            using var mutex = new Mutex(false, "Beutl.Extensions.Voice.ChibiDictionary", new NamedWaitHandleOptions { CurrentSessionOnly = false });
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("別のBeutlが辞書を保存しています。もう一度操作してください。");
            }
            catch (AbandonedMutexException) { /* The file is replaced as a whole, so an interrupted writer leaves it intact. */ }
            string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var words = Load();
                T result = change(words);
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(temporary, words.ToJsonString());
                File.Move(temporary, FilePath, overwrite: true);
                return result;
            }
            finally
            {
                File.Delete(temporary);
                mutex.ReleaseMutex();
            }
        }
    }

    // chibi-yomi's own words with the user's, which come before them.
    public static ChibiWords AddTo(ChibiWords words)
    {
        var saved = VoiceDictionaryService.Parse(Load());
        if (saved.Length == 0) return words;
        words = new(words);
        foreach (var word in saved)
            if (word.Phrases is [var phrase]) words.Add(phrase.Surface, phrase.Pronunciation, Accent(phrase));
        return words;
    }

    // Whether Chibi-TTS can say the reading.
    public static bool IsReadable(VoiceDictionaryPhrase phrase) => new ChibiWords().Add(phrase.Surface, phrase.Pronunciation, null);

    // The word on its own, as it is said with its reading and accent.
    public static AudioQueryModel CreateQuery(VoiceDictionaryPhrase phrase) =>
        new() { AccentPhrases = [ChibiSpeaker.CreatePhrase(phrase.Pronunciation, Accent(phrase))] };

    // Chibi-TTS counts クゥ and the like as two morae where VOICEVOX counts one.
    private static int Accent(VoiceDictionaryPhrase phrase) =>
        ChibiKana.SplitMoras(string.Concat(DictionaryKana.Moras(phrase.Pronunciation).Take(phrase.AccentType))).Count;
}
