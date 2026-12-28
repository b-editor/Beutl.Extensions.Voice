// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
using System.Text;

namespace Beutl.Extensions.Voice.Services.Chibi;

// The kana a word given a reading takes the place of: the characters Start to End of the text the model reads, and the number
// of morae before the pitch falls (0 where it does not), or null to leave the accent to the model.
internal sealed record ChibiWordSpan(int Start, int End, string Kana, int? Accent);

// A sentence's morae: after which the pitch falls, the boundary after each ("", "/" between accent phrases or "_" at a pause),
// and which are long.
internal sealed record ChibiReading(List<string> Moras, bool[] Falls, string[] Boundaries, bool[] IsLong);

// chibi-yomi's network, which gives a sentence its readings and pitch accents. A character Transformer feeds a reading head,
// whose slots give kana as CTC does, and an accent head, a Transformer decoder over the morae of those kana.
internal sealed class ChibiReadingModel
{
    private readonly int _width, _slots, _maxCharacters, _maxMoras, _embeddingWidth;
    private readonly float[] _characterEmbedding, _widen, _position, _slotEmbedding, _moraEmbedding, _moraPosition;
    private readonly Layer[] _encoder, _slotEncoder, _decoder;
    private readonly ChibiLinear _expand, _output, _fall, _boundary, _long;
    private readonly ChibiNorm _norm, _accentNorm;
    private readonly Dictionary<Rune, int> _characters = [];
    private readonly Dictionary<string, int> _moras = [];
    private readonly string[] _tokens, _boundaries;
    private readonly int _unknownCharacter, _unknownMora;

    public ChibiReadingModel(byte[] file)
    {
        var model = new ChibiModelFile(file, "chibi-yomi", 2);
        if (model.Text("activation") != "relu" || model.Text("layout") != "ja-l1-1")
            throw new InvalidDataException("chibi-yomiのモデルの形式に対応していません。");
        _width = model.Int("d");
        _slots = model.Int("k");
        _maxCharacters = model.Int("max_chars");
        _maxMoras = model.Int("accent_max_moras");
        _embeddingWidth = model.Int("emb");
        string[] characters = model.Texts("chars"), moras = model.Texts("moras");
        _tokens = model.Texts("tokens");
        _boundaries = model.Texts("boundaries");
        _unknownCharacter = Array.IndexOf(characters, "<unk>");
        _unknownMora = Array.IndexOf(moras, "<unk>");
        for (int i = 0; i < characters.Length; i++)
            if (Rune.DecodeFromUtf16(characters[i], out var rune, out int used) == System.Buffers.OperationStatus.Done && used == characters[i].Length)
                _characters[rune] = i;
        for (int i = 0; i < moras.Length; i++) _moras[moras[i]] = i;
        _characterEmbedding = model.Tensor("embed.0.weight", characters.Length, _embeddingWidth);
        _widen = model.Tensor("embed.1.weight", _width, _embeddingWidth);
        _position = model.Tensor("pos.weight", _maxCharacters, _width);
        _slotEmbedding = model.Tensor("slot.weight", _slots, _width);
        _moraEmbedding = model.Tensor("accent.embed.weight", moras.Length, _width);
        _moraPosition = model.Tensor("accent.pos.weight", _maxMoras, _width);
        int heads = model.Int("heads"), wide = model.Int("ff");
        _encoder = Layers("encoder", model.Int("layers"), wide, decoder: false);
        _slotEncoder = Layers("slot_encoder", model.Int("slot_layers"), wide, decoder: false);
        _decoder = Layers("accent.decoder", model.Int("accent_layers"), model.Int("accent_ff"), decoder: true);
        _expand = model.Linear("expand", _width, _slots * _width);
        _norm = model.Norm("norm", _width);
        _output = model.Linear("out", _width, _tokens.Length);
        _accentNorm = model.Norm("accent.norm", _width);
        _fall = model.Linear("accent.fall", _width, 2);
        _boundary = model.Linear("accent.boundary", _width, _boundaries.Length);
        _long = model.Linear("accent.long", _width, 2);

        Layer[] Layers(string name, int count, int size, bool decoder) => Enumerable.Range(0, count).Select(i =>
        {
            string at = $"{name}.layers.{i}";
            return new Layer(model.Norm($"{at}.norm1", _width), new Attention(model, $"{at}.self_attn", _width, heads),
                decoder ? model.Norm($"{at}.norm2", _width) : null,
                decoder ? new Attention(model, $"{at}.multihead_attn", _width, heads) : null,
                model.Norm($"{at}.{(decoder ? "norm3" : "norm2")}", _width),
                model.Linear($"{at}.linear1", _width, size), model.Linear($"{at}.linear2", size, _width));
        }).ToArray();
    }

    // The readings of a sentence in NFKC, with those of `spans` as they are given; null for one longer than the model reads.
    public ChibiReading? Read(string text, IReadOnlyList<ChibiWordSpan> spans)
    {
        int[] characters = text.EnumerateRunes().Select(rune => _characters.GetValueOrDefault(rune, _unknownCharacter)).ToArray();
        int count = characters.Length;
        if (count > _maxCharacters) return null;
        if (count == 0) return new([], [], [], []);
        var embedded = new float[count * _embeddingWidth];
        for (int i = 0; i < count; i++) Row(_characterEmbedding, characters[i], _embeddingWidth).CopyTo(embedded.AsSpan(i * _embeddingWidth));
        var x = ChibiMath.Multiply(embedded, _widen, null, count, _embeddingWidth, _width);
        ChibiMath.Add(x, _position.AsSpan(0, x.Length));
        foreach (var layer in _encoder) layer.Apply(x, count, null, 0);

        var (kana, places) = TakeKana(ReadKana(x, count), spans);
        var moras = ChibiKana.SplitMoras(kana);
        if (moras.Count > _maxMoras) return null;
        if (moras.Count == 0) return new([], [], [], []);
        var reading = ReadAccents(moras, x, count);
        TakeAccents(reading, places, spans);
        return reading;
    }

    // The kana of the likeliest token of each slot, without repeats, blanks and marks, each with the index of its character.
    private List<(string Kana, int Character)> ReadKana(float[] x, int count)
    {
        var y = _expand.Apply(x, count);
        int rows = count * _slots;
        for (int r = 0; r < rows; r++) ChibiMath.Add(y.AsSpan(r * _width, _width), Row(_slotEmbedding, r % _slots, _width));
        foreach (var layer in _slotEncoder) layer.Apply(y, rows, null, 0);
        ChibiMath.LayerNorm(y, _norm.Weight, _norm.Bias);
        var logits = _output.Apply(y, rows);
        var kana = new List<(string, int)>();
        int previous = 0;
        for (int r = 0; r < rows; r++)
        {
            int best = ChibiMath.ArgMax(logits.AsSpan(r * _tokens.Length, _tokens.Length));
            if (best != previous && best != 0 && _tokens[best].IndexOfAny(['\'', '/', '_', '？']) < 0) kana.Add((_tokens[best], r / _slots));
            previous = best;
        }
        return kana;
    }

    private ChibiReading ReadAccents(List<string> moras, float[] x, int count)
    {
        var z = new float[moras.Count * _width];
        for (int i = 0; i < moras.Count; i++) Row(_moraEmbedding, _moras.GetValueOrDefault(moras[i], _unknownMora), _width).CopyTo(z.AsSpan(i * _width));
        ChibiMath.Add(z, _moraPosition.AsSpan(0, z.Length));
        foreach (var layer in _decoder) layer.Apply(z, moras.Count, x, count);
        ChibiMath.LayerNorm(z, _accentNorm.Weight, _accentNorm.Bias);
        return new(moras, Best(_fall).Select(i => i == 1).ToArray(), Best(_boundary).Select(i => _boundaries[i]).ToArray(),
            Best(_long).Select(i => i == 1).ToArray());

        int[] Best(ChibiLinear head)
        {
            var logits = head.Apply(z, moras.Count);
            return Enumerable.Range(0, moras.Count).Select(i => ChibiMath.ArgMax(logits.AsSpan(i * head.Outputs, head.Outputs))).ToArray();
        }
    }

    // The kana read, with those of each word's characters replaced by its own -> the kana, and where in it each word's are.
    internal static (string Kana, (int Start, int End)[] Places) TakeKana(List<(string Kana, int Character)> read, IReadOnlyList<ChibiWordSpan> spans)
    {
        var kana = new StringBuilder();
        var places = new (int, int)[spans.Count];
        int next = 0;
        for (int i = 0; i < spans.Count; i++)
        {
            for (; next < read.Count && read[next].Character < spans[i].Start; next++) kana.Append(read[next].Kana);
            while (next < read.Count && read[next].Character < spans[i].End) next++;
            places[i] = (kana.Length, kana.Length + spans[i].Kana.Length);
            kana.Append(spans[i].Kana);
        }
        for (; next < read.Count; next++) kana.Append(read[next].Kana);
        return (kana.ToString(), places);
    }

    // Says the given words as they are given. Their long vowels are written with ー, so none of their morae is made long. A
    // word with an accent starts a phrase, has no boundary inside, and is the only one in its phrase to set where the pitch
    // falls, particles after it included.
    internal static void TakeAccents(ChibiReading reading, (int Start, int End)[] places, IReadOnlyList<ChibiWordSpan> spans)
    {
        var ends = new int[reading.Moras.Count];
        for (int i = 0, end = 0; i < ends.Length; i++) ends[i] = end += reading.Moras[i].Length;
        // The first and the last mora of each word.
        var words = places.Select(place => (First: Array.FindIndex(ends, end => end > place.Start), Last: Array.FindIndex(ends, end => end >= place.End))).ToArray();
        for (int i = 0; i < words.Length; i++)
        {
            var (first, last) = words[i];
            reading.IsLong.AsSpan(first..(last + 1)).Clear();
            if (spans[i].Accent == null) continue;
            reading.Boundaries.AsSpan(first..last).Fill("");
            if (first > 0 && reading.Boundaries[first - 1].Length == 0) reading.Boundaries[first - 1] = "/";
        }
        for (int i = 0; i < words.Length; i++)
        {
            if (spans[i].Accent is not { } accent) continue;
            var (first, last) = words[i];
            for (int j = first; j < reading.Falls.Length; j++)
            {
                reading.Falls[j] = j + 1 - first == accent;
                if (j >= last && reading.Boundaries[j].Length > 0) break;
            }
        }
    }

    private static ReadOnlySpan<float> Row(float[] matrix, int index, int width) => matrix.AsSpan(index * width, width);

    private sealed class Attention
    {
        private readonly ChibiLinear _queries, _keysAndValues, _output;
        private readonly int _width, _heads;

        public Attention(ChibiModelFile model, string name, int width, int heads)
        {
            (_width, _heads) = (width, heads);
            var all = new ChibiLinear(model.Tensor($"{name}.in_proj_weight", 3 * width, width), model.Tensor($"{name}.in_proj_bias", 3 * width), width, 3 * width);
            _queries = all.Slice(0, width);
            _keysAndValues = all.Slice(width, 2 * width);
            _output = model.Linear($"{name}.out_proj", width, width);
        }

        public float[] Apply(float[] x, int rows, float[] memory, int memoryRows) => _output.Apply(
            ChibiMath.Attend(_queries.Apply(x, rows), _width, rows, _keysAndValues.Apply(memory, memoryRows), 2 * _width, memoryRows, _width, _heads), rows);
    }

    // PyTorch's TransformerEncoderLayer or, attending to `memory` too, TransformerDecoderLayer, with norm_first and ReLU.
    private sealed record Layer(ChibiNorm Norm, Attention Self, ChibiNorm? CrossNorm, Attention? Cross, ChibiNorm WideNorm, ChibiLinear Widen, ChibiLinear Narrow)
    {
        public void Apply(float[] x, int rows, float[]? memory, int memoryRows)
        {
            var normed = Norm.Of(x);
            ChibiMath.Add(x, Self.Apply(normed, rows, normed, rows));
            if (Cross != null) ChibiMath.Add(x, Cross.Apply(CrossNorm!.Of(x), rows, memory!, memoryRows));
            var wide = Widen.Apply(WideNorm.Of(x), rows);
            for (int i = 0; i < wide.Length; i++) wide[i] = MathF.Max(wide[i], 0);
            ChibiMath.Add(x, Narrow.Apply(wide, rows));
        }
    }
}
