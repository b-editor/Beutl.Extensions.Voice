// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
namespace Beutl.Extensions.Voice.Services.Chibi;

// chibi-tts's source-filter vocoder: a pulse train at the predicted pitch through one filter of every frame, and noise
// through another, both given as cepstra.
internal sealed class ChibiVocoder
{
    private const int PhaseSteps = 1 << 24;
    private const uint NoiseSeed = 0, PhaseSeed = 104_729;

    private readonly ChibiLinear _harmonic, _noise;
    private readonly Fft _harmonicFft, _noiseFft;
    private readonly int _sampleRate, _hop, _harmonicHop, _noiseHop, _causal, _anticausal, _noiseCepstrum, _smooth;
    private readonly float _limit, _phaseStart, _phaseFull;
    private readonly float[] _phaseNoise;

    public ChibiVocoder(ChibiModelFile model, int width)
    {
        (_sampleRate, _hop) = (model.Int("sample_rate"), model.Int("hop"));
        (_harmonicHop, _noiseHop) = (model.Int("synth_hop"), model.Int("noise_hop"));
        (_causal, _anticausal, _noiseCepstrum) = (model.Int("cep_causal"), model.Int("cep_anti"), model.Int("noise_cep"));
        _limit = model.Float("harmonic_limit");
        (_smooth, _phaseStart, _phaseFull) = (model.Int("phase_noise_smooth"), model.Float("phase_noise_start"), model.Float("phase_noise_full"));
        _phaseNoise = model.Floats("phase_noise");
        _harmonicFft = new(model.Int("synth_fft"));
        _noiseFft = new(model.Int("noise_fft"));
        _harmonic = model.Linear("vocoder.harmonic", width, _causal + _anticausal + _hop / _harmonicHop);
        _noise = model.Linear("vocoder.noise", width, _noiseCepstrum + _hop / _noiseHop);
    }

    private static float Lifter(int i) => i == 0 ? 2 : 1 / (1 + i / 4f);

    // The samples for the acoustic Transformer's output and the pitch in Hz of each frame.
    public float[] Synthesize(float[] acoustic, float[] f0, int voice)
    {
        int frames = f0.Length, harmonicSteps = _hop / _harmonicHop, noiseSteps = _hop / _noiseHop;
        int split = _causal + _anticausal, bins = _harmonicFft.Size / 2 + 1, harmonicFrames = harmonicSteps * frames + 3;
        var h = _harmonic.Apply(acoustic, frames);
        var phase = _phaseNoise[voice] > 0 ? PhaseField(harmonicFrames, bins, _phaseNoise[voice]) : null;
        var voiced = Filter(PulseTrain(f0), _harmonicFft, _harmonicHop, harmonicFrames, (frame, cepstrum) =>
        {
            int step = Math.Min(frame, harmonicSteps * frames - 1);
            var here = h.AsSpan(step / harmonicSteps * _harmonic.Outputs, _harmonic.Outputs);
            var next = h.AsSpan(Math.Min((step + 1) / harmonicSteps, frames - 1) * _harmonic.Outputs, _harmonic.Outputs);
            for (int i = 0; i < _causal; i++) cepstrum[i] = 0.5f * (here[i] + next[i]) * Lifter(i);
            for (int i = 0; i < _anticausal; i++) cepstrum[^(1 + i)] = 0.5f * (here[_causal + i] + next[_causal + i]) * Lifter(i + 1);
            cepstrum[0] += here[split + step % harmonicSteps];
        }, phase);
        var g = _noise.Apply(acoustic, frames);
        var unvoiced = Filter(Gaussian(frames * _hop, NoiseSeed), _noiseFft, _noiseHop, noiseSteps * frames + 3, (frame, cepstrum) =>
        {
            int step = Math.Min(frame, noiseSteps * frames - 1);
            var here = g.AsSpan(step / noiseSteps * _noise.Outputs, _noise.Outputs);
            for (int i = 0; i < _noiseCepstrum; i++) cepstrum[i] = here[i] * Lifter(i);
            cepstrum[0] += here[_noiseCepstrum + step % noiseSteps];
        }, null);
        ChibiMath.Add(voiced, unvoiced);
        return voiced;
    }

    private delegate void Cepstrum(int frame, Span<float> values);

    // `source` filtered frame by frame: each frame's transform is multiplied by exp(FFT(cepstrum)), turned by `phase` too,
    // and overlap-added with the window.
    private static float[] Filter(float[] source, Fft fft, int hop, int frames, Cepstrum cepstrum, float[]? phase)
    {
        int size = fft.Size, half = size / 2;
        float[] re = new float[size], im = new float[size], cr = new float[size], ci = new float[size];
        float[] sum = new float[frames * hop + size], weight = new float[sum.Length];
        for (int f = 0; f < frames; f++)
        {
            for (int n = 0; n < size; n++)
            {
                int at = f * hop + n - half;
                re[n] = at >= 0 && at < source.Length ? source[at] * fft.Window[n] : 0;
            }
            Array.Clear(im);
            fft.Run(re, im);
            Array.Clear(cr);
            Array.Clear(ci);
            cepstrum(f, cr);
            fft.Run(cr, ci);
            for (int k = 0; k <= half; k++)
            {
                float gain = MathF.Exp(Math.Clamp(cr[k], -14, 6));
                var (sin, cos) = MathF.SinCos(ci[k] + (phase?[f * (half + 1) + k] ?? 0));
                float real = gain * (re[k] * cos - im[k] * sin);
                // The ends of the spectrum of a real signal have a real part alone.
                float imaginary = k == 0 || k == half ? 0 : gain * (re[k] * sin + im[k] * cos);
                // Conjugated, so that the forward transform gives the inverse one's result.
                (re[k], im[k]) = (real, -imaginary);
                if (k > 0 && k < half) (re[size - k], im[size - k]) = (real, imaginary);
            }
            fft.Run(re, im);
            for (int n = 0; n < size; n++)
            {
                sum[f * hop + n] += re[n] / size * fft.Window[n];
                weight[f * hop + n] += fft.Window[n] * fft.Window[n];
            }
        }
        var output = new float[source.Length];
        for (int n = 0; n < output.Length; n++) output[n] = sum[n + half] / weight[n + half];
        return output;
    }

    // A band-limited pulse train with unit power. The frequency is interpolated between frames by its logarithm, and the phase
    // is carried across frames in fractions of a cycle.
    private float[] PulseTrain(float[] f0)
    {
        var output = new float[f0.Length * _hop];
        float top = _limit * _sampleRate;
        long carried = 0;
        for (int t = 0; t < f0.Length; t++)
        {
            float from = MathF.Log(MathF.Max(f0[t], 1)), to = MathF.Log(MathF.Max(f0[Math.Min(t + 1, f0.Length - 1)], 1));
            float start = carried / (float)PhaseSteps, within = 0;
            double sum = 0;
            for (int j = 0; j < _hop; j++)
            {
                float ramp = j / (float)_hop;
                float frequency = MathF.Exp(from * (1 - ramp) + to * ramp);
                sum += frequency / _sampleRate;
                within = (float)sum;
                float cycles = within + start;
                float theta = MathF.Tau * (cycles - MathF.Floor(cycles));
                float harmonics = MathF.Max(top / frequency, 1);
                float whole = MathF.Floor(harmonics);
                float below = 2 * MathF.Sin(theta / 2);
                float core = MathF.Abs(below) < 1e-6f ? whole : MathF.Sin((whole + 0.5f) * theta) / below - 0.5f;
                output[t * _hop + j] = (core + (harmonics - whole) * MathF.Cos((whole + 1) * theta)) * MathF.Sqrt(2 / harmonics);
            }
            carried = (carried + (long)MathF.Round((within - MathF.Floor(within)) * PhaseSteps)) % PhaseSteps;
        }
        return output;
    }

    // Phase noise for the harmonic filter in radians [frames, bins], which keeps a voice from repeating one waveform: white
    // noise smoothed over time with a unit-norm Hann kernel and ramped in between two frequencies.
    private float[] PhaseField(int frames, int bins, float depth)
    {
        int width = 2 * _smooth + 1;
        double[] window = Enumerable.Range(1, width).Select(n => 0.5 - 0.5 * Math.Cos(2 * Math.PI * n / (width + 2))).ToArray();
        double norm = Math.Sqrt(window.Sum(value => value * value));
        var white = Gaussian((frames + width - 1) * bins, PhaseSeed);
        var field = new float[frames * bins];
        for (int f = 0; f < frames; f++)
        for (int k = 0; k < bins; k++)
        {
            float value = 0;
            for (int j = 0; j < width; j++) value += (float)(window[j] / norm) * white[(f + j) * bins + k];
            float ramp = Math.Clamp((k * (_sampleRate / (float)_harmonicFft.Size) - _phaseStart) / (_phaseFull - _phaseStart), 0, 1);
            field[f * bins + k] = value * depth * ramp;
        }
        return field;
    }

    // Standard normal noise from chibi-runtime's counter-based generator, by Box and Muller's transform.
    private static float[] Gaussian(int count, uint seed)
    {
        var output = new float[count];
        for (int i = 0; i < count; i += 2)
        {
            float radius = MathF.Sqrt(-2 * MathF.Log(1 - Uniform((uint)i)));
            var (sin, cos) = MathF.SinCos(MathF.Tau * Uniform((uint)i + 1));
            output[i] = radius * cos;
            if (i + 1 < count) output[i + 1] = radius * sin;
        }
        return output;

        float Uniform(uint k)
        {
            unchecked
            {
                uint state = seed + 0x9E3779B9 + 0x6D2B79F5 * (k + 1);
                uint z = (state ^ state >> 15) * (state | 1);
                z ^= z + (z ^ z >> 7) * (z | 61);
                return ((z ^ z >> 14) >> 8) * (1f / PhaseSteps);
            }
        }
    }

    // Silences the first quarter of the leading edge's samples and raises the second, and the mirror image at the end.
    public static void FadeEdges(Span<float> audio, int lead, int trail)
    {
        float leading = lead / 4f, trailing = trail / 4f;
        for (int n = 0; n < audio.Length; n++)
        {
            float up = leading > 0 ? (n - leading) / MathF.Max(leading, 1) : 1;
            float down = trailing > 0 ? (audio.Length - trailing - n) / MathF.Max(trailing, 1) : audio.Length - n;
            if (up < 1 || down < 1) audio[n] *= Rise(up) * Rise(down);
        }

        static float Rise(float x) => 0.5f - 0.5f * MathF.Cos(MathF.PI * Math.Clamp(x, 0, 1));
    }

    // A radix-2 transform, with the periodic Hann window that goes with its size.
    private sealed class Fft
    {
        private readonly (float[] Cos, float[] Sin)[] _stages;
        private readonly int[] _reversed;

        public Fft(int size)
        {
            Size = size;
            int bits = System.Numerics.BitOperations.Log2((uint)size);
            _stages = Enumerable.Range(1, bits).Select(stage =>
            {
                double[] angles = Enumerable.Range(0, 1 << stage - 1).Select(k => -2 * Math.PI * k / (1 << stage)).ToArray();
                return (angles.Select(angle => (float)Math.Cos(angle)).ToArray(), angles.Select(angle => (float)Math.Sin(angle)).ToArray());
            }).ToArray();
            _reversed = new int[size];
            for (int i = 0; i < size; i++) _reversed[i] = _reversed[i >> 1] >> 1 | (i & 1) << bits - 1;
            Window = Enumerable.Range(0, size).Select(n => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * n / size))).ToArray();
        }

        public int Size { get; }
        public float[] Window { get; }

        public void Run(float[] re, float[] im)
        {
            for (int i = 0; i < Size; i++)
            {
                int j = _reversed[i];
                if (i >= j) continue;
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
            foreach (var (cos, sin) in _stages)
            {
                int half = cos.Length;
                for (int start = 0; start < Size; start += 2 * half)
                for (int k = 0; k < half; k++)
                {
                    int a = start + k, b = a + half;
                    float x = re[b] * cos[k] - im[b] * sin[k], y = re[b] * sin[k] + im[b] * cos[k];
                    (re[b], im[b]) = (re[a] - x, im[a] - y);
                    (re[a], im[a]) = (re[a] + x, im[a] + y);
                }
            }
        }
    }
}
