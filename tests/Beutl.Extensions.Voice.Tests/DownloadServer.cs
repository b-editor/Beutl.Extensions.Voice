using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Beutl.Extensions.Voice.Services;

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
    public bool Damaged { get; set; }
    // Ends the next answer after this many bytes, as a connection that breaks does.
    public int? BreakAfter { get; set; }
    // While this is not completed, an answer stops in the middle.
    public TaskCompletionSource? Hold { get; set; }

    public EngineFile File(string name) => new(name, _url + name, _files[name].Length, Convert.ToHexStringLower(SHA256.HashData(_files[name])));

    private async Task Answer(HttpListenerContext context)
    {
        string name = context.Request.Url!.AbsolutePath.TrimStart('/');
        byte[] body = _files[name];
        if (Damaged) body = body.Reverse().ToArray();
        int from = context.Request.Headers["Range"] is { } range ? int.Parse(range["bytes=".Length..^1]) : 0;
        Requests.Add(from == 0 ? name : $"{name} from {from}");
        if (from > 0)
        {
            context.Response.StatusCode = 206;
            context.Response.Headers["Content-Range"] = $"bytes {from}-{body.Length - 1}/{body.Length}";
        }
        var rest = body.AsMemory(from);
        context.Response.ContentLength64 = rest.Length;
        try
        {
            if (BreakAfter is { } length)
            {
                BreakAfter = null;
                await context.Response.OutputStream.WriteAsync(rest[..length]);
                await context.Response.OutputStream.FlushAsync();
                await Task.Delay(200);
                context.Response.Abort();
                return;
            }
            if (Hold is { } hold)
            {
                await context.Response.OutputStream.WriteAsync(rest[..(rest.Length / 2)]);
                await context.Response.OutputStream.FlushAsync();
                await hold.Task;
                rest = rest[(rest.Length / 2)..];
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
