// Ported from chibi-runtime (Apache License 2.0) with changes; see THIRD-PARTY-NOTICES.md.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Beutl.Extensions.Voice.Services.Chibi;

// A matrix kept [outputs, inputs], and its bias.
internal sealed record ChibiLinear(float[] Weight, float[]? Bias, int Inputs, int Outputs)
{
    public float[] Apply(ReadOnlySpan<float> x, int rows) => ChibiMath.Multiply(x, Weight, Bias, rows, Inputs, Outputs);

    // Some of its outputs, such as the queries of a matrix that gives queries, keys and values.
    public ChibiLinear Slice(int start, int count) => new(Weight.AsSpan(start * Inputs, count * Inputs).ToArray(),
        Bias?.AsSpan(start, count).ToArray(), Inputs, count);
}

internal sealed record ChibiNorm(float[] Weight, float[] Bias)
{
    public float[] Of(ReadOnlySpan<float> x)
    {
        var y = x.ToArray();
        ChibiMath.LayerNorm(y, Weight, Bias);
        return y;
    }
}

// Operations over row-major [rows, width] arrays, vectorized with what the platform has.
internal static class ChibiMath
{
    // x[rows, inputs] · w[outputs, inputs]ᵀ + bias, four outputs at a time.
    public static float[] Multiply(ReadOnlySpan<float> x, ReadOnlySpan<float> w, float[]? bias, int rows, int inputs, int outputs)
    {
        var y = new float[rows * outputs];
        int size = Vector<float>.Count;
        for (int r = 0; r < rows; r++)
        {
            var row = x.Slice(r * inputs, inputs);
            var result = y.AsSpan(r * outputs, outputs);
            ref float xs = ref MemoryMarshal.GetReference(row);
            int o = 0;
            for (; o + 4 <= outputs; o += 4)
            {
                ref float w0 = ref MemoryMarshal.GetReference(w.Slice(o * inputs, 4 * inputs));
                ref float w1 = ref System.Runtime.CompilerServices.Unsafe.Add(ref w0, inputs);
                ref float w2 = ref System.Runtime.CompilerServices.Unsafe.Add(ref w1, inputs);
                ref float w3 = ref System.Runtime.CompilerServices.Unsafe.Add(ref w2, inputs);
                Vector<float> a0 = default, a1 = default, a2 = default, a3 = default, b0 = default, b1 = default, b2 = default, b3 = default;
                int i = 0;
                for (; i + 2 * size <= inputs; i += 2 * size)
                {
                    var u = Vector.LoadUnsafe(ref xs, (nuint)i);
                    var v = Vector.LoadUnsafe(ref xs, (nuint)(i + size));
                    a0 = Vector.MultiplyAddEstimate(u, Vector.LoadUnsafe(ref w0, (nuint)i), a0);
                    a1 = Vector.MultiplyAddEstimate(u, Vector.LoadUnsafe(ref w1, (nuint)i), a1);
                    a2 = Vector.MultiplyAddEstimate(u, Vector.LoadUnsafe(ref w2, (nuint)i), a2);
                    a3 = Vector.MultiplyAddEstimate(u, Vector.LoadUnsafe(ref w3, (nuint)i), a3);
                    b0 = Vector.MultiplyAddEstimate(v, Vector.LoadUnsafe(ref w0, (nuint)(i + size)), b0);
                    b1 = Vector.MultiplyAddEstimate(v, Vector.LoadUnsafe(ref w1, (nuint)(i + size)), b1);
                    b2 = Vector.MultiplyAddEstimate(v, Vector.LoadUnsafe(ref w2, (nuint)(i + size)), b2);
                    b3 = Vector.MultiplyAddEstimate(v, Vector.LoadUnsafe(ref w3, (nuint)(i + size)), b3);
                }
                float s0 = Vector.Sum(a0 + b0), s1 = Vector.Sum(a1 + b1), s2 = Vector.Sum(a2 + b2), s3 = Vector.Sum(a3 + b3);
                for (; i < inputs; i++)
                {
                    float value = row[i];
                    s0 += value * w[o * inputs + i];
                    s1 += value * w[(o + 1) * inputs + i];
                    s2 += value * w[(o + 2) * inputs + i];
                    s3 += value * w[(o + 3) * inputs + i];
                }
                result[o] = s0;
                result[o + 1] = s1;
                result[o + 2] = s2;
                result[o + 3] = s3;
            }
            for (; o < outputs; o++) result[o] = Dot(row, w.Slice(o * inputs, inputs));
            if (bias != null) Add(result, bias);
        }
        return y;
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int size = Vector<float>.Count, i = 0;
        Vector<float> sum = default;
        for (; i + size <= a.Length; i += size) sum = Vector.MultiplyAddEstimate(new Vector<float>(a[i..]), new Vector<float>(b[i..]), sum);
        float result = Vector.Sum(sum);
        for (; i < a.Length; i++) result += a[i] * b[i];
        return result;
    }

    // x += y
    public static void Add(Span<float> x, ReadOnlySpan<float> y)
    {
        int size = Vector<float>.Count, i = 0;
        for (; i + size <= x.Length; i += size) (new Vector<float>(x[i..]) + new Vector<float>(y[i..])).CopyTo(x[i..]);
        for (; i < x.Length; i++) x[i] += y[i];
    }

    // x += y · z
    public static void AddProduct(Span<float> x, ReadOnlySpan<float> y, ReadOnlySpan<float> z)
    {
        int size = Vector<float>.Count, i = 0;
        for (; i + size <= x.Length; i += size)
            Vector.MultiplyAddEstimate(new Vector<float>(y[i..]), new Vector<float>(z[i..]), new Vector<float>(x[i..])).CopyTo(x[i..]);
        for (; i < x.Length; i++) x[i] += y[i] * z[i];
    }

    public static void LayerNorm(Span<float> x, ReadOnlySpan<float> weight, ReadOnlySpan<float> bias)
    {
        int width = weight.Length;
        for (int start = 0; start < x.Length; start += width)
        {
            var row = x.Slice(start, width);
            float mean = 0, variance = 0;
            foreach (float value in row) mean += value;
            mean /= width;
            foreach (float value in row) variance += (value - mean) * (value - mean);
            float scale = 1 / MathF.Sqrt(variance / width + 1e-5f);
            for (int i = 0; i < width; i++) row[i] = (row[i] - mean) * scale * weight[i] + bias[i];
        }
    }

    // The erf form, as PyTorch's; erf by Abramowitz and Stegun 7.1.26.
    public static void Gelu(Span<float> x)
    {
        int size = Vector<float>.Count, i = 0;
        for (; i + size <= x.Length; i += size) Gelu(new Vector<float>(x[i..])).CopyTo(x[i..]);
        if (i == x.Length) return;
        Span<float> rest = stackalloc float[size];
        rest.Clear();
        x[i..].CopyTo(rest);
        Gelu(new Vector<float>(rest)).CopyTo(rest);
        rest[..(x.Length - i)].CopyTo(x[i..]);
    }

    private static Vector<float> Gelu(Vector<float> value)
    {
        var a = Vector.Abs(value) * new Vector<float>(0.70710678f);
        var t = Vector<float>.One / (Vector<float>.One + new Vector<float>(0.3275911f) * a);
        var p = new Vector<float>(1.0614054f);
        p = new Vector<float>(-1.4531521f) + t * p;
        p = new Vector<float>(1.4214137f) + t * p;
        p = new Vector<float>(-0.28449674f) + t * p;
        p = new Vector<float>(0.2548296f) + t * p;
        var y = Vector<float>.One - t * p * Vector.Exp(-a * a);
        var erf = Vector.ConditionalSelect(Vector.LessThan(value, Vector<float>.Zero), -y, y);
        return new Vector<float>(0.5f) * value * (Vector<float>.One + erf);
    }

    // The softmax of row · scale, in place.
    public static void Softmax(Span<float> row, float scale)
    {
        float top = float.NegativeInfinity, total = 0;
        foreach (float value in row) top = MathF.Max(top, value);
        int size = Vector<float>.Count, i = 0;
        Vector<float> sum = default, shift = new(top), factor = new(scale);
        for (; i + size <= row.Length; i += size)
        {
            var e = Vector.Exp((new Vector<float>(row[i..]) - shift) * factor);
            e.CopyTo(row[i..]);
            sum += e;
        }
        total = Vector.Sum(sum);
        for (; i < row.Length; i++) total += row[i] = MathF.Exp((row[i] - top) * scale);
        float inverse = 1 / total;
        for (i = 0; i < row.Length; i++) row[i] *= inverse;
    }

    // Scaled dot-product attention of n queries over m keys and values, split into heads. Row i of q starts at i * qStride;
    // the keys of row j at j * kvStride, and its values right after them.
    public static float[] Attend(ReadOnlySpan<float> q, int qStride, int n, ReadOnlySpan<float> kv, int kvStride, int m, int width, int heads)
    {
        int size = width / heads;
        float scale = 1 / MathF.Sqrt(size);
        var output = new float[n * width];
        var queries = new float[n * size];
        var keys = new float[m * size];
        var values = new float[size * m];
        for (int head = 0; head < heads; head++)
        {
            int at = head * size;
            for (int i = 0; i < n; i++) q.Slice(i * qStride + at, size).CopyTo(queries.AsSpan(i * size));
            for (int j = 0; j < m; j++)
            {
                kv.Slice(j * kvStride + at, size).CopyTo(keys.AsSpan(j * size));
                var row = kv.Slice(j * kvStride + width + at, size);
                for (int c = 0; c < size; c++) values[c * m + j] = row[c];
            }
            var scores = Multiply(queries, keys, null, n, size, m);
            for (int i = 0; i < n; i++) Softmax(scores.AsSpan(i * m, m), scale);
            var mixed = Multiply(scores, values, null, n, m, size);
            for (int i = 0; i < n; i++) mixed.AsSpan(i * size, size).CopyTo(output.AsSpan(i * width + at));
        }
        return output;
    }

    public static int ArgMax(ReadOnlySpan<float> row)
    {
        int best = 0;
        for (int i = 1; i < row.Length; i++) if (row[i] > row[best]) best = i;
        return best;
    }
}
