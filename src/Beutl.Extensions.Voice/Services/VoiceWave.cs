using System.Buffers.Binary;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Media;
using Beutl.Media.Decoding;

namespace Beutl.Extensions.Voice.Services;

internal readonly record struct VoiceWaveFormat(int Tag, int Channels, int SampleRate, int BitsPerSample, int DataOffset, int DataLength)
{
    public bool IsPcm16 => Tag == 1 && BitsPerSample == 16 && Channels > 0;
}

// The RIFF WAVE files that engines return, read only as far as the speech needs.
internal static class VoiceWave
{
    // About -66 dBFS: quieter than speech starts, but above the ripple a resampler leaves ahead of a sound.
    private const int SilenceThreshold = 16;
    private const double MaxSilenceSeconds = 60;
    // -60 and -40 dBFS: how loud the background noise of generated speech is taken to be at least and at most.
    private const int QuietestSpeech = 33, LoudestNoise = 328;

    public static bool TryReadFormat(ReadOnlySpan<byte> wave, out VoiceWaveFormat format)
    {
        format = default;
        if (wave.Length < 12 || !wave[..4].SequenceEqual("RIFF"u8) || !wave.Slice(8, 4).SequenceEqual("WAVE"u8)) return false;
        int tag = 0, channels = 0, rate = 0, bits = 0;
        long position = 12;
        while (position + 8 <= wave.Length)
        {
            var id = wave.Slice((int)position, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(wave.Slice((int)position + 4, 4));
            int body = (int)position + 8;
            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= wave.Length)
            {
                tag = BinaryPrimitives.ReadUInt16LittleEndian(wave.Slice(body, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wave.Slice(body + 2, 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(wave.Slice(body + 4, 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(wave.Slice(body + 14, 2));
                // WAVE_FORMAT_EXTENSIBLE names the sample format in the first bytes of its subformat GUID.
                if (tag == 0xFFFE && size >= 40 && body + 26 <= wave.Length)
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(wave.Slice(body + 24, 2));
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (rate <= 0 || channels <= 0) return false;
                // Streaming writers leave the size unset, so the data runs to the end of the file.
                format = new(tag, channels, rate, bits, body, (int)Math.Min(size, (uint)(wave.Length - body)));
                return true;
            }
            position = body + (long)size + (size & 1);
        }
        return false;
    }

    public static bool IsWave(ReadOnlySpan<byte> wave) => TryReadFormat(wave, out _);

    // Replaces the silence at either end of 16-bit PCM speech with the given lengths, so that engines that pad their
    // speech themselves start and end it as the other engines do. Other formats are returned unchanged.
    public static byte[] AdjustSilence(byte[] wave, double leading, double trailing)
    {
        if (!TryReadFormat(wave, out var format) || !format.IsPcm16) return wave;
        int frameSize = format.Channels * 2;
        var data = wave.AsSpan(format.DataOffset, format.DataLength - format.DataLength % frameSize);
        int frames = data.Length / frameSize;
        int first = 0;
        while (first < frames && IsSilent(data, first, frameSize)) first++;
        // Nothing audible: there is no speech to place the silence around.
        if (first == frames) return wave;
        int last = frames - 1;
        while (IsSilent(data, last, frameSize)) last--;
        long leadingBytes = (long)Frames(leading, format.SampleRate) * frameSize;
        long trailingBytes = (long)Frames(trailing, format.SampleRate) * frameSize;
        int body = (last - first + 1) * frameSize;
        long length = leadingBytes + body + trailingBytes;
        if (length > int.MaxValue - 44) return wave;
        var result = new byte[44 + length];
        WriteHeader(result, format.Channels, format.SampleRate, (int)length);
        data.Slice(first * frameSize, body).CopyTo(result.AsSpan(44 + (int)leadingBytes));
        return result;
    }

    // As AdjustSilence, for speech that is never quite silent: a neural codec can click at the very start, and a cloned voice
    // brings the noise of its recording. The speech lasts while it stays above that noise, and up to 50 ms on either side of
    // it are kept, where a breath or a soft consonant can lie below.
    public static byte[] AdjustNoisySilence(byte[] wave, double leading, double trailing)
    {
        if (!TryReadFormat(wave, out var format) || !format.IsPcm16) return wave;
        int frameSize = format.Channels * 2, window = format.SampleRate / 100;
        var data = wave.AsSpan(format.DataOffset, format.DataLength - format.DataLength % frameSize);
        int frames = data.Length / frameSize;
        var peaks = new int[window == 0 ? 0 : frames / window];
        for (int i = 0; i < peaks.Length; i++)
        {
            var samples = data.Slice(i * window * frameSize, window * frameSize);
            for (int at = 0; at < samples.Length; at += 2)
                peaks[i] = Math.Max(peaks[i], Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(samples[at..])));
        }
        // Four times the quietest moment, about 12 dB above it, for 30 ms: longer than a click.
        int threshold = peaks.Length == 0 ? 0 : Math.Clamp(4 * peaks.Min(), QuietestSpeech, LoudestNoise), first = -1, last = -1;
        for (int i = 0; i + 3 <= peaks.Length; i++)
        {
            if (peaks[i] <= threshold || peaks[i + 1] <= threshold || peaks[i + 2] <= threshold) continue;
            if (first < 0) first = i;
            last = i + 2;
        }
        if (first < 0) return wave;
        int start = first * window, end = (last + 1) * window, margin = format.SampleRate / 20;
        int leadingFrames = Frames(leading, format.SampleRate), trailingFrames = Frames(trailing, format.SampleRate);
        int before = Math.Min(Math.Min(leadingFrames, margin), start), after = Math.Min(Math.Min(trailingFrames, margin), frames - end);
        long length = ((long)leadingFrames + (end - start) + trailingFrames) * frameSize;
        if (length > int.MaxValue - 44) return wave;
        var result = new byte[44 + length];
        WriteHeader(result, format.Channels, format.SampleRate, (int)length);
        var kept = result.AsSpan(44 + (leadingFrames - before) * frameSize, (before + end - start + after) * frameSize);
        data.Slice((start - before) * frameSize, kept.Length).CopyTo(kept);
        // The noise fades from and to the silence around it, which would otherwise tick.
        int fade = Math.Min(format.SampleRate / 200, kept.Length / frameSize / 2);
        for (int i = 0; i < fade; i++)
        for (int at = 0; at < frameSize; at += 2)
        {
            Scale(kept[(i * frameSize + at)..], i / (float)fade);
            Scale(kept[(kept.Length - (i + 1) * frameSize + at)..], i / (float)fade);
        }
        return result;

        static void Scale(Span<byte> sample, float gain) =>
            BinaryPrimitives.WriteInt16LittleEndian(sample, (short)(BinaryPrimitives.ReadInt16LittleEndian(sample) * gain));
    }

    // The beginning of a recording in any format the decoders open, mixed to mono, at its own sample rate.
    public static byte[] Read(string path, DecoderRegistry decoders, int seconds)
    {
        MediaReader reader;
        try { reader = MediaReader.Open(path, new MediaOptions(MediaMode.Audio), decoders); }
        catch (UnsupportedMediaException ex) { throw new InvalidOperationException("この形式の音声は読み込めません。WAVに変換してください。", ex); }
        using (reader)
        {
            if (!reader.HasAudio) throw new InvalidOperationException("音声が入っていません。");
            int sampleRate = reader.AudioInfo.SampleRate;
            var samples = new float[(int)(Math.Min(reader.AudioInfo.Duration.ToDouble(), seconds) * sampleRate)];
            int count = 0;
            while (count < samples.Length && reader.ReadAudio(count, Math.Min(sampleRate, samples.Length - count), out var buffer))
            {
                using (buffer)
                {
                    int read = Math.Min(buffer.SampleCount, samples.Length - count);
                    if (read == 0) break;
                    for (int channel = 0; channel < buffer.ChannelCount; channel++)
                    {
                        var data = buffer.GetChannelData(channel);
                        for (int i = 0; i < read; i++) samples[count + i] += data[i] / buffer.ChannelCount;
                    }
                    count += read;
                }
            }
            if (count == 0) throw new InvalidOperationException("音声が入っていません。");
            return Create(samples.AsSpan(0, count), sampleRate);
        }
    }

    // Mono samples that are 16-bit PCM already.
    public static byte[] Create(ReadOnlySpan<byte> samples, int sampleRate)
    {
        var wave = new byte[44 + samples.Length];
        WriteHeader(wave, 1, sampleRate, samples.Length);
        samples.CopyTo(wave.AsSpan(44));
        return wave;
    }

    // Mono samples between -1 and 1 as 16-bit PCM.
    public static byte[] Create(ReadOnlySpan<float> samples, int sampleRate)
    {
        var wave = new byte[44 + samples.Length * 2];
        WriteHeader(wave, 1, sampleRate, samples.Length * 2);
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(44 + i * 2), (short)MathF.Round(Math.Clamp(samples[i], -1, 1) * short.MaxValue));
        return wave;
    }

    // Converts 16-bit PCM to the sample rate with the node behind Beutl's resampling effect, so that a preview sounds as
    // the timeline will. Before and after the speech is silence.
    public static byte[] Resample(byte[] wave, int sampleRate, ResamplingMethod method)
    {
        if (!TryReadFormat(wave, out var format) || !format.IsPcm16 || sampleRate <= 0 || format.SampleRate == sampleRate) return wave;
        int channels = format.Channels;
        long frames = format.DataLength / (channels * 2);
        long outputFrames = (long)Math.Ceiling(frames * (double)sampleRate / format.SampleRate);
        long length = outputFrames * channels * 2;
        if (length == 0 || length > int.MaxValue - 44) return wave;
        using var source = new WaveNode(wave, format);
        using var node = new ResamplingNode
        {
            SourceSampleRate = format.SampleRate, ChannelCount = channels, Method = Property.CreateValue(method)
        };
        node.AddInput(source);
        var range = new TimeRange(MediaTime.Zero, AudioProcessContext.GetDurationForSampleCount((int)outputFrames, sampleRate));
        using var buffer = node.Process(new AudioProcessContext(range, sampleRate, new AnimationSampler(), null));
        var result = new byte[44 + length];
        WriteHeader(result, channels, sampleRate, (int)length);
        var output = result.AsSpan(44);
        for (int ch = 0; ch < channels; ch++)
        {
            var data = buffer.GetChannelData(ch);
            for (int i = 0; i < outputFrames; i++)
                BinaryPrimitives.WriteInt16LittleEndian(output[((i * channels + ch) * 2)..],
                    (short)Math.Clamp(MathF.Round(data[i] * 32768), short.MinValue, short.MaxValue));
        }
        return result;
    }

    // Reads the 16-bit PCM at its own rate, the only rate the resampling node asks for.
    private sealed class WaveNode(byte[] wave, VoiceWaveFormat format) : AudioNode
    {
        public override AudioBuffer Process(AudioProcessContext context)
        {
            int channels = format.Channels;
            var input = wave.AsSpan(format.DataOffset, format.DataLength);
            long frames = format.DataLength / (channels * 2);
            long start = context.TimeRange.Start.ToSamples(format.SampleRate, MidpointRounding.ToEven);
            // A new buffer is silent, which is what follows the speech.
            var buffer = new AudioBuffer(format.SampleRate, channels, context.GetSampleCount());
            int count = (int)Math.Clamp(frames - start, 0, buffer.SampleCount);
            for (int ch = 0; ch < channels; ch++)
            {
                var data = buffer.GetChannelData(ch);
                for (int i = 0; i < count; i++)
                    data[i] = BinaryPrimitives.ReadInt16LittleEndian(input[(int)(((start + i) * channels + ch) * 2)..]) / 32768f;
            }
            return RecordProcessedOutput(buffer);
        }
    }

    private static void WriteHeader(Span<byte> header, int channels, int sampleRate, int length)
    {
        int frameSize = channels * 2;
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 36 + length);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], sampleRate * frameSize);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], (short)frameSize);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], length);
    }

    private static bool IsSilent(ReadOnlySpan<byte> data, int frame, int frameSize)
    {
        var samples = data.Slice(frame * frameSize, frameSize);
        for (int i = 0; i < samples.Length; i += 2)
            if (Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(samples[i..])) > SilenceThreshold) return false;
        return true;
    }

    private static int Frames(double seconds, int sampleRate) =>
        (int)Math.Round(Math.Clamp(double.IsFinite(seconds) ? seconds : 0, 0, MaxSilenceSeconds) * sampleRate);
}
