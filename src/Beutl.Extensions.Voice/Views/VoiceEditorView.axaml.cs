using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Extensions.Voice.ViewModels;

namespace Beutl.Extensions.Voice.Views;

public partial class VoiceEditorView : UserControl
{
    // An engine that takes the pitch of each mora edits it with the accents; AquesTalkPlayer takes the accents alone,
    // analyzed by VOICEVOX.
    public static readonly IValueConverter AccentHeader = Choose("アクセント / ピッチ", "アクセント");
    public static readonly IValueConverter AccentPanelTip =
        Choose("ドラッグでピッチを調整、バーをクリックでアクセント位置を変更", "バーをクリックでアクセント位置を変更");
    public static readonly IValueConverter AccentHint =
        Choose("解析すると、発音ごとのアクセントとピッチを編集できます。", "解析すると、アクセントの位置を編集できます。");

    private static IValueConverter Choose(string whenTrue, string whenFalse) =>
        new FuncValueConverter<bool, string>(value => value ? whenTrue : whenFalse);

    public VoiceEditorView()
    {
        InitializeComponent();
        // One history entry per slider gesture, including keyboard adjustments, and per visit to a text box.
        AddHandler(PointerReleasedEvent, (_, _) => (DataContext as VoiceEditorViewModel)?.ConfirmEdit(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Source is not TextBox) (DataContext as VoiceEditorViewModel)?.ConfirmEdit(); },
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(LostFocusEvent, (_, e) => { if (e.Source is TextBox) (DataContext as VoiceEditorViewModel)?.ConfirmEdit(); },
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnAccentPhrasesChanged(object? sender, EventArgs e) =>
        (DataContext as VoiceEditorViewModel)?.OnAccentPhrasesUpdated();

    private async void OnAccentChanged(object? sender, AccentChangedEventArgs e)
    {
        if (DataContext is VoiceEditorViewModel model) await model.ChangeAccent(e.PhraseIndex, e.Accent);
    }

    private void AddConnectionClick(object? sender, RoutedEventArgs e) => ShowConnectionEditor(edit: false);
    private void FindLocalEnginesClick(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<TtsTabView>() is { } tab) tab.ShowSettings();
        else LocalEngineSetupView.ShowIn(LocalEngineSetupHost, DataContext as VoiceEditorViewModel);
    }
    private void EditConnectionClick(object? sender, RoutedEventArgs e) => ShowConnectionEditor(edit: true);
    private async void InstallCoreClick(object? sender, RoutedEventArgs e) => await VoiceVoxInstallDialog.ShowFor(this);

    private async void AddReferenceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not VoiceEditorViewModel model || TopLevel.GetTopLevel(this) is not { } topLevel) return;
        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "参照音声を選択", AllowMultiple = false,
                FileTypeFilter = [new("音声・動画") { Patterns = ["*.wav", "*.mp3", "*.m4a", "*.aac", "*.flac", "*.ogg", "*.opus", "*.mp4", "*.mov"] },
                    FilePickerFileTypes.All]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await model.AddReference(path);
        }
        catch (Exception ex) { model.Message.Value = $"参照音声を追加できませんでした: {ex.Message}"; }
    }

    private async void DeleteReferenceClick(object? sender, RoutedEventArgs e)
    {
        DeleteReferenceButton.Flyout?.Hide();
        if (DataContext is VoiceEditorViewModel model) await model.DeleteReference();
    }

    private void ShowConnectionEditor(bool edit)
    {
        if (DataContext is not VoiceEditorViewModel model) return;
        var connection = edit ? model.SelectedEngine.Value : null;
        if (connection is { IsHttp: false }) return;
        bool restoreMissing = connection != null && model.IsMissingConnection(connection.Id);
        var name = new TextBox { Name = "ConnectionNameInput", Text = connection?.Name, Classes = { "field" }, Tag = "表示名", PlaceholderText = "省略可" };
        var url = new TextBox { Name = "ConnectionUrlInput", Text = connection?.Url, Classes = { "field" }, Tag = "URL", PlaceholderText = "http://127.0.0.1:50021" };
        var apiKey = new TextBox { Name = "ConnectionApiKeyInput", Text = connection?.ApiKey, PasswordChar = '●', Classes = { "field" }, Tag = "APIキー", PlaceholderText = "なし" };
        ToolTip.SetTip(apiKey, "Irodori-TTS-Serverに設定した場合に入力します");
        var save = new Button { Name = "SaveConnectionButton", Content = "接続して保存", Classes = { "accent" } };
        model.ConnectionMessage.Value = "";
        var status = new TextBlock
        {
            [!TextBlock.TextProperty] = new Binding("ConnectionMessage.Value") { Source = model },
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12
        };
        var flyout = new Flyout
        {
            Content = new StackPanel
            {
                Width = 260, Spacing = 8,
                Children = { new TextBlock { Text = "VOICEVOX互換エンジン・Irodori-TTS-Serverの接続先", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    name, url, apiKey, save, status }
            }
        };
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            bool saved = await model.SaveConnection(name.Text ?? "", url.Text ?? "", connection?.Id, restoreMissing, apiKey.Text ?? "");
            save.IsEnabled = true;
            if (saved) flyout.Hide();
        };
        flyout.Opened += (_, _) => url.Focus();
        FlyoutBase.SetAttachedFlyout(EngineMenuButton, flyout);
        FlyoutBase.ShowAttachedFlyout(EngineMenuButton);
    }
}
