using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.Voice.Services;

// The worker refused a request, and still takes others. Option names what it refused, where it says so.
internal sealed class SpeechRequestException(string? option, string message) : Exception(message)
{
    public string? Option { get; } = option;
}

// The worker did not start, or ended before it answered.
internal sealed class SpeechWorkerException(string message) : Exception(message);

// `speech worker` of speech.cpp (https://github.com/nyosegawa/speech.cpp/blob/main/docs/worker.md): a process that keeps a
// model loaded and speaks one request at a time, in JSON lines on its standard streams. It ends once its input closes, which
// also happens when Beutl crashes.
internal sealed class SpeechWorker : IDisposable
{
    private const int Protocol = 4;

    // It reports its progress every second, but for single steps, such as compiling for a GPU when it runs there first.
    private static readonly TimeSpan s_silence = TimeSpan.FromMinutes(5);

    private readonly ILogger _logger = Log.CreateLogger<SpeechWorker>();
    private readonly Process _process;
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
    private string _lastLog = "";
    private int _requests;

    private SpeechWorker(Process process)
    {
        _process = process;
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            _lastLog = e.Data.Trim();
            _logger.LogDebug("{Line}", e.Data);
        };
        process.BeginErrorReadLine();
        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line) _lines.Writer.TryWrite(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* It ended. */ }
            _lines.Writer.TryComplete();
        });
    }

    // The model's sample rate, at which it speaks.
    public int SampleRate { get; private set; }
    public bool HasEnded => _lines.Reader.Completion.IsCompleted;

    public static async Task<SpeechWorker> StartAsync(string program, string model, IEnumerable<string> options,
        CancellationToken cancellationToken)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var start = new ProcessStartInfo(program, ["worker", model, .. options])
        {
            WorkingDirectory = Path.GetDirectoryName(program)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        Process? process;
        try { process = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception ex) { throw new SpeechWorkerException(ex.Message); }
        var worker = new SpeechWorker(process ?? throw new SpeechWorkerException(program));
        try
        {
            var ready = await worker.ReadAsync(cancellationToken);
            if ((string?)ready["type"] != "ready") throw new SpeechWorkerException(DescribeError(ready));
            if ((int?)ready["protocol"] != Protocol) throw new SpeechWorkerException($"protocol {ready["protocol"]}");
            worker.SampleRate = (int)ready["model"]!["sample_rate"]!;
            return worker;
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    // Gives the model a voice from a WAVE file, under a name that it does not have yet.
    public Task AddVoiceAsync(string name, string path, CancellationToken cancellationToken) =>
        RequestAsync(new() { ["type"] = "add_voice", ["name"] = name, ["path"] = path }, null, cancellationToken);

    // 16-bit little-endian mono samples.
    public async Task<byte[]> SynthesizeAsync(JsonObject request, CancellationToken cancellationToken)
    {
        using var samples = new MemoryStream();
        request["type"] = "synthesize";
        await RequestAsync(request, chunk => samples.Write(Convert.FromBase64String((string)chunk["pcm"]!)), cancellationToken);
        return samples.ToArray();
    }

    private async Task RequestAsync(JsonObject request, Action<JsonObject>? receive, CancellationToken cancellationToken)
    {
        string id = (++_requests).ToString();
        request["id"] = id;
        await WriteAsync(request);
        bool cancelled = false;
        while (true)
        {
            JsonObject answer;
            try { answer = await ReadAsync(cancelled ? CancellationToken.None : cancellationToken); }
            catch (OperationCanceledException) when (!cancelled)
            {
                // It still says how the request ended before it takes the next one.
                cancelled = true;
                await WriteAsync(new() { ["type"] = "cancel", ["id"] = id });
                continue;
            }
            switch ((string?)answer["type"])
            {
                case "chunk":
                    receive?.Invoke(answer);
                    break;
                case "end" or "cancelled" or "error" when cancelled:
                    throw new OperationCanceledException(cancellationToken);
                case "end":
                    return;
                case "error":
                    throw new SpeechRequestException((string?)answer["error"]?["option"], DescribeError(answer));
            }
        }
    }

    private async Task WriteAsync(JsonObject message)
    {
        try
        {
            await _process.StandardInput.WriteAsync(message.ToJsonString() + "\n");
            await _process.StandardInput.FlushAsync();
        }
        catch (IOException) { throw await EndedAsync(); }
    }

    private async Task<JsonObject> ReadAsync(CancellationToken cancellationToken)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        silence.CancelAfter(s_silence);
        try { return JsonNode.Parse(await _lines.Reader.ReadAsync(silence.Token))!.AsObject(); }
        catch (ChannelClosedException) { throw await EndedAsync(); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw new SpeechWorkerException(ex.Message); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new SpeechWorkerException("応答がありません。"); }
    }

    private async Task<SpeechWorkerException> EndedAsync()
    {
        // The reason, which it logs last, can still be on its way.
        try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { }
        return new(_lastLog.Length > 0 ? _lastLog : "途中で終了しました。");
    }

    private static string DescribeError(JsonObject answer) => (string?)answer["error"]?["message"] ?? answer.ToJsonString();

    public void Dispose()
    {
        try
        {
            _process.StandardInput.Close();
            _process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { /* It has ended. */ }
        _process.Dispose();
    }
}
