using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Extensions.Voice.Models;
using Beutl.Extensions.Voice.ViewModels;
using Beutl.Extensions.Voice.Views;

namespace Beutl.Extensions.Voice.Tests;

public class AccentScrollbarTests
{
    [AvaloniaTest]
    public async Task Long_accent_phrase_scrolls_without_the_bar_covering_the_labels()
    {
        string directory = Path.Combine(Path.GetTempPath(), "voice-layout-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        string? previousHome = Environment.GetEnvironmentVariable("BEUTL_HOME");
        Environment.SetEnvironmentVariable("BEUTL_HOME", directory);
        var window = new Window { Width = 260, Height = 640, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            using var model = new VoiceEditorViewModel();
            model.EngineCapabilities.Value = new VoiceEngineCapabilities { EditAccent = true, EditPitch = true };
            model.IsEnabled.Value = true;
            model.AudioQuery.Value = new AudioQueryModel
            {
                AccentPhrases =
                [
                    new AccentPhraseModel
                    {
                        Accent = 2,
                        Moras = Enumerable.Range(0, 12)
                            .Select(_ => new MoraModel { Text = "ア", Vowel = "a", Pitch = 5.0, VowelLength = 0.1 })
                            .ToList()
                    }
                ]
            };
            var view = new VoiceEditorView { DataContext = model };
            window.Content = new ScrollViewer { Content = view };
            window.Show();
            view.FindControl<Expander>("AccentExpander")!.IsExpanded = true;
            await Settle();

            var panel = view.FindControl<AccentPhrasePanel>("AccentPanel")!;
            Assert.That(panel.IsEffectivelyVisible, Is.True);
            var scroll = panel.FindAncestorOfType<ScrollViewer>()!;
            Assert.That(scroll.Extent.Width, Is.GreaterThan(scroll.Viewport.Width),
                "The phrase is wider than the panel, so the horizontal bar is shown.");
            var bar = scroll.GetVisualDescendants().OfType<ScrollBar>()
                .Single(x => x.Orientation == Orientation.Horizontal);
            Assert.That(bar.IsEffectivelyVisible, Is.True);
            double barTop = bar.TranslatePoint(default, window)!.Value.Y;
            double panelBottom = panel.TranslatePoint(new Point(0, panel.Bounds.Height), window)!.Value.Y;
            Assert.That(panelBottom, Is.LessThanOrEqualTo(barTop),
                "The horizontal scrollbar must not cover the accent labels.");

            if (Environment.GetEnvironmentVariable("VOICE_TEST_CAPTURES") is { } captureDirectory)
            {
                Directory.CreateDirectory(captureDirectory);
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(captureDirectory, "accent-scrollbar.png"), new PngBitmapEncoderOptions());
            }
        }
        finally
        {
            window.Close();
            Environment.SetEnvironmentVariable("BEUTL_HOME", previousHome);
            Directory.Delete(directory, true);
        }
    }

    private static async Task Settle()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(20);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
    }
}
