using Beutl.Extensibility;
using Beutl.Extensions.Voice.Services;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Extensions.Voice;

// Lists VOICEVOX Core in Beutl's settings, where it is installed and uninstalled as well. Beutl loads this one before the other
// extensions of the package, and also in the installed MCP server.
[Export]
public sealed class VoiceVoxComponentExtension : RuntimeComponentExtension
{
    // The one installer of VOICEVOX Core, which the dialog and the MCP tools ask, too.
    internal static RuntimeComponentInstaller? Installer { get; private set; }

    public override string Name => "VOICEVOX Core Component";

    public override string DisplayName => "テキスト読み上げ";

    // Replaced by tests.
    internal VoiceVoxComponent Component { get; init; } = new();

    public override RuntimeComponent GetComponent() => Component;

    public override void Load(IExtensionContext context)
    {
        base.Load(context);
        Installer = context.Services.GetRequiredService<RuntimeComponentManager>().Find(VoiceVoxComponent.ComponentId);
    }

    public override void Unload(IExtensionContext context)
    {
        Installer = null;
        base.Unload(context);
    }
}
