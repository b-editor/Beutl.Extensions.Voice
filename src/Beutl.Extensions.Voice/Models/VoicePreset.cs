using System.Text.Json.Serialization;

namespace Beutl.Extensions.Voice.Models;

public sealed record VoicePreset
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public VoiceSettings Settings { get; init; } = new();
    public VoiceLipSyncPreset? LipSync { get; init; }
    public VoiceSubtitleTemplate? Subtitle { get; init; }
}

// Keep the serialized object immutable when presets are copied or edited in another tab.
public sealed record VoiceLipSyncPreset(string PsdPath, string ObjectJson);

public sealed record VoiceGeneration
{
    public string Text { get; init; } = "";
    public VoiceSettings Settings { get; init; } = new();
    public Guid? PresetId { get; init; }
    public string? PresetName { get; init; }
    public string AudioQueryJson { get; init; } = "";

    // The text as it is heard, for captions and names.
    [JsonIgnore]
    public string SpokenText => Settings.Irodori == null ? Text : IrodoriVoice.RemoveTags(Text);
}
