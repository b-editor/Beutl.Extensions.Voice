using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Extensions.Voice.Models;

namespace Beutl.Extensions.Voice.Services;

// Irodori-TTS-Server (https://github.com/Aratako/Irodori-TTS-Server), which the user runs, here or on another computer: OpenAI's
// text-to-speech API with a list of voices and options of Irodori-TTS's own. A voice is a reference recording in the server's
// voices folder, or none at all.
internal static class IrodoriTtsServer
{
    private const string Name = "Irodori-TTS-Server";

    // The first request to a server downloads and loads the model before it is answered.
    private static readonly HttpClient s_client = new() { Timeout = TimeSpan.FromMinutes(30) };

    // Tells the server from others by its health, which it gives without an API key, or, behind a proxy that hides that, by the
    // owner of its models.
    public static async Task<bool> IsServerAsync(VoiceEngineConnection connection, CancellationToken cancellationToken)
    {
        connection = connection with { Url = WithoutApiVersion(connection.Url) };
        return await Try(async () => (await GetAsync(connection, "health", cancellationToken))?["model"]?["hf_checkpoint"] != null)
            || await Try(async () => await FindModelAsync(connection, cancellationToken) != null);

        async Task<bool> Try(Func<Task<bool>> check)
        {
            try { return await check(); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested) { return false; }
        }
    }

    public static async Task<VoiceEngineConnection> DiscoverAsync(VoiceEngineConnection connection, CancellationToken cancellationToken)
    {
        connection = connection with { Url = WithoutApiVersion(connection.Url) };
        var voices = (await GetAsync(connection, "v1/audio/voices", cancellationToken))?["data"]?.AsArray()
            ?? throw new JsonException("声の一覧を読み込めませんでした。");
        string? checkpoint = null;
        try { checkpoint = (string?)(await GetAsync(connection, "health", cancellationToken))?["model"]?["hf_checkpoint"]; }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { /* Only shown beside the name. */ }
        // The MeanFlow variant is faster and takes no description of a voice.
        bool describable = checkpoint?.EndsWith("-MF", StringComparison.OrdinalIgnoreCase) != true;
        return connection with
        {
            Name = string.IsNullOrWhiteSpace(connection.Name) ? Name : connection.Name.Trim(), IsIrodoriTts = true, EngineUuid = "",
            Version = DescribeCheckpoint(checkpoint) ?? connection.Version, Capabilities = IrodoriTtsEngine.Capabilities,
            Voices = voices.Select(voice => (Id: (string)voice!["id"]!, HasNoReference: (bool?)voice["no_ref"] == true))
                .OrderByDescending(voice => voice.HasNoReference)
                .Select(voice => IrodoriTtsEngine.CreateVoice(voice.Id, voice.HasNoReference && describable)).ToArray()
        };
    }

    // Clients of OpenAI's API are given a URL that ends with its version.
    private static string WithoutApiVersion(string url) => url.EndsWith("/v1/", StringComparison.Ordinal) ? url[..^3] : url;

    // "Aratako/Irodori-TTS-v5-Small-Quantized/int8-weight-only" is shown as "v5-Small-Quantized" beside the engine's name.
    private static string? DescribeCheckpoint(string? checkpoint)
    {
        string? repository = checkpoint?.Split('/') is [_, var name, ..] ? name : checkpoint;
        string prefix = IrodoriTtsEngine.Name + "-";
        return repository?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true ? repository[prefix.Length..] : repository;
    }

    private static async Task<string?> FindModelAsync(VoiceEngineConnection connection, CancellationToken cancellationToken) =>
        (string?)(await GetAsync(connection, "v1/models", cancellationToken))?["data"]?.AsArray()
            .FirstOrDefault(model => (string?)model?["owned_by"] == "irodori-tts")?["id"];

    // `connection` is one that was just discovered.
    public static async Task<VoiceSynthesisResult> SynthesizeAsync(VoiceEngineConnection connection, string text, VoiceSettings settings,
        CancellationToken cancellationToken)
    {
        var voice = settings.Irodori ?? new();
        // A voice comes either from reference audio or from a description.
        if (!connection.Voices.Any(x => x.SpeakerUuid == settings.SpeakerUuid && x.AcceptsVoiceCaption)) voice = voice with { VoiceCaption = "" };
        var options = new JsonObject { ["seed"] = voice.Seed };
        if (!string.IsNullOrWhiteSpace(voice.StyleCaption)) options["style_caption"] = voice.StyleCaption.Trim();
        if (!string.IsNullOrWhiteSpace(voice.VoiceCaption)) options["voice_caption"] = voice.VoiceCaption.Trim();
        double speed = Math.Clamp(settings.SpeedScale, 0.25, 4);
        var request = new JsonObject
        {
            ["model"] = await FindModelAsync(connection, cancellationToken) ?? "irodori-tts", ["input"] = text,
            ["voice"] = settings.SpeakerUuid, ["response_format"] = "wav", ["speed"] = speed, ["irodori"] = options
        };
        using var response = await SendAsync(connection, HttpMethod.Post, "v1/audio/speech", request, cancellationToken);
        byte[] wave = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (!VoiceWave.IsWave(wave)) throw new InvalidOperationException("Irodori-TTSが返した音声を読み込めませんでした。");
        wave = VoiceWave.AdjustNoisySilence(wave, settings.PrePhonemeLength, settings.PostPhonemeLength);
        return new(wave, null, "", (settings with { SpeedScale = speed, Irodori = voice }).WithSupportedTuning());
    }

    // What the server tells about itself, which it answers at once even while it generates.
    private static async Task<JsonNode?> GetAsync(VoiceEngineConnection connection, string endpoint, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await SendAsync(connection, HttpMethod.Get, endpoint, null, timeout.Token);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
    }

    private static async Task<HttpResponseMessage> SendAsync(VoiceEngineConnection connection, HttpMethod method, string endpoint,
        JsonObject? json, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(new Uri(connection.Url), endpoint));
        if (connection.ApiKey.Length > 0) request.Headers.Authorization = new("Bearer", connection.ApiKey);
        if (json != null) request.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
        var response = await s_client.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            string name = string.IsNullOrWhiteSpace(connection.Name) ? Name : connection.Name;
            string detail = DescribeError(connection, response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
            throw new HttpRequestException($"{name}: {detail}", null, response.StatusCode);
        }
    }

    private static string DescribeError(VoiceEngineConnection connection, HttpStatusCode status, string body)
    {
        string? message = null;
        try { message = (string?)JsonNode.Parse(body)?["error"]?["message"]; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { /* Not the server's own error. */ }
        message ??= body;
        message = $"HTTP {(int)status} {message[..Math.Min(message.Length, 300)]}";
        return status switch
        {
            HttpStatusCode.Unauthorized => (connection.ApiKey.Length > 0 ? "APIキーが違います。" : "このサーバーにはAPIキーが必要です。")
                + $"「…」の「接続先を編集…」で、サーバーに設定したキー（IRODORI_API_KEY）を入力してください。（{message}）",
            HttpStatusCode.ServiceUnavailable => $"モデルを読み込んでいるか、ほかの音声を生成しています。少し待ってからもう一度試してください。（{message}）",
            _ => message
        };
    }
}
