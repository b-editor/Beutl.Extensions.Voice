// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
namespace Beutl.Extensions.Voice.Services.Chibi;

// chibi-tts's network, which speaks the symbols of one utterance. A Transformer encodes the symbols, a duration predictor
// gives each its frames, a prosody Transformer predicts the pitch, voicing and energy of each frame, and an acoustic
// Transformer gives the source-filter vocoder its filters.
internal sealed class ChibiVoiceModel
{
    private const int DurationTaps = 3;
    // The front end leaves this many symbols of the model's limit unused.
    private const int SpareSymbols = 12;

    private readonly int _width, _heads, _wide, _kernel, _predictor, _hop, _maxSymbols, _maxFrames;
    private readonly float _pitchReference, _minPitch, _maxPitch;
    private readonly float[] _symbolEmbedding, _pitchEmbedding, _voiceEmbedding, _frameVoiceEmbedding;
    private readonly Block[] _encoder, _prosody, _acoustic;
    private readonly ChibiNorm _encoderNorm, _prosodyNorm, _acousticNorm, _durationNorm1, _durationNorm2;
    private readonly ChibiLinear _duration1, _duration2, _duration, _framePosition, _prosodyHead, _prosodyProjection;
    private readonly ChibiVocoder _vocoder;
    private readonly Dictionary<string, int> _symbols;
    private readonly bool[] _isPhone, _isVowel, _isEdge;

    public ChibiVoiceModel(byte[] file)
    {
        var model = new ChibiModelFile(file, "chibi-tts", 2);
        if (model.Text("input.layout") != "ja-l1-1" || model.Text("input.devoice") != "devoice-v2")
            throw new InvalidDataException("chibi-ttsのモデルの形式に対応していません。");
        Version = model.Version;
        Voices = model.Texts("voices");
        SampleRate = model.Int("sample_rate");
        (_width, _heads, _wide, _kernel) = (model.Int("channels"), model.Int("heads"), model.Int("feedforward"), model.Int("kernel"));
        (_predictor, _hop, _maxSymbols, _maxFrames) = (model.Int("predictor_channels"), model.Int("hop"), model.Int("max_tokens"), model.Int("max_frames"));
        (_pitchReference, _minPitch, _maxPitch) = (model.Float("pitch_reference_hz"), model.Float("f0_min"), model.Float("f0_max"));
        string[] symbols = model.Texts("input.symbols");
        _symbols = symbols.Index().ToDictionary(symbol => symbol.Item, symbol => symbol.Index);
        _isPhone = symbols.Select(symbol => symbol is not ("<pad>" or "<bos>" or "<eos>" or "<sp>" or "_" or "?" or "!")).ToArray();
        _isVowel = symbols.Select(symbol => symbol is "a" or "i" or "u" or "e" or "o").ToArray();
        _isEdge = symbols.Select(symbol => symbol is "<bos>" or "<eos>").ToArray();
        _symbolEmbedding = model.Tensor("tokens.weight", symbols.Length, _width);
        _pitchEmbedding = model.Tensor("stress.weight", model.Int("input.pitch_values"), _width);
        _voiceEmbedding = model.Tensor("voices.weight", Voices.Length, _width);
        _frameVoiceEmbedding = model.Tensor("frame_voices.weight", Voices.Length, _width);
        (_encoder, _encoderNorm) = Stack("encoder", model.Int("encoder_layers"));
        (_prosody, _prosodyNorm) = Stack("prosody_stack", model.Int("prosody_layers"));
        (_acoustic, _acousticNorm) = Stack("acoustic_stack", model.Int("acoustic_layers"));
        // The duration predictor's convolutions, as products over the symbols that each output reads.
        _duration1 = model.Linear("duration.conv1", DurationTaps * _width, _predictor);
        _durationNorm1 = model.Norm("duration.norm1", _predictor);
        _duration2 = model.Linear("duration.conv2", DurationTaps * _predictor, _predictor);
        _durationNorm2 = model.Norm("duration.norm2", _predictor);
        _duration = model.Linear("duration.out", _predictor, 2);
        _framePosition = model.Linear("frame_position", 3, _width);
        _prosodyHead = model.Linear("prosody_head", _width, 3);
        _prosodyProjection = model.Linear("prosody_projection", 3, _width);
        _vocoder = new(model, _width);

        (Block[], ChibiNorm) Stack(string name, int count) => (Enumerable.Range(0, count).Select(i =>
        {
            string at = $"{name}.blocks.{i}";
            return new Block(model.Norm($"{at}.norm1", _width), model.Linear($"{at}.attention.qkv", _width, 3 * _width),
                model.Linear($"{at}.attention.out", _width, _width), model.Norm($"{at}.norm2", _width),
                Transpose(model.Tensor($"{at}.depthwise.weight", _width, _kernel), _width, _kernel), model.Tensor($"{at}.depthwise.bias", _width),
                model.Linear($"{at}.expand", _width, _wide), model.Linear($"{at}.project", _wide, _width));
        }).ToArray(), model.Norm($"{name}.norm", _width));
    }

    public string Version { get; }
    public string[] Voices { get; }
    public int SampleRate { get; }

    // The samples of an utterance, whose symbols come with their pitch values from 0 to 3; null for one that is too long for
    // the model. `pitchShift` moves the pitch by a natural logarithm, and `pitchRange` scales its movement.
    public float[]? Speak(IReadOnlyList<string> symbols, IReadOnlyList<int> pitch, int voice, float speed, float pitchShift, float pitchRange)
    {
        int count = symbols.Count;
        if (count > _maxSymbols - SpareSymbols) return null;
        int[] ids = symbols.Select(symbol => _symbols[symbol]).ToArray();
        var x = new float[count * _width];
        for (int i = 0; i < count; i++)
        {
            var row = x.AsSpan(i * _width, _width);
            ChibiMath.Add(row, _symbolEmbedding.AsSpan(ids[i] * _width, _width));
            ChibiMath.Add(row, _pitchEmbedding.AsSpan(pitch[i] * _width, _width));
            ChibiMath.Add(row, _voiceEmbedding.AsSpan(voice * _width, _width));
        }
        var hidden = Run(_encoder, _encoderNorm, x, count);
        int[] durations = Durations(hidden, ids, speed);
        int frames = durations.Sum();
        if (frames > _maxFrames) return null;

        var owner = new int[frames];
        var place = new float[frames * 3];
        for (int i = 0, frame = 0; i < count; i++)
        {
            for (int k = 0; k < durations[i]; k++, frame++)
            {
                float relative = (k + 0.5f) / durations[i];
                owner[frame] = i;
                place[3 * frame] = relative;
                place[3 * frame + 1] = 1 - relative;
                place[3 * frame + 2] = float.LogP1(durations[i]) / 4;
            }
        }
        x = _framePosition.Apply(place, frames);
        for (int t = 0; t < frames; t++)
        {
            ChibiMath.Add(x.AsSpan(t * _width, _width), hidden.AsSpan(owner[t] * _width, _width));
            ChibiMath.Add(x.AsSpan(t * _width, _width), _frameVoiceEmbedding.AsSpan(voice * _width, _width));
        }

        // Each frame's log pitch over the reference, voicing and energy. Vowels are always voiced.
        var melody = Run(_prosody, _prosodyNorm, x, frames);
        var prosody = _prosodyHead.Apply(melody, frames);
        float sum = 0;
        int voiced = 0;
        for (int t = 0; t < frames; t++)
        {
            if (_isVowel[ids[owner[t]]]) prosody[3 * t + 1] = MathF.Max(prosody[3 * t + 1], 2);
            if (prosody[3 * t + 1] <= 0) continue;
            sum += prosody[3 * t];
            voiced++;
        }
        float mean = sum / Math.Max(voiced, 1);
        var told = new float[frames * 3];
        var f0 = new float[frames];
        for (int t = 0; t < frames; t++)
        {
            float height = pitchRange == 1 ? prosody[3 * t] : mean + (prosody[3 * t] - mean) * pitchRange;
            told[3 * t] = Math.Clamp(height, -2, 1.8f);
            told[3 * t + 1] = prosody[3 * t + 1] > 0 ? 1 : 0;
            told[3 * t + 2] = Math.Clamp(prosody[3 * t + 2], -4.5f, 3);
            f0[t] = Math.Clamp(_pitchReference * MathF.Exp(height + pitchShift), _minPitch, _maxPitch);
        }
        x = _prosodyProjection.Apply(told, frames);
        ChibiMath.Add(x, melody);
        var audio = _vocoder.Synthesize(Run(_acoustic, _acousticNorm, x, frames), f0, voice);
        ChibiVocoder.FadeEdges(audio, _isEdge[ids[0]] ? durations[0] * _hop : 0, _isEdge[ids[^1]] ? durations[^1] * _hop : 0);
        return audio;
    }

    // The frames of each symbol. One that is neither a phone nor an edge has none where the model makes no pause.
    private int[] Durations(float[] hidden, int[] ids, float speed)
    {
        int count = ids.Length;
        var x = _duration1.Apply(Neighbors(hidden, count, _width), count);
        ChibiMath.Gelu(x);
        ChibiMath.LayerNorm(x, _durationNorm1.Weight, _durationNorm1.Bias);
        x = _duration2.Apply(Neighbors(x, count, _predictor), count);
        ChibiMath.Gelu(x);
        ChibiMath.LayerNorm(x, _durationNorm2.Weight, _durationNorm2.Bias);
        var predicted = _duration.Apply(x, count);
        return ids.Select((id, i) => _isPhone[id] || _isEdge[id] || predicted[2 * i + 1] > 0
            ? (int)MathF.Max(MathF.Round(float.ExpM1(Math.Clamp(predicted[2 * i], 0, float.LogP1(400))) / speed), 1) : 0).ToArray();
    }

    // Each row with the one before it and the one after it, zeros past the ends: what a convolution of three taps reads.
    private static float[] Neighbors(float[] x, int rows, int width)
    {
        var y = new float[rows * DurationTaps * width];
        for (int r = 0; r < rows; r++)
        for (int tap = 0; tap < DurationTaps; tap++)
        {
            int source = r + tap - DurationTaps / 2;
            if (source >= 0 && source < rows) x.AsSpan(source * width, width).CopyTo(y.AsSpan((r * DurationTaps + tap) * width));
        }
        return y;
    }

    private static float[] Transpose(float[] matrix, int rows, int columns)
    {
        var y = new float[matrix.Length];
        for (int r = 0; r < rows; r++)
        for (int c = 0; c < columns; c++)
            y[c * rows + r] = matrix[r * columns + c];
        return y;
    }

    private sealed record Block(ChibiNorm Norm1, ChibiLinear QueriesKeysValues, ChibiLinear Output, ChibiNorm Norm2,
        float[] Depthwise, float[] DepthwiseBias, ChibiLinear Expand, ChibiLinear Project);

    private float[] Run(Block[] blocks, ChibiNorm norm, float[] x, int rows)
    {
        foreach (var block in blocks)
        {
            var qkv = block.QueriesKeysValues.Apply(block.Norm1.Of(x), rows);
            Rotate(qkv, rows);
            ChibiMath.Add(x, block.Output.Apply(ChibiMath.Attend(qkv, 3 * _width, rows, qkv.AsSpan(_width), 3 * _width, rows, _width, _heads), rows));
            var wide = block.Expand.Apply(Convolve(block.Norm2.Of(x), block, rows), rows);
            ChibiMath.Gelu(wide);
            ChibiMath.Add(x, block.Project.Apply(wide, rows));
        }
        return norm.Of(x);
    }

    // Rotary positions: turns each pair of values of the queries and keys by an angle that grows with the row.
    private void Rotate(float[] qkv, int rows)
    {
        int size = _width / _heads;
        for (int pair = 0; pair < size / 2; pair++)
        {
            float frequency = 1 / MathF.Pow(10000, 2 * pair / (float)size);
            for (int r = 0; r < rows; r++)
            {
                var (sin, cos) = MathF.SinCos(r * frequency);
                for (int head = 0; head < 2 * _heads; head++)
                {
                    int at = r * 3 * _width + head * size + 2 * pair;
                    float a = qkv[at], b = qkv[at + 1];
                    qkv[at] = a * cos - b * sin;
                    qkv[at + 1] = a * sin + b * cos;
                }
            }
        }
    }

    // Depthwise convolution along the rows, zero padded to keep their number.
    private float[] Convolve(float[] x, Block block, int rows)
    {
        var y = new float[x.Length];
        for (int r = 0; r < rows; r++)
        {
            var row = y.AsSpan(r * _width, _width);
            block.DepthwiseBias.CopyTo(row);
            for (int tap = 0; tap < _kernel; tap++)
            {
                int source = r + tap - _kernel / 2;
                if (source >= 0 && source < rows)
                    ChibiMath.AddProduct(row, x.AsSpan(source * _width, _width), block.Depthwise.AsSpan(tap * _width, _width));
            }
        }
        return y;
    }
}
