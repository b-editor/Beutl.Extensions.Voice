// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Beutl.Extensions.Voice.Services.Chibi;

// The constants and tensors of one of chibi-runtime's GGUF files. Its 8-bit matrices are expanded to float32 as they are
// read: the two models then take about 60 MB, and every product is a plain float32 one.
internal sealed class ChibiModelFile
{
    private const uint Float32 = 0, Quantized8 = 8;
    // A Q8_0 block: a float16 scale, then 32 signed bytes.
    private const int BlockValues = 32, BlockBytes = 34;

    private readonly string _architecture;
    private readonly byte[] _bytes;
    private readonly Dictionary<string, object> _constants = [];
    private readonly Dictionary<string, (int[] Shape, uint Type, long Offset)> _tensors = [];
    private readonly long _dataStart;

    public ChibiModelFile(byte[] bytes, string architecture, uint layout)
    {
        _bytes = bytes;
        _architecture = architecture;
        using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
        if (reader.ReadUInt32() != 0x46554747) throw new InvalidDataException("GGUFファイルではありません。");
        reader.ReadUInt32();
        int tensors = checked((int)reader.ReadUInt64());
        int constants = checked((int)reader.ReadUInt64());
        for (int i = 0; i < constants; i++)
        {
            string name = ReadString(reader);
            _constants[name] = ReadValue(reader, reader.ReadUInt32());
        }
        for (int i = 0; i < tensors; i++)
        {
            string name = ReadString(reader);
            var shape = new int[reader.ReadUInt32()];
            // GGUF lists the innermost dimension first.
            for (int d = shape.Length - 1; d >= 0; d--) shape[d] = checked((int)reader.ReadUInt64());
            _tensors[name] = (shape, reader.ReadUInt32(), checked((long)reader.ReadUInt64()));
        }
        long alignment = _constants.TryGetValue("general.alignment", out var value) ? (uint)value : 32;
        _dataStart = (reader.BaseStream.Position + alignment - 1) / alignment * alignment;
        if (Constant<string>("general.architecture") != architecture || Constant<uint>("chibi.layout") != layout)
            throw new InvalidDataException($"{architecture}のモデルとして読み込めないファイルです。");
    }

    public string Version => Constant<string>("general.version");
    public int Int(string name) => checked((int)Constant<uint>($"{_architecture}.{name}"));
    public float Float(string name) => Constant<float>($"{_architecture}.{name}");
    public string Text(string name) => Constant<string>($"{_architecture}.{name}");
    public string[] Texts(string name) => Constant<object[]>($"{_architecture}.{name}").Cast<string>().ToArray();
    public float[] Floats(string name) => Constant<object[]>($"{_architecture}.{name}").Cast<float>().ToArray();

    private T Constant<T>(string name) => _constants.GetValueOrDefault(name) is T value
        ? value : throw new InvalidDataException($"モデルに{name}がありません。");

    // Values in row-major order, as PyTorch lists the dimensions.
    public float[] Tensor(string name, params ReadOnlySpan<int> shape)
    {
        if (!_tensors.TryGetValue(name, out var tensor) || !shape.SequenceEqual(tensor.Shape))
            throw new InvalidDataException($"モデルに{name}がないか、大きさが異なります。");
        int count = 1;
        foreach (int size in shape) count = checked(count * size);
        var data = _bytes.AsSpan(checked((int)(_dataStart + tensor.Offset)));
        var values = new float[count];
        if (tensor.Type == Float32)
        {
            MemoryMarshal.Cast<byte, float>(data[..(count * sizeof(float))]).CopyTo(values);
        }
        else if (tensor.Type == Quantized8 && count % BlockValues == 0)
        {
            for (int block = 0; block < count / BlockValues; block++)
            {
                var source = data.Slice(block * BlockBytes, BlockBytes);
                float scale = (float)BinaryPrimitives.ReadHalfLittleEndian(source);
                for (int i = 0; i < BlockValues; i++) values[block * BlockValues + i] = (sbyte)source[2 + i] * scale;
            }
        }
        else throw new InvalidDataException($"モデルの{name}の形式に対応していません。");
        return values;
    }

    public ChibiLinear Linear(string name, int inputs, int outputs) =>
        new(Tensor($"{name}.weight", outputs, inputs), Tensor($"{name}.bias", outputs), inputs, outputs);

    public ChibiNorm Norm(string name, int width) => new(Tensor($"{name}.weight", width), Tensor($"{name}.bias", width));

    private static string ReadString(BinaryReader reader) =>
        Encoding.UTF8.GetString(reader.ReadBytes(checked((int)reader.ReadUInt64())));

    private static object ReadValue(BinaryReader reader, uint type)
    {
        switch (type)
        {
            case 0: return reader.ReadByte();
            case 1: return reader.ReadSByte();
            case 2: return reader.ReadUInt16();
            case 3: return reader.ReadInt16();
            case 4: return reader.ReadUInt32();
            case 5: return reader.ReadInt32();
            case 6: return reader.ReadSingle();
            case 7: return reader.ReadByte() != 0;
            case 8: return ReadString(reader);
            case 9:
                uint item = reader.ReadUInt32();
                var items = new object[checked((int)reader.ReadUInt64())];
                for (int i = 0; i < items.Length; i++) items[i] = ReadValue(reader, item);
                return items;
            case 10: return reader.ReadUInt64();
            case 11: return reader.ReadInt64();
            case 12: return reader.ReadDouble();
            default: throw new InvalidDataException($"GGUFの値の型 {type} に対応していません。");
        }
    }
}
