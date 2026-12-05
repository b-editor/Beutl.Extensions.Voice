using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.Operators;
using Beutl.ProjectSystem;

namespace Beutl.Extensions.Voice.Services;

internal static class VoicePlacement
{
    // Speech placed past the scene's end lengthens the scene only while the timeline is set to adjust its duration.
    public static bool AutoAdjustsDuration(EditorConfig? config) => config?.AutoAdjustSceneDuration.Value ?? true;

    // Places one speech element as the speech tab's Add button does: on the first free layer from its own, linked to
    // the scene's character showing the same PSD or to one the template or preset brings, and captioned below it.
    // createNewCharacter adds the template's character even when the scene already shows the same PSD.
    // Call inside the history transaction that adds the speech.
    public static void Place(Scene scene, Element speech, VoiceLipSyncPreset? lipSync, Element? subtitleTemplate,
        bool autoAdjustDuration = true, bool createNewCharacter = false)
    {
        speech.ZIndex.Value = PsdLipSyncPresets.FreeLayer(scene, speech.Range, speech.ZIndex.Value);
        scene.AddChild(speech, ElementOverlapHandling.ThrowException, autoAdjustDuration);
        // A saved character that cannot be restored (for example, PsdTachie is not installed) leaves audio only.
        if (lipSync != null && PsdLipSyncPresets.CanRestore(lipSync))
            PsdLipSyncPresets.Connect(scene, [(speech.Objects.OfType<TtsController>().Single(), lipSync)],
                autoAdjustDuration, createNewCharacter: createNewCharacter);
        VoiceSubtitles.Place(scene, speech, subtitleTemplate, autoAdjustDuration);
    }
}
