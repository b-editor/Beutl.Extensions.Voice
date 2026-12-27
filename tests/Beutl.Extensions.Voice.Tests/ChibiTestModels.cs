using System.Text;
using Beutl.Extensions.Voice.Services;

namespace Beutl.Extensions.Voice.Tests;

// Models in chibi-runtime's file format, a few kilobytes each, whose weights are set by hand: the reading model knows the
// characters below, and the voice model speaks every symbol for four frames at 200 Hz. A local server gives them in place of
// Hugging Face.
internal sealed class ChibiTestModels : IDisposable
{
    public const int FramesOfSymbol = 4, Hop = 256;
    private const int Width = 32, Slots = 3;

    // ア has the pitch fall after it, ガ ends an accent phrase, ネ comes before a pause, and ウ is long after オ.
    private static readonly Dictionary<string, string> s_readings = new()
    {
        ["雨"] = "アメ", ["が"] = "ガ", ["降"] = "フ", ["る"] = "ル", ["ね"] = "ネ", ["王"] = "オウ", ["ア"] = "ア", ["メ"] = "メ"
    };
    private static readonly string[] s_moras = ["<pad>", "<unk>", "ア", "メ", "ガ", "フ", "ル", "ネ", "オ", "ウ"];

    private readonly DownloadServer _server;
    private readonly ComponentHost _host;

    public ChibiTestModels()
    {
        string[] names = ["chibi-tts-int8.gguf", "chibi-yomi-int8.gguf", "words.tsv"];
        byte[][] files = [VoiceModel(), ReadingModel(), Encoding.UTF8.GetBytes("chibi-yomi-words 2\namega\tアメガ\n")];
        _server = new(names.Zip(files).ToDictionary());
        _host = new(new ChibiTtsComponentExtension { Component = new() { Downloads = names.Select(_server.File).ToArray() } });
    }

    public int Requests => _server.Requests.Count;
    public bool Damaged { get => _server.Damaged != null; set => _server.Damaged = value ? "words.tsv" : null; }

    public async Task<Models.VoiceEngineConnection> Install()
    {
        var result = await ChibiTtsComponentExtension.Installer!.InstallAsync(reinstall: false, CancellationToken.None);
        Assert.That(result.IsInstalled, Is.True, result.Failure?.Message);
        return VoiceEngineStore.Load().Single(connection => connection.IsChibiTts);
    }

    public void Dispose()
    {
        _host.Dispose();
        _server.Dispose();
    }

    // Without Transformer layers, a character's embedding goes straight to its kana, and a mora's to its accent.
    private static byte[] ReadingModel()
    {
        string[] characters = ["<pad>", "<unk>", .. s_readings.Keys], tokens = ["<blank>", .. s_moras[2..]];
        var file = new ModelWriter("chibi-yomi");
        file.Constant("activation", "relu").Constant("layout", "ja-l1-1").Constant("d", Width).Constant("emb", Width).Constant("k", Slots)
            .Constant("layers", 0).Constant("slot_layers", 0).Constant("accent_layers", 0).Constant("heads", 2).Constant("ff", 8)
            .Constant("accent_ff", 8).Constant("max_chars", 24).Constant("accent_max_moras", 64)
            .Constant("chars", characters).Constant("tokens", tokens).Constant("moras", s_moras).Constant("boundaries", new[] { "", "/", "_" });
        file.Tensor("embed.0.weight", [characters.Length, Width], (row, column) => row == column ? 1 : 0, quantized: true);
        file.Tensor("embed.1.weight", [Width, Width], (row, column) => row == column ? 1 : 0);
        file.Tensor("expand.weight", [Slots * Width, Width], (row, column) =>
            column >= 2 && column < characters.Length && s_readings[characters[column]] is { } kana && row / Width < kana.Length
                && row % Width == Array.IndexOf(tokens, kana[row / Width].ToString()) ? 1 : 0);
        file.Tensor("expand.bias", [Slots * Width]).Tensor("slot.weight", [Slots, Width]).Tensor("pos.weight", [24, Width]);
        file.Norm("norm", Width).Tensor("out.weight", [tokens.Length, Width], (row, column) => row == column ? 1 : 0).Tensor("out.bias", [tokens.Length]);
        file.Tensor("accent.embed.weight", [s_moras.Length, Width], (row, column) => row == column ? 1 : 0).Tensor("accent.pos.weight", [64, Width]);
        file.Norm("accent.norm", Width);
        file.Tensor("accent.fall.weight", [2, Width], (row, column) => row == 1 && column == Mora("ア") ? 1 : 0).Tensor("accent.fall.bias", [2]);
        file.Tensor("accent.boundary.weight", [3, Width], (row, column) => row == 1 && column == Mora("ガ") || row == 2 && column == Mora("ネ") ? 1 : 0)
            .Tensor("accent.boundary.bias", [3]);
        file.Tensor("accent.long.weight", [2, Width], (row, column) => row == 1 && column == Mora("ウ") ? 1 : 0).Tensor("accent.long.bias", [2]);
        return file.ToArray();

        static int Mora(string mora) => Array.IndexOf(s_moras, mora);
    }

    private static byte[] VoiceModel()
    {
        string[] symbols = ("<pad> <bos> <eos> <sp> <unk> _ ? ! a i u e o A I U E O k g s z t d n h b p m y r w f j v N cl " +
            "sh ch ts ky gy hy by py my ny ry fy ty dy kw gw").Split(' ');
        var file = new ModelWriter("chibi-tts");
        file.Constant("input.layout", "ja-l1-1").Constant("input.devoice", "devoice-v2").Constant("input.symbols", symbols)
            .Constant("input.pitch_values", 4).Constant("sample_rate", 24000).Constant("hop", Hop).Constant("f0_min", 50f).Constant("f0_max", 1100f)
            .Constant("pitch_reference_hz", 200f).Constant("channels", Width).Constant("heads", 2).Constant("feedforward", 8).Constant("kernel", 3)
            .Constant("encoder_layers", 0).Constant("prosody_layers", 0).Constant("acoustic_layers", 0).Constant("predictor_channels", 4)
            .Constant("synth_fft", 512).Constant("synth_hop", 128).Constant("noise_fft", 256).Constant("noise_hop", 64).Constant("cep_causal", 80)
            .Constant("cep_anti", 16).Constant("noise_cep", 32).Constant("harmonic_limit", 0.47f).Constant("voices", new[] { "yamato", "mio" })
            .Constant("phase_noise", new[] { 1.2f, 0f }).Constant("phase_noise_start", 500f).Constant("phase_noise_full", 2000f)
            .Constant("phase_noise_smooth", 2).Constant("max_tokens", 48).Constant("max_frames", 3000);
        file.Tensor("tokens.weight", [symbols.Length, Width]).Tensor("stress.weight", [4, Width]).Tensor("voices.weight", [2, Width])
            .Tensor("frame_voices.weight", [2, Width]);
        file.Norm("encoder.norm", Width).Norm("prosody_stack.norm", Width).Norm("acoustic_stack.norm", Width);
        file.Tensor("duration.conv1.weight", [4, 3 * Width]).Tensor("duration.conv1.bias", [4]).Norm("duration.norm1", 4);
        file.Tensor("duration.conv2.weight", [4, 12]).Tensor("duration.conv2.bias", [4]).Norm("duration.norm2", 4);
        file.Tensor("duration.out.weight", [2, 4]).Tensor("duration.out.bias", [2], (row, _) => row == 0 ? MathF.Log(1 + FramesOfSymbol) : 1);
        file.Tensor("frame_position.weight", [Width, 3]).Tensor("frame_position.bias", [Width]);
        // The reference pitch, moved up and down by a little from phone to phone would need weights; it stays flat here.
        file.Tensor("prosody_head.weight", [3, Width]).Tensor("prosody_head.bias", [3], (row, _) => row == 1 ? 1 : 0);
        file.Tensor("prosody_projection.weight", [Width, 3]).Tensor("prosody_projection.bias", [Width]);
        // Quiet enough not to be scaled down, with next to no noise.
        file.Tensor("vocoder.harmonic.weight", [98, Width]).Tensor("vocoder.harmonic.bias", [98], (row, _) => row == 0 ? -1.5f : 0);
        file.Tensor("vocoder.noise.weight", [36, Width]).Tensor("vocoder.noise.bias", [36], (row, _) => row == 0 ? -7 : 0);
        return file.ToArray();
    }

    private sealed class ModelWriter
    {
        private readonly string _architecture;
        private readonly List<(string Name, uint Type, object Value)> _constants = [];
        private readonly List<(string Name, int[] Shape, uint Type, byte[] Data)> _tensors = [];

        public ModelWriter(string architecture)
        {
            _architecture = architecture;
            _constants.AddRange([("general.architecture", 8, architecture), ("general.version", 8, "0.0.1"), ("chibi.layout", 4, 2u)]);
        }

        public ModelWriter Constant(string name, object value)
        {
            var (type, stored) = value switch
            {
                int number => (4u, (object)(uint)number), float => (6u, value), string => (8u, value), string[] or float[] => (9u, value),
                _ => throw new ArgumentOutOfRangeException(nameof(value))
            };
            _constants.Add(($"{_architecture}.{name}", type, stored));
            return this;
        }

        public ModelWriter Norm(string name, int width) => Tensor($"{name}.weight", [width], (_, _) => 1).Tensor($"{name}.bias", [width]);

        public ModelWriter Tensor(string name, int[] shape, Func<int, int, float>? value = null, bool quantized = false)
        {
            int columns = shape.Length > 1 ? shape[1] : 1;
            var values = new float[shape[0] * columns];
            for (int i = 0; i < values.Length; i++) values[i] = value?.Invoke(i / columns, i % columns) ?? 0;
            using var data = new MemoryStream();
            using var writer = new BinaryWriter(data);
            if (!quantized) foreach (float number in values) writer.Write(number);
            else
                foreach (float[] block in values.Chunk(32))
                {
                    // Q8_0: a scale and 32 signed bytes, here from 0 to 64.
                    writer.Write((Half)(1 / 64f));
                    foreach (float number in block) writer.Write((sbyte)(number * 64));
                }
            _tensors.Add((name, shape, quantized ? 8u : 0u, data.ToArray()));
            return this;
        }

        public byte[] ToArray()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(0x46554747u);
            writer.Write(3u);
            writer.Write((ulong)_tensors.Count);
            writer.Write((ulong)_constants.Count);
            foreach (var (name, type, value) in _constants)
            {
                Text(name);
                writer.Write(type);
                Value(value);
            }
            ulong offset = 0;
            foreach (var (name, shape, type, data) in _tensors)
            {
                Text(name);
                writer.Write((uint)shape.Length);
                foreach (int size in shape.Reverse()) writer.Write((ulong)size);
                writer.Write(type);
                writer.Write(offset);
                offset += Padded(data.Length);
            }
            writer.Write(new byte[Padded((int)stream.Position) - (ulong)stream.Position]);
            foreach (var (_, _, _, data) in _tensors)
            {
                writer.Write(data);
                writer.Write(new byte[Padded(data.Length) - (ulong)data.Length]);
            }
            return stream.ToArray();

            static ulong Padded(int length) => (ulong)((length + 31) / 32 * 32);

            void Text(string text)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                writer.Write((ulong)bytes.Length);
                writer.Write(bytes);
            }

            void Value(object value)
            {
                if (value is uint integer) writer.Write(integer);
                else if (value is float number) writer.Write(number);
                else if (value is string text) Text(text);
                else
                {
                    var items = (Array)value;
                    writer.Write(items is string[] ? 8u : 6u);
                    writer.Write((ulong)items.Length);
                    foreach (object item in items) Value(item);
                }
            }
        }
    }
}
