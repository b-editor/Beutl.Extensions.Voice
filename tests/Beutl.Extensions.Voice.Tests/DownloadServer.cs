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
    // The next answers with the last of the files send no more after so many bytes, on a connection that stays open.
    public Queue<int> Stalls { get; set; } = [];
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
        if (from > 0) context.Response.StatusCode = 206;
        var rest = body.AsMemory(from);
        context.Response.ContentLength64 = rest.Length;
        try
        {
            if (name == _files.Keys.Last() && Stalls.TryDequeue(out int length))
            {
                await context.Response.OutputStream.WriteAsync(rest[..length]);
                await context.Response.OutputStream.FlushAsync();
                return;
            }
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
