using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Beutl.Audio.Effects;
using Reactive.Bindings;

namespace Beutl.Extensions.Voice.ViewModels;

public sealed record ResamplingChoice(ResamplingMethod Method, string Name);

// The extension settings' resampling of AquesTalk speech, shown in the speech tab's settings. Changes made in either
// place, or in another editor's tab, show in all of them.
public sealed class AquesTalkResamplingViewModel : IDisposable
{
    private readonly VoiceExtensionSettings _settings;

    internal AquesTalkResamplingViewModel(VoiceExtensionSettings settings)
    {
        _settings = settings;
        // Named as in the effect's own editor.
        Choices = Enum.GetValues<ResamplingMethod>().Select(method => new ResamplingChoice(method,
            typeof(ResamplingMethod).GetField(method.ToString())?.GetCustomAttribute<DisplayAttribute>()?.GetName()
            ?? method.ToString())).ToArray();
        OnSettingsChanged(null, EventArgs.Empty);
        settings.AddAquesTalkResampling.ValueChanged += OnSettingsChanged;
        settings.AquesTalkResamplingMethod.ValueChanged += OnSettingsChanged;
        IsEnabled.Subscribe(value => settings.AddAquesTalkResampling.Value = value);
        Selected.Subscribe(choice =>
        {
            if (choice != null) settings.AquesTalkResamplingMethod.Value = choice.Method;
        });
    }

    public ResamplingChoice[] Choices { get; }
    public ReactivePropertySlim<bool> IsEnabled { get; } = new(mode: ReactivePropertyMode.DistinctUntilChanged);
    public ReactivePropertySlim<ResamplingChoice?> Selected { get; } = new(mode: ReactivePropertyMode.DistinctUntilChanged);

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        IsEnabled.Value = _settings.AddAquesTalkResampling.Value;
        Selected.Value = Choices.FirstOrDefault(x => x.Method == _settings.AquesTalkResamplingMethod.Value);
    }

    public void Dispose()
    {
        _settings.AddAquesTalkResampling.ValueChanged -= OnSettingsChanged;
        _settings.AquesTalkResamplingMethod.ValueChanged -= OnSettingsChanged;
        IsEnabled.Dispose();
        Selected.Dispose();
    }
}
