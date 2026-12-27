using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Tests;

// Gives the files of an engine in place of GitHub and Hugging Face.
internal sealed class DownloadServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private readonly Dictionary<string, byte[]> _files;
    private readonly string _url;

    public DownloadServer(Dictionary<string, byte[]> files)
    {
        _files = files;
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        _url = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        _listener.Prefixes.Add(_url);
        _listener.Start();
        _loop = Task.Run(async () =>
        {
            try
            {
                while (_listener.IsListening) await Answer(await _listener.GetContextAsync());
            }
            catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException && !_listener.IsListening) { }
        });
    }

    // What was asked for, as "name" or "name from offset".
    public List<string> Requests { get; } = [];
    // The name of a file that comes with another content.
    public string? Damaged { get; set; }
    // The next answers with the last of the files bring only so many bytes, or zeros after its end, and do not say how many there
    // are. Then they end as if that was all, or nothing more arrives.
    public Queue<(int Bytes, bool Ends)> Cuts { get; set; } = [];
    // Whether every answer has the whole file.
    public bool IgnoresRange { get; set; }
    // While this is not completed, the answer with the last of the files stops in the middle.
    public TaskCompletionSource? Hold { get; set; }

    public RuntimeComponentDownload File(string name) => new(_url + name)
    {
        Size = _files[name].Length,
        Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, Convert.ToHexString(SHA256.HashData(_files[name])))
    };

    private async Task Answer(HttpListenerContext context)
    {
        string name = context.Request.Url!.AbsolutePath.TrimStart('/');
        byte[] body = _files[name];
        if (Damaged == name) body = body.Reverse().ToArray();
        int from = context.Request.Headers["Range"] is { } range ? int.Parse(range["bytes=".Length..^1]) : 0;
        Requests.Add(from == 0 ? name : $"{name} from {from}");
        if (IgnoresRange) from = 0;
        if (from > 0) context.Response.StatusCode = 206;
        var rest = body.AsMemory(from);
        try
        {
            if (name == _files.Keys.Last() && Cuts.TryDequeue(out var cut))
            {
                var part = new byte[cut.Bytes];
                rest[..Math.Min(rest.Length, part.Length)].CopyTo(part);
                context.Response.SendChunked = true;
                await context.Response.OutputStream.WriteAsync(part);
                await context.Response.OutputStream.FlushAsync();
                if (cut.Ends) context.Response.Close();
                return;
            }
            context.Response.ContentLength64 = rest.Length;
            if (Hold is { } hold && name == _files.Keys.Last())
            {
                // In two steps, as Beutl tells the progress every tenth of a second.
                for (int i = 0; i < 2; i++)
                {
                    await context.Response.OutputStream.WriteAsync(rest[..(body.Length / 4)]);
                    await context.Response.OutputStream.FlushAsync();
                    rest = rest[(body.Length / 4)..];
                    await Task.Delay(200);
                }
                await hold.Task;
            }
            await context.Response.OutputStream.WriteAsync(rest);
            context.Response.Close();
        }
        // The one who asked has gone.
        catch (Exception ex) when (ex is HttpListenerException or IOException or InvalidOperationException) { }
    }

    public void Dispose()
    {
        Hold?.TrySetResult();
        _listener.Stop();
        _loop.GetAwaiter().GetResult();
        _listener.Close();
    }
}
