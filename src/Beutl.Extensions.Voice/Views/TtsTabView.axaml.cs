using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.Extensions.Voice.ViewModels;

namespace Beutl.Extensions.Voice.Views;

public partial class TtsTabView : UserControl
{
    public TtsTabView()
    {
        InitializeComponent();
        // The tab strip would otherwise switch pages on Left/Right once a tab has keyboard focus.
        PageTabs.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => DictionaryPage.DataContext = (DataContext as TtsTabViewModel)?.Dictionary;
        AttachedToVisualTree += async (_, _) =>
        {
            if (DataContext is TtsTabViewModel { SelectedPage.Value: 2 } model) await model.Dictionary.Activate();
        };
    }

    internal void ShowSettings() => PageTabs.SelectedIndex = 3;

    private async void PageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not TabStrip tabs || DataContext is not TtsTabViewModel model) return;
        if (tabs.SelectedIndex == 1) model.Script.RefreshPresets();
        // Carousel caches its controls; leaving a page does not detach it from the visual tree.
        if (this.FindControl<LocalEngineSetupView>("EngineSetup") is not { } setup) return;
        if (tabs.SelectedIndex != 3) setup.CloseSession();
        else if (TopLevel.GetTopLevel(setup) != null) await setup.RefreshSession();
        if (tabs.SelectedIndex == 2 && TopLevel.GetTopLevel(this) != null) await model.Dictionary.Activate();
    }

    private void EngineConnected(object? sender, EventArgs e)
    {
        if (DataContext is TtsTabViewModel model && sender is LocalEngineSetupView
            { DataContext: LocalEngineSetupViewModel { SelectedConnection: { } selected } })
        {
            model.RefreshEngines();
            model.SelectedEngine.Value = model.Engines.Value.FirstOrDefault(x => x.Id == selected.Id);
            PageTabs.SelectedIndex = 0;
        }
    }

    private void SavePresetClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TtsTabViewModel vm) return;
        var name = new TextBox
        {
            Name = "PresetNameInput",
            Classes = { "field" },
            Tag = "プリセット名",
            Text = vm.PresetName.Value
        };
        var save = new Button { Name = "SavePresetButton", Content = "保存", Classes = { "accent" } };
        var flyout = new Flyout
        {
            Content = new StackPanel
            {
                Width = 240, Spacing = 8,
                Children = { new TextBlock { Text = "現在の設定をプリセットに保存" }, name, save }
            }
        };
        void Save()
        {
            vm.PresetName.Value = name.Text ?? "";
            vm.AddPreset();
            flyout.Hide();
        }
        save.Click += (_, _) => Save();
        // 本体はすべての入力欄で、Enter を受け取ると次の操作へフォーカスを移す。ここでは保存に使う。
        TextBoxAttachment.SetEnterDownBehavior(name, TextBoxAttachment.EnterBehaviorMode.None);
        name.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            Save();
            args.Handled = true;
        };
        flyout.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        FlyoutBase.SetAttachedFlyout(PresetMenuButton, flyout);
        FlyoutBase.ShowAttachedFlyout(PresetMenuButton);
    }

    private void RenamePresetClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TtsTabViewModel { SelectedPreset.Value: { } preset } vm) return;
        var flyout = new RenameFlyout { Text = preset.Name };
        flyout.Confirmed += (_, name) =>
        {
            vm.PresetName.Value = name ?? "";
            vm.RenamePreset();
        };
        flyout.ShowAt(PresetMenuButton);
    }

    private void ShowPresetDetails(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TtsTabViewModel vm)
            ShowDetails(PresetMenuButton, "保存値と現在値の差分", nameof(vm.PresetDetails) + ".Value");
    }

    private void ShowDetails(Control anchor, string title, string propertyPath)
    {
        var flyout = new Flyout
        {
            Content = new StackPanel
            {
                Width = 260, Spacing = 8,
                Children =
                {
                    new TextBlock { Text = title, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                    new ScrollViewer
                    {
                        MaxHeight = 320,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = new TextBlock
                        {
                            [!TextBlock.TextProperty] = new Binding(propertyPath) { Source = DataContext },
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap
                        }
                    }
                }
            }
        };
        FlyoutBase.SetAttachedFlyout(anchor, flyout);
        FlyoutBase.ShowAttachedFlyout(anchor);
    }
}
