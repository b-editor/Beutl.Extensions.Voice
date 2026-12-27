using Beutl.Extensibility;
using Beutl.Extensions.Voice.Services;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Extensions.Voice;

// Lists Chibi-TTS in Beutl's settings, as VoiceVoxComponentExtension lists VOICEVOX Core.
[Export]
public sealed class ChibiTtsComponentExtension : RuntimeComponentExtension
{
    // The one installer of Chibi-TTS, which the setup page and the MCP tools ask, too.
    internal static RuntimeComponentInstaller? Installer { get; private set; }

    public override string Name => "Chibi-TTS Component";

    public override string DisplayName => "テキスト読み上げ";

    // Replaced by tests.
    internal ChibiTtsComponent Component { get; init; } = new();

    public override RuntimeComponent GetComponent() => Component;

    public override void Load(IExtensionContext context)
    {
        base.Load(context);
        Installer = context.Services.GetRequiredService<RuntimeComponentManager>().Find(ChibiTtsComponent.ComponentId);
    }

    public override void Unload(IExtensionContext context)
    {
        Installer = null;
        base.Unload(context);
    }
}
