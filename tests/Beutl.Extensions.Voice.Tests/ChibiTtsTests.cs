using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor.Observers;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Operators;
using Beutl.Extensions.Voice.Services;
using Beutl.Extensions.Voice.Services.Chibi;
using Beutl.Extensions.Voice.ViewModels;
using Beutl.Extensions.Voice.Views;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Tests;

// Chibi-TTS, which the extension speaks itself. Small models set by hand stand in for the released ones, and what is expected
// of the text and phonemes is what chibi-runtime 0.6.0 gives.
public class ChibiTtsTests
{
    private string _directory = null!;
    private string? _previousHome;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "voice-chibi-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        _previousHome = Environment.GetEnvironmentVariable("BEUTL_HOME");
        Environment.SetEnvironmentVariable("BEUTL_HOME", _directory);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("BEUTL_HOME", _previousHome);
        Directory.Delete(_directory, true);
    }

    private TestEditor Editor() => new(Path.Combine(_directory, "scene.bescene"));

    private static VoiceSettings Voice(string name = "mio") => new()
    {
        EngineId = VoiceSettings.ChibiTtsEngineId, EngineName = "Chibi-TTS", SpeakerUuid = name, SpeakerName = name, StyleName = "ノーマル"
    };

    private static string Describe(IEnumerable<AccentPhraseModel> phrases) => string.Concat(phrases.Select(phrase =>
        string.Concat(phrase.Moras.Select((mora, i) => mora.Text + (i + 1 == phrase.Accent && phrase.Accent < phrase.Moras.Count ? "'" : "")))
        + (phrase.FallsAfter() ? "'" : "") + (phrase.SentenceEnd() is { } mark ? $"[{mark}]" : phrase.PauseMora != null ? "_" : "/")));

    // The accent phrases of a reading written as chibi-yomi writes it: ' after the mora the pitch falls after.
    private static List<AccentPhraseModel> Phrases(string reading) => reading.Split('/', '_').Select((part, i) =>
    {
        int at = part.IndexOf('\'');
        var phrase = ChibiSpeaker.CreatePhrase(part.Replace("'", ""), at < 0 ? 0 : ChibiKana.SplitMoras(part[..at]).Count);
        int end = reading.Split('/', '_').Take(i + 1).Sum(x => x.Length + 1) - 1;
        if (end < reading.Length && reading[end] == '_') phrase.PauseMora = new() { Text = "、", Vowel = "pau" };
        return phrase;
    }).ToList();

    private static short[] Samples(byte[] wave)
    {
        Assert.That(VoiceWave.TryReadFormat(wave, out var format), Is.True);
        Assert.That((format.SampleRate, format.Channels, format.IsPcm16), Is.EqualTo((24000, 1, true)));
        return Enumerable.Range(0, format.DataLength / 2)
            .Select(i => BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(format.DataOffset + 2 * i))).ToArray();
    }

    // Samples between two pulses: the first shift by which the speech is like itself, as it is again by twice that shift.
    private static int Period(short[] samples)
    {
        double[] alike = Enumerable.Range(0, 300).Select(shift =>
            Enumerable.Range(samples.Length / 2, 2000).Sum(i => (double)samples[i] * samples[i - shift])).ToArray();
        int first = Enumerable.Range(40, 260).First(shift => alike[shift] > 0.7 * alike[40..].Max());
        return Enumerable.Range(first, 4).MaxBy(shift => alike[shift]);
    }

    private static async Task Settle()
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
    }

    private static void Capture(TopLevel topLevel, string name)
    {
        if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is not { } directory) return;
        Directory.CreateDirectory(directory);
        using var frame = topLevel.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(directory, name + ".png"), new PngBitmapEncoderOptions());
    }

    [TestCase("おはようございます。今日はいい天気ですね。", "おはようございます。|今日はいい天気ですね。")]
    [TestCase("「行こう！」と彼は言った。……本当に？", "「行こう！」と彼は言った。……|本当に？。")]
    [TestCase("え、\nそうなの？！\r\nびっくりした～", "え、|そうなの？！|びっくりした～。")]
    [TestCase("１．５倍の速さで読む", "１．５倍の速さで読む。")]
    [TestCase("……\n♪", "")]
    public void Text_is_cut_into_sentences(string text, string expected)
    {
        // A final mark is added only where the text has none.
        expected = expected.Replace("？。", "？");
        Assert.That(string.Join('|', ChibiSentences.Split(text)), Is.EqualTo(expected));
    }

    [Test]
    public void A_long_sentence_is_cut_after_commas_or_in_halves()
    {
        Assert.That(ChibiSentences.Shorten("雨が、降る"), Is.EqualTo(new[] { "雨が、", "降る" }));
        Assert.That(ChibiSentences.Shorten("雨が降る"), Is.EqualTo(new[] { "雨が", "降る" }));
        Assert.That(ChibiSentences.Shorten("あ𠮷い"), Is.EqualTo(new[] { "あ𠮷", "い" }), "A character of two UTF-16 units stays whole.");
        Assert.That(ChibiSentences.Shorten("雨"), Is.Empty);
    }

    [TestCase("ヘンコオヲ/プ'ッシュシマシタ", "!",
        "<bos>0 h1 e1 N2 k2 o2 o2 o2 <sp>0 p3 u3 cl1 sh1 U1 sh1 i1 m1 a1 sh1 I1 t1 a1 !0 <eos>0")]
    [TestCase("ハ'シヲ/モ'ッテ_ハシ'ヲ/ワタル", "_",
        "<bos>0 h3 a3 sh1 i1 o1 <sp>0 m3 o3 cl1 t1 e1 _0 h1 a1 sh3 i3 o1 <sp>0 w1 a1 t2 a2 r2 u2 _0 <eos>0")]
    [TestCase("ハシニ/スワリマ'スカ", "?", "<bos>0 h1 a1 sh2 i2 n2 i2 <sp>0 s1 u1 w2 a2 r2 i2 m3 a3 s1 U1 k1 a1 ?0 <eos>0")]
    [TestCase("ホントウニ'", "?", "<bos>0 h1 o1 N2 t2 o2 u2 n3 i3 ?0 <eos>0")]
    [TestCase("サ'ンキュート/イッテ_アイフォ'ーンデ/メールヲ/チェ'ックシタ", "_",
        "<bos>0 s3 a3 N1 ky1 u1 u1 t1 o1 <sp>0 i1 cl2 t2 e2 _0 a1 i2 f3 o3 o1 N1 d1 e1 <sp>0 m1 e1 e2 r2 u2 o2 <sp>0 ch3 e3 cl1 k1 u1 sh1 I1 t1 a1 _0 <eos>0")]
    [TestCase("ハンカクカタ'カナモ/ヨメマ'ス", "",
        "<bos>0 h1 a1 N2 k2 a2 k2 U2 k2 a2 t3 a3 k1 a1 n1 a1 m1 o1 <sp>0 y1 o1 m2 e2 m3 a3 s1 U1 <eos>0")]
    public void Phrases_become_the_symbols_the_voice_model_reads(string reading, string mark, string expected)
    {
        var (symbols, pitch) = ChibiPhonemes.Create(Phrases(reading), mark);
        Assert.That(string.Join(' ', symbols.Zip(pitch, (symbol, value) => symbol + value)), Is.EqualTo(expected));
    }

    // 橋 is told from 端 only by the fall after it, which goes away with the accent.
    [Test]
    public void Moving_the_accent_moves_the_final_fall()
    {
        var phrase = ChibiSpeaker.CreatePhrase("ハシ", 2);
        string Pitch() => string.Join(' ', ChibiPhonemes.Create([phrase], "").Pitch);
        Assert.That(Pitch(), Is.EqualTo("0 1 1 3 3 0"));
        phrase.Accent = 1;
        Assert.That(Pitch(), Is.EqualTo("0 3 3 1 1 0"));
        phrase = JsonSerializer.Deserialize<AccentPhraseModel>(JsonSerializer.Serialize(phrase))!;
        Assert.That(Pitch(), Is.EqualTo("0 3 3 1 1 0"));
        phrase.Accent = 2;
        Assert.That(Pitch(), Is.EqualTo("0 1 1 3 3 0"));
        phrase = ChibiSpeaker.CreatePhrase("ハシ", 0);
        Assert.That(Pitch(), Is.EqualTo("0 1 1 2 2 0"));
    }

    [Test]
    public void Long_vowels_are_written_as_the_vowel_like_voicevox()
    {
        bool[] none = new bool[6];
        Assert.That(ChibiKana.SpellLongVowels(["メ", "ー", "ル", "ン", "ー", "ッ"], none), Is.EqualTo(new[] { "メ", "エ", "ル", "ン", "ン", "ッ" }));
        Assert.That(ChibiKana.SpellLongVowels(["ト", "ウ", "ケ", "イ", "ウ"], [false, true, false, true, false]),
            Is.EqualTo(new[] { "ト", "オ", "ケ", "エ", "ウ" }));
        Assert.That(ChibiKana.SpellLongVowels(["ト", "ウ"], none), Is.EqualTo(new[] { "ト", "ウ" }), "Only what the model says is long.");
        Assert.That(ChibiKana.SpellLongVowels(["ー", "ア"], none), Is.EqualTo(new[] { null, "ア" }), "Nothing comes before it to lengthen.");
        Assert.Throws<InvalidOperationException>(() => ChibiPhonemes.Create([new() { Moras = [new() { Text = "漢" }] }], ""));
    }

    [Test]
    public void Words_are_found_like_chibi_yomi_finds_them()
    {
        var words = ChibiWords.Parse("chibi-yomi-words 2\nword\tワード\nthank\tサンク\nthank you\tサンキュー\n");
        Assert.That(words.Find("Wordとkeyword、word2、WORD").Text, Is.EqualTo("ワードとkeyword、ワード2、ワード"));
        Assert.That(words.Find("THANK  YOUとThank, you").Text, Is.EqualTo("サンキューとサンク, you"));
        Assert.That(words.Find("12kVと30 mphと5kV2とkV").Text, Is.EqualTo("12キロボルトと30マイル毎時と5kV2とkV"));
        Assert.That(words.Find("Zürich").Spans, Is.Empty);

        // The user's words come before the dictionary's and leave it as it was.
        var own = new ChibiWords(words);
        Assert.That(own.Add("東京都", "トーキョート", 3), Is.True);
        Assert.That(own.Add("京都", "キョート", 1), Is.True);
        Assert.That(own.Add("ＧＰＴ", "ジーピーティー", null), Is.True);
        Assert.That(own.Add("word", "コトバ", 3), Is.True);
        var (text, spans) = own.Find("東京都と京都でGPTとGPTsのword");
        Assert.That(text, Is.EqualTo("東京都と京都でGPTとGPTsのコトバ"));
        Assert.That(spans, Is.EqualTo(new ChibiWordSpan[]
        {
            new(0, 3, "トーキョート", 3), new(4, 6, "キョート", 1), new(7, 10, "ジーピーティー", null), new(16, 19, "コトバ", 3)
        }));
        Assert.That(words.Find("東京都のword").Text, Is.EqualTo("東京都のワード"));
        Assert.That(own.Add("今日", "ょう", 0), Is.False);
        Assert.That(own.Add("今日", "ョウ", 0), Is.False);
        Assert.That(own.Add("", "キョウ", 0), Is.False);
        Assert.Throws<InvalidDataException>(() => ChibiWords.Parse("word\tワード\n"));
    }

    [Test]
    public void A_given_word_replaces_the_kana_and_the_accent_the_model_reads()
    {
        var (kana, places) = ChibiReadingModel.TakeKana([("フ", 0), ("カ", 0), ("ズ", 1), ("サ", 2), ("ン", 3)], [new(0, 2, "フカツ", 2)]);
        Assert.That(kana, Is.EqualTo("フカツサン"));
        Assert.That(places, Is.EqualTo(new[] { (0, 3) }));
        var reading = new ChibiReading(["ア", "フ", "カ", "ツ", "サ", "ン"], [true, true, false, false, true, false], ["", "/", "", "", "", ""], new bool[6]);
        ChibiReadingModel.TakeAccents(reading, [(1, 4)], [new(1, 3, "フカツ", 2)]);
        Assert.That(reading.Boundaries, Is.EqualTo(new[] { "/", "", "", "", "", "" }), "A word with an accent starts a phrase and is not cut.");
        Assert.That(reading.Falls, Is.EqualTo(new[] { true, false, true, false, false, false }), "Its accent is the only one in its phrase.");
    }

    [Test]
    public async Task Text_is_read_into_accent_phrases_and_spoken()
    {
        using var models = new ChibiTestModels();
        var connection = await models.Install();
        Assert.That(connection.Voices.Select(voice => voice.Name), Is.EqualTo(new[] { "yamato", "mio" }));
        Assert.That(connection.Version, Is.EqualTo("0.0.1"));

        var query = await VoiceSynthesisService.CreateQueryAsync("雨がね、降る？王が降る。", Voice());
        Assert.That(Describe(query.AccentPhrases), Is.EqualTo("ア'メガ/ネ_フル[?]オオガ/フル[_]"));
        Assert.That(query.AccentPhrases.Select(phrase => phrase.IsInterrogative), Is.EqualTo(new[] { false, false, true, false, false }));
        // What chibi-tts reads beyond VOICEVOX's phrases survives in the project file.
        string json = JsonSerializer.Serialize(query, VoiceSynthesisService.JsonOptions);
        Assert.That(Describe(JsonSerializer.Deserialize<AudioQueryModel>(json)!.AccentPhrases), Is.EqualTo(Describe(query.AccentPhrases)));

        var output = await VoiceSynthesisService.SynthesizeAsync("雨が降る。", Voice() with { PrePhonemeLength = 0.5, PostPhonemeLength = 0.25 }, null);
        var samples = Samples(output.Wave);
        // <bos> a m e g a <sp> f u r u _ <eos>, less the silence at both edges, which has the lengths asked for instead.
        int spoken = 13 * ChibiTestModels.FramesOfSymbol * ChibiTestModels.Hop;
        Assert.That(samples.Length - 18000, Is.InRange(spoken - 2500, spoken));
        Assert.That(samples.Take(10000), Has.All.Zero);
        Assert.That(Period(samples), Is.EqualTo(120).Within(1), "24 kHz at 200 Hz.");
        Assert.That(output.Settings.EngineVersion, Is.EqualTo("0.0.1"));
        Assert.That(output.Resampling, Is.Null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("……", Voice(), null));
        Assert.That(error!.Message, Does.Contain("読める文字がありません"));
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("雨", Voice("nobody"), null));
        Assert.That(error!.Message, Does.Contain("話者を選び直して"));
    }

    [Test]
    public async Task Tuning_changes_the_speed_pitch_and_volume()
    {
        using var models = new ChibiTestModels();
        await models.Install();
        async Task<short[]> Speak(VoiceSettings settings) =>
            Samples((await VoiceSynthesisService.SynthesizeAsync("雨が降る。", settings with { PrePhonemeLength = 0, PostPhonemeLength = 0 }, null)).Wave);
        var normal = await Speak(Voice());
        Assert.That((await Speak(Voice() with { SpeedScale = 2 })).Length, Is.EqualTo(normal.Length / 2).Within(600));
        // As in VOICEVOX, whose scale multiplies the logarithm of the pitch: 200 Hz ^ (2 ^ 0.15) = 358 Hz.
        Assert.That(Period(await Speak(Voice() with { PitchScale = 0.15 })), Is.EqualTo(24000 / 358).Within(1));
        Assert.That((await Speak(Voice() with { VolumeScale = 0.5 })).Max(), Is.EqualTo(normal.Max() / 2).Within(200));
        Assert.That((await Speak(Voice() with { VolumeScale = 100 })).Max(), Is.EqualTo(0.99 * short.MaxValue).Within(100), "Loud speech is scaled down, not clipped.");
        Assert.That(await Speak(Voice()), Is.EqualTo(normal), "The same request gives the same samples.");
    }

    [Test]
    public async Task Text_longer_than_the_models_take_is_read_and_spoken_in_parts()
    {
        using var models = new ChibiTestModels();
        await models.Install();
        // The reading model takes 24 characters and the voice model 36 symbols.
        string text = string.Concat(Enumerable.Repeat("雨が", 20)) + "降る。";
        var query = await VoiceSynthesisService.CreateQueryAsync(text, Voice());
        Assert.That(string.Concat(query.AccentPhrases.SelectMany(phrase => phrase.Moras).Select(mora => mora.Text)),
            Is.EqualTo(string.Concat(Enumerable.Repeat("アメガ", 20)) + "フル"));
        var samples = Samples((await VoiceSynthesisService.SynthesizeAsync(text, Voice(), query)).Wave);
        Assert.That(samples.Length, Is.GreaterThan(20 * 5 * ChibiTestModels.FramesOfSymbol * ChibiTestModels.Hop));

        query.AccentPhrases = [new() { Accent = 60, Moras = Enumerable.Range(0, 60).Select(_ => new MoraModel { Text = "ア", Vowel = "a" }).ToList() }];
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync(text, Voice(), query));
        Assert.That(error!.Message, Does.Contain("区切って"));
    }

    [AvaloniaTest]
    public async Task Settings_page_installs_and_registers_the_models()
    {
        using var models = new ChibiTestModels { Damaged = true };
        using var model = new LocalEngineSetupViewModel(LocalVoiceEngines.Known.Where(engine => engine.IsChibiTts));
        await model.Refresh();
        var entry = model.Engines.Single();
        Assert.That(entry.Status.Value, Does.Contain("ダウンロードすると使えます"));
        Assert.That(entry.ActionText.Value, Is.EqualTo("ダウンロードして使う"));
        Assert.That(entry.CanUse.Value, Is.True);
        Assert.That(models.Requests, Is.Zero, "Searching downloads nothing.");

        Assert.That(await model.Use(entry), Is.False);
        Assert.That(entry.Status.Value, Does.StartWith("インストールできませんでした: "));
        Assert.That(VoiceEngineStore.Load(), Is.Empty);
        Assert.That(Directory.Exists(ChibiTtsEngine.InstallPath), Is.False);
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("雨", Voice(), null));
        Assert.That(missing!.Message, Does.Contain("「設定」"));

        models.Damaged = false;
        Assert.That(await model.Use(entry), Is.True, entry.Status.Value);
        var saved = VoiceEngineStore.Load().Single();
        Assert.That(saved.Id, Is.EqualTo("chibi-tts"));
        Assert.That(model.SelectedConnection!.Id, Is.EqualTo(saved.Id));
        Assert.That(saved.Location, Is.EqualTo(ChibiTtsEngine.InstallPath));
        Assert.That((saved.Capabilities.EditAccent, saved.Capabilities.EditPitch), Is.EqualTo((true, false)));
        Assert.That(entry.ActionText.Value, Is.EqualTo("読み上げで使う"));

        int requests = models.Requests;
        Assert.That(await model.Use(entry), Is.True);
        Assert.That(models.Requests, Is.EqualTo(requests), "What is there is not downloaded again.");
        Assert.That(VoiceEngineStore.Load(), Has.Length.EqualTo(1));

        // As Beutl's settings do. The models that were loaded are not spoken with any more.
        var installer = ChibiTtsComponentExtension.Installer!;
        var installed = await installer.Component.FindInstalledAsync(default);
        Assert.That(installed, Is.EqualTo(new RuntimeComponentInfo("0.1.0", ChibiTtsEngine.InstallPath)));
        Assert.That((await installer.Component.FindReleaseAsync(installed! with { Version = "0.0.9" }, null!, default))!.IsUpdate, Is.True);
        await installer.UninstallAsync(default);
        Assert.That((Directory.Exists(ChibiTtsEngine.InstallPath), VoiceEngineStore.Load().Length), Is.EqualTo((false, 0)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceSynthesisService.SynthesizeAsync("雨", Voice(), null));
    }

    [AvaloniaTest]
    public async Task Speech_tab_adds_edited_accents_and_the_controller_regenerates_them()
    {
        using var models = new ChibiTestModels();
        await models.Install();
        using var editor = Editor();
        using var observer = new CoreObjectOperationObserver(null, editor.Scene, editor.Sequence);
        using var subscription = editor.History.Subscribe(observer);
        using var model = new TtsTabViewModel(new(), editor);
        model.SelectedEngine.Value = model.Engines.Value.Single(engine => engine.IsChibiTts);
        Assert.That(model.CanEditAccent.Value, Is.True);
        Assert.That(model.CanEditConnection.Value, Is.False);
        model.SelectedVoice.Value = model.Voice.Value[1];
        Assert.That(model.SelectedStyle.Value?.Name, Is.EqualTo("ノーマル"));
        model.Text.Value = "雨が降る。";
        await model.CreateQuery();
        Assert.That(Describe(model.AudioQuery.Value!.AccentPhrases), Is.EqualTo("ア'メガ/フル[_]"));
        await model.ChangeAccent(0, 2);
        Assert.That(Describe(model.AudioQuery.Value!.AccentPhrases), Is.EqualTo("アメ'ガ/フル[_]"));
        model.SpeedScale.Value = 1.5;
        model.PresetName.Value = "ちびの声";
        model.AddPreset();
        await model.Generate();
        var element = editor.Scene.Children.Single();
        var controller = element.Objects.OfType<TtsController>().Single();
        var generation = controller.Generation.Value!;
        Assert.That(generation.Settings.IsChibiTts, Is.True);
        Assert.That(generation.Settings.SpeedScale, Is.EqualTo(1.5));
        Assert.That(generation.AudioQueryJson, Does.Contain("sentence_end"));
        Assert.That(element.Objects.OfType<SourceSound>().Single().Effect.Value, Is.Null.Or.Property("Children").Empty, "24 kHz speech needs no resampling.");

        using var details = TtsControllerTests.CreateModel(editor, controller);
        Assert.That(Describe(details.AudioQuery.Value!.AccentPhrases), Is.EqualTo("アメ'ガ/フル[_]"));
        var before = element.Length.Value;
        details.SpeedScale.Value = 0.75;
        details.ConfirmEdit();
        await details.Regenerate();
        Assert.That(details.Message.Value, Is.EqualTo("音声を再生成しました。"));
        Assert.That(element.Length.Value, Is.GreaterThan(before));
        Assert.That(controller.Generation.Value!.AudioQueryJson, Does.Contain("\"accent\":2"));
        Assert.That(editor.History.Undo(), Is.True);
        Assert.That(element.Length.Value, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task Dictionary_words_are_kept_edited_and_spoken()
    {
        using var models = new ChibiTestModels();
        var engine = await models.Install();
        using var dictionary = new VoiceDictionaryViewModel();
        Assert.That(dictionary.Engines.Value.Select(x => x.Id), Does.Contain(engine.Id));
        await dictionary.ChooseEngine(dictionary.Engines.Value.Single(x => x.IsChibiTts));
        Assert.That(dictionary.HasDictionary.Value, Is.True, dictionary.Message.Value);
        await dictionary.NewWord();
        dictionary.Phrases[0].Surface.Value = "雨";
        dictionary.Phrases[0].Pronunciation.Value = "アメ";
        dictionary.Phrases[0].Accent.Value = 2;
        Assert.That(await dictionary.Save(), Is.True, dictionary.Message.Value);
        Assert.That(dictionary.VisibleWords.Value.Single().Surface, Is.EqualTo("雨"));

        var query = await VoiceSynthesisService.CreateQueryAsync("雨が降る。", Voice());
        Assert.That(Describe(query.AccentPhrases), Is.EqualTo("アメ'ガ/フル[_]"));
        var word = (await VoiceDictionaryService.LoadAsync(engine)).Single();
        var preview = await VoiceDictionaryService.PreviewAsync(engine, word, Voice());
        Assert.That(Describe(preview.Query!.AccentPhrases), Is.EqualTo("アメ'[_]"), "The pitch falls after the word.");
        Assert.That(preview.Wave, Has.Length.GreaterThan(1000));

        // The file has VOICEVOX's format, so words move between the engines.
        string exported = VoiceDictionaryService.Export([word]);
        Assert.That(JsonNode.Parse(exported)![word.Id.ToString()]!["pronunciation"]!.GetValue<string>(), Is.EqualTo("アメ"));
        await VoiceDictionaryService.DeleteAsync(engine, word.Id);
        Assert.That(Describe((await VoiceSynthesisService.CreateQueryAsync("雨が降る。", Voice())).AccentPhrases), Is.EqualTo("ア'メガ/フル[_]"));
        var entries = VoiceDictionaryService.PrepareImport(exported, engine, []);
        Assert.That(entries.Single().Error, Is.Null);
        await VoiceDictionaryService.ImportAsync(engine, entries.Select(entry => entry.Word!), overwrite: false);
        Assert.That((await VoiceDictionaryService.LoadAsync(engine)).Single().Id, Is.EqualTo(word.Id));

        var unreadable = VoiceDictionaryWord.Create(Guid.NewGuid(), [new("何", "ャア", 0)], DictionaryWordType.All[0], 5, compound: false);
        await Assert.ThrowsAsync<ArgumentException>(() => VoiceDictionaryService.SaveAsync(engine, null, unreadable));
        unreadable = VoiceDictionaryWord.Create(Guid.NewGuid(), [new("何", "ーア", 0)], DictionaryWordType.All[0], 5, compound: false);
        await Assert.ThrowsAsync<ArgumentException>(() => VoiceDictionaryService.PreviewAsync(engine, unreadable, Voice()), "It is not said without its start.");
        VoiceEngineStore.Delete(engine.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => VoiceDictionaryService.LoadAsync(engine));
    }

    [AvaloniaTest]
    public async Task Mcp_downloads_lists_and_speaks_it()
    {
        using var models = new ChibiTestModels();
        var extension = new VoiceMcpToolExtension { LocalEngines = LocalVoiceEngines.Known.Where(engine => engine.IsChibiTts).ToArray() };
        using var editor = Editor();
        async Task<JsonElement> Invoke(string name, object arguments)
        {
            var result = await extension.InvokeAsync(new McpToolCall(name,
                JsonSerializer.SerializeToElement(arguments, new JsonSerializerOptions(JsonSerializerDefaults.Web)), editor, new Services()), default);
            Assert.That(result.IsError, Is.False, string.Join("\n", result.Content.OfType<McpTextContent>().Select(x => x.Text)));
            return result.StructuredContent!.Value;
        }

        var found = (await Invoke("voice_discover_engines", new { })).GetProperty("engines")[0];
        Assert.That(found.GetProperty("kind").GetString(), Is.EqualTo("chibi-tts"));
        Assert.That(found.GetProperty("state").GetString(), Is.EqualTo("not_installed"));
        Assert.That(found.GetProperty("action").GetString(), Is.EqualTo("download"));
        Assert.That(found.GetProperty("canSetUp").GetBoolean(), Is.True);
        var set = await Invoke("voice_setup_engine", new { engineKey = "chibi-tts", launch = false });
        Assert.That(set.GetProperty("engineId").GetString(), Is.EqualTo("chibi-tts"));
        Assert.That(set.GetProperty("isRunning").GetBoolean(), Is.False);
        found = (await Invoke("voice_discover_engines", new { })).GetProperty("engines")[0];
        Assert.That(found.GetProperty("state").GetString(), Is.EqualTo("ready"));
        Assert.That(found.GetProperty("isRegistered").GetBoolean(), Is.True);
        var listed = (await Invoke("voice_list_engines", new { })).GetProperty("engines")[1];
        Assert.That(listed.GetProperty("kind").GetString(), Is.EqualTo("chibi-tts"));
        Assert.That(listed.GetProperty("url").ValueKind, Is.EqualTo(JsonValueKind.Null));
        var voices = await Invoke("voice_list_voices", new { engineId = "chibi-tts" });
        Assert.That(voices.GetProperty("voices").GetArrayLength(), Is.EqualTo(2));

        var voice = new { engineId = "chibi-tts", speakerUuid = "mio", styleId = 0 };
        var analysis = (await Invoke("voice_analyze", new { text = "雨が降る。", voice })).GetProperty("analysis");
        var edited = JsonNode.Parse(analysis.GetRawText())!;
        edited["audioQuery"]!["accent_phrases"]![0]!["accent"] = 2;
        var speech = await Invoke("voice_generate", new { text = "雨が降る。", voice, analysis = edited });
        var controller = editor.Scene.Children.Single().Objects.OfType<TtsController>().Single();
        Assert.That(speech.GetProperty("settings").GetProperty("engineId").GetString(), Is.EqualTo("chibi-tts"));
        Assert.That(controller.Generation.Value!.AudioQueryJson, Does.Contain("\"accent\":2"));
    }

    private sealed class Services : IEditorContextServices
    {
        public IExtensionProvider ExtensionProvider => throw new NotSupportedException();
        public bool TryGetService<T>([NotNullWhen(true)] out T? service) where T : class
        {
            service = null;
            return false;
        }
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(460, true)]
    public async Task Speech_page_renders_its_tuning_and_accents(int width, bool light)
    {
        using var models = new ChibiTestModels();
        await models.Install();
        using var editor = Editor();
        using var model = new TtsTabViewModel(new(), editor);
        model.SelectedEngine.Value = model.Engines.Value.Single(engine => engine.IsChibiTts);
        model.SelectedVoice.Value = model.Voice.Value[0];
        model.Text.Value = "雨がね、降る？王が降る。";
        await model.CreateQuery();
        var view = new TtsTabView { DataContext = model };
        var window = new Window { Width = width, Height = 900, Content = view, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        window.Show();
        try
        {
            var voice = view.FindControl<VoiceEditorView>("VoiceEditor")!;
            voice.FindControl<Expander>("TuningExpander")!.IsExpanded = true;
            voice.FindControl<Expander>("AccentExpander")!.IsExpanded = true;
            await Settle();
            Assert.That(voice.GetVisualDescendants().OfType<NumberField>().Where(number => number.IsEffectivelyVisible)
                    .Select(number => Avalonia.Automation.AutomationProperties.GetName(number)),
                Is.EqualTo(new[] { "話速", "音高", "抑揚", "音量", "前無音（秒）", "後無音（秒）" }));
            Assert.That(voice.FindControl<AccentPhrasePanel>("AccentPanel")!.IsEffectivelyVisible, Is.True);
            Assert.That(voice.FindControl<AccentPhrasePanel>("AccentPanel")!.ShowPitch, Is.False);
            Assert.That(voice.FindControl<StackPanel>("IrodoriTuning")!.IsVisible, Is.False);
            Capture(window, $"chibi-{width}-{(light ? "light" : "dark")}");
        }
        finally { window.Close(); }
    }

    // What the released models say, as chibi-runtime 0.6.0 says it with the same files.
    [Test]
    public async Task Released_models_read_and_speak_like_chibi_runtime()
    {
        string? home = Environment.GetEnvironmentVariable("VOICE_CHIBI_TTS_MODELS");
        if (home == null) Assert.Ignore("Set VOICE_CHIBI_TTS_MODELS to a folder with the downloaded models to enable this integration test.");
        Directory.CreateSymbolicLink(ChibiTtsEngine.InstallPath, home!);
        VoiceEngineStore.Save(ChibiTtsEngine.Discover());
        var speaker = new ChibiSpeaker(File.ReadAllBytes(Path.Combine(home!, "chibi-tts-int8.gguf")),
            File.ReadAllBytes(Path.Combine(home!, "chibi-yomi-int8.gguf")), File.ReadAllText(Path.Combine(home!, "words.tsv")));
        foreach (var (text, reading, yamato, mio) in new[]
                 {
                     ("おはようございます。今日はいい天気ですね。", "オハヨオ/ゴザイマ'ス[_]キョ'オワ/イイ/テ'ンキデスネ[_]", 71680, 83200),
                     ("変更をpushしました！", "ヘンコオヲ/プ'ッシュシマシタ[!]", 42240, 47104),
                     ("箸を持って、橋を渡る。端に座りますか？", "ハ'シヲ/モ'ッテ_ハシ'ヲ/ワタル[_]ハシニ/スワリマ'スカ[?]", 90624, 103424)
                 })
        {
            var phrases = speaker.Read(text, speaker.Words);
            Assert.That(Describe(phrases), Is.EqualTo(reading));
            Assert.That(speaker.Speak(phrases, 0, 1, 0, 1, 1), Has.Length.EqualTo(yamato));
            Assert.That(speaker.Speak(phrases, 1, 1, 0, 1, 1), Has.Length.EqualTo(mio));
        }
        var output = await VoiceSynthesisService.SynthesizeAsync("公開されている声で読み上げます。", Voice(), null);
        Assert.That(Samples(output.Wave).Max(sample => Math.Abs((int)sample)), Is.InRange(3000, 32440));
    }
}
