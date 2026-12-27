using Beutl.Extensibility;
using Beutl.Extensions.Voice.Services;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Extensions.Voice;

// Lists Irodori-TTS in Beutl's settings, as VoiceVoxComponentExtension lists VOICEVOX Core.
[Export]
public sealed class IrodoriTtsComponentExtension : RuntimeComponentExtension
{
    // The one installer of Irodori-TTS, which the setup page and the MCP tools ask, too.
    internal static RuntimeComponentInstaller? Installer { get; private set; }

    public override string Name => "Irodori-TTS Component";

    public override string DisplayName => "テキスト読み上げ";

    // Replaced by tests.
    internal IrodoriTtsComponent Component { get; init; } = new();

    public override RuntimeComponent GetComponent() => Component;

    public override void Load(IExtensionContext context)
    {
        base.Load(context);
        Installer = context.Services.GetRequiredService<RuntimeComponentManager>().Find(IrodoriTtsComponent.ComponentId);
    }

    public override void Unload(IExtensionContext context)
    {
        Installer = null;
        base.Unload(context);
    }
}
