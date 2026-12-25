using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Beutl.Extensions.Voice.Services;

// A file that an engine of this extension needs, as it was when this version was released.
internal sealed record EngineFile(string Name, string Url, long Size, string Sha256)
{
    private static readonly HttpClient s_client = new() { Timeout = Timeout.InfiniteTimeSpan };

    // A server that sends nothing for this long is not going to.
    private static readonly TimeSpan s_idleTimeout = TimeSpan.FromMinutes(1);

    public bool IsIn(string directory) =>
        new FileInfo(Path.Combine(directory, Name)) is { Exists: true } file && file.Length == Size;

    public bool IsIntactIn(string directory) => IsIntact(Path.Combine(directory, Name));

    private bool IsIntact(string path)
    {
        if (new FileInfo(path) is not { Exists: true } file || file.Length != Size) return false;
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream)) == Sha256;
    }

    // Puts the file in the directory, unless it is there intact. `report` gets the bytes received so far. What a stopped
    // download received stays beside the file, and the next one goes on from there.
    public async Task DownloadAsync(string directory, Action<long> report, CancellationToken cancellationToken)
    {
        string partial = Path.Combine(directory, Name + ".part");
        while (!await Task.Run(() => IsIntactIn(directory), cancellationToken))
        {
            Directory.CreateDirectory(directory);
            long received = Length(partial);
            CheckFreeSpace(directory, Size - received);
            try { await ReceiveAsync(partial, report, cancellationToken); }
            // A connection that broke after it brought something is worth another one. The file also grows while another
            // Beutl downloads it, which this one waits for.
            catch (Exception ex) when (ex is IOException or TimeoutException or HttpRequestException { StatusCode: null }
                && Length(partial) > received)
            {
                report(Length(partial));
                await Task.Delay(1000, cancellationToken);
                continue;
            }
            if (!await Task.Run(() => IsIntact(partial), cancellationToken))
            {
                File.Delete(partial);
                throw new InvalidDataException($"ダウンロードしたファイルが壊れています: {Name}。もう一度試してください。");
            }
            await Task.Run(() => Retry(() => File.Move(partial, Path.Combine(directory, Name), overwrite: true)), cancellationToken);
            return;
        }

        static long Length(string path) => new FileInfo(path) is { Exists: true } file ? file.Length : 0;
    }

    private async Task ReceiveAsync(string partial, Action<long> report, CancellationToken cancellationToken)
    {
        // Nobody else writes to it meanwhile.
        await using var file = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1 << 17, useAsync: true);
        if (file.Length > Size) file.SetLength(0);
        report(file.Length);
        if (file.Length == Size) return;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(s_idleTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            if (file.Length > 0) request.Headers.Range = new RangeHeaderValue(file.Length, null);
            using var response = await s_client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            response.EnsureSuccessStatusCode();
            // A server that cannot go on from the middle sends the whole file.
            if (response.StatusCode != HttpStatusCode.PartialContent) file.SetLength(0);
            file.Seek(0, SeekOrigin.End);
            await using var body = await response.Content.ReadAsStreamAsync(idle.Token);
            var buffer = new byte[1 << 17];
            for (int count; file.Length <= Size && (count = await body.ReadAsync(buffer, idle.Token)) > 0;)
            {
                idle.CancelAfter(s_idleTimeout);
                await file.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                report(Math.Min(file.Length, Size));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("サーバーからの応答が止まりました。もう一度押すと、続きからダウンロードします。");
        }
    }

    // Moves what was just written, which a virus scanner can hold for a while on Windows.
    public static void Retry(Action move)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                move();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20) { Thread.Sleep(500); }
        }
    }

    private static void CheckFreeSpace(string directory, long needed)
    {
        long available;
        try { available = new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return; /* A network folder does not tell. */ }
        if (available < needed)
            throw new InvalidOperationException($"空き容量が足りません。あと約{DescribeSize(needed - available)}空けてください。");
    }

    public static string DescribeSize(long bytes) => bytes >= 1e9 ? $"{bytes / 1e9:0.0} GB" : $"{Math.Ceiling(bytes / 1e6):0} MB";
}
