using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Beutl.Extensions.Voice.Models;

public sealed record VoiceEngineConnection
{
    public static readonly VoiceEngineConnection Core = new() { Id = VoiceSettings.CoreEngineId, Name = "VOICEVOX Core" };

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
    // The app of the engine: the program AquesTalkPlayer is run as, or the app that starts an HTTP engine.
    public string ApplicationPath { get; init; } = "";
    public string EngineUuid { get; init; } = "";
    public string Version { get; init; } = "";
    // Whether this is Irodori-TTS, on this computer or, at the URL, Irodori-TTS-Server.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsIrodoriTts { get; init; }
    // What the server at the URL asks for, if it does. VoiceEngineStore keeps it apart from the list of engines.
    [JsonIgnore]
    public string ApiKey { get; init; } = "";
    public VoiceEngineCapabilities Capabilities { get; init; } = new();
    public VoiceMetadata[] Voices { get; init; } = [];

    [JsonIgnore]
    public bool IsCore => Id == VoiceSettings.CoreEngineId;

    [JsonIgnore]
    public bool IsAquesTalkPlayer => Id == VoiceSettings.AquesTalkPlayerEngineId;

    // These two are spoken by this extension, from the files in ApplicationPath that it downloaded.
    [JsonIgnore]
    public bool IsChibiTts => Id == VoiceSettings.ChibiTtsEngineId;

    [JsonIgnore]
    public bool IsLocalIrodoriTts => Id == VoiceSettings.IrodoriTtsEngineId;

    // Whether the engine is a server at Url, rather than one of which there is a single registration.
    [JsonIgnore]
    public bool IsHttp => !IsCore && !IsAquesTalkPlayer && !IsChibiTts && !IsLocalIrodoriTts;

    // The name MCP tools give the kind of engine.
    [JsonIgnore]
    public string Kind => IsCore ? "core" : IsAquesTalkPlayer ? "aquestalkplayer" : IsChibiTts ? "chibi-tts"
        : IsLocalIrodoriTts ? "irodori-tts" : IsIrodoriTts ? "irodori-tts-server" : "http";

    // Where the engine is: its URL, the app that speaks, or its model files.
    [JsonIgnore]
    public string Location => IsHttp ? Url : ApplicationPath;

    // What a control or a log shows of it, which must not be the API key.
    public override string ToString() => Name;
}

public sealed record VoiceEngineCapabilities
{
    public const string AivisSpeechUuid = "1b4a5014-d9fd-11ee-b97d-83c170a68ed3";

    public bool AdjustSpeed { get; init; } = true;
    public bool AdjustPitch { get; init; } = true;
    public bool AdjustIntonation { get; init; } = true;
    public bool AdjustVolume { get; init; } = true;
    public bool EditAccent { get; init; } = true;
    // Whether the pitch of each mora can be edited along with the accents.
    public bool EditPitch { get; init; } = true;
    public bool TempoDynamics { get; init; }

    [JsonIgnore]
    public string IntonationLabel => TempoDynamics ? "感情" : "抑揚";

    internal static VoiceEngineCapabilities FromManifest(JsonObject? manifest, string engineUuid)
    {
        var features = manifest?["supported_features"] as JsonObject;
        bool aivis = string.Equals(engineUuid, AivisSpeechUuid, StringComparison.OrdinalIgnoreCase);
        return new()
        {
            AdjustSpeed = Supports("adjust_speed_scale"), AdjustPitch = Supports("adjust_pitch_scale"),
            AdjustIntonation = Supports("adjust_intonation_scale"), AdjustVolume = Supports("adjust_volume_scale"),
            EditAccent = !aivis && Supports("adjust_mora_pitch"), TempoDynamics = aivis
        };

        // Older VOICEVOX-compatible engines predate engine_manifest; their standard controls still work.
        bool Supports(string name) => features?[name] is JsonValue value && value.TryGetValue<bool>(out bool supported)
            ? supported : features?[name] is JsonObject feature ? (bool?)feature["value"] ?? true : true;
    }
}
