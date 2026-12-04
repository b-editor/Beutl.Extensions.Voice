using System.ComponentModel.DataAnnotations;
using Beutl.Audio.Effects;
using Beutl.Extensibility;

namespace Beutl.Extensions.Voice;

public sealed class VoiceExtensionSettings : ExtensionSettings
{
    private bool _skippedForSession;

    public VoiceExtensionSettings()
    {
        ScanProperties<VoiceExtensionSettings>();
        HideCoreInstallPrompt.ValueChanged += (_, _) =>
        {
            _skippedForSession = false;
            OnChanged();
            PromptChanged?.Invoke();
        };
        AddAquesTalkResampling.ValueChanged += (_, _) => OnChanged();
        AquesTalkResamplingMethod.ValueChanged += (_, _) => OnChanged();
    }

    [Display(Name = "VOICEVOX Coreのインストール案内を表示しない")]
    public IProperty<bool> HideCoreInstallPrompt { get; } = Property.CreateValue(false);

    [Display(Name = "リサンプリングを追加する", GroupName = "AquesTalk",
        Description = "AquesTalkPlayerとゆくも!の音声を追加・再生成するときに、音声エフェクトの先頭へ「リサンプリング」を付けます。オフにすると、Beutl標準のサンプリングレート変換を使います。追加済みのエフェクトは変わりません。")]
    public IProperty<bool> AddAquesTalkResampling { get; } = Property.CreateValue(true);

    [Display(Name = "リサンプリングの方式", GroupName = "AquesTalk",
        Description = "新しく付ける「リサンプリング」の方式です。AquesTalkPlayerの試聴にも使います。")]
    public IProperty<ResamplingMethod> AquesTalkResamplingMethod { get; } = Property.CreateValue(ResamplingMethod.CatmullRom);

    // AquesTalk speaks at rates of its own, such as 8 kHz, and sounds muffled through the conversion that otherwise
    // follows the effects. Null leaves its speech to that conversion.
    internal ResamplingMethod? AquesTalkResampling =>
        AddAquesTalkResampling.Value ? AquesTalkResamplingMethod.Value : null;

    internal bool ShouldPrompt => !_skippedForSession && !HideCoreInstallPrompt.Value;
    internal event Action? PromptChanged;

    internal void BeginSession()
    {
        _skippedForSession = false;
        PromptChanged?.Invoke();
    }

    internal void Skip(bool doNotShowAgain)
    {
        if (doNotShowAgain) HideCoreInstallPrompt.Value = true;
        _skippedForSession = true;
        PromptChanged?.Invoke();
    }
}
