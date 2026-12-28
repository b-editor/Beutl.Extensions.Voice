using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.ViewModels;

namespace Beutl.Extensions.Voice.Views;

public partial class TtsControllerView : UserControl
{
    public TtsControllerView()
    {
        InitializeComponent();
    }

    // 要素のプロパティパネルがフィールドを並べる場所。どこに表示されたかを、本体は拡張機能に伝えない。
    private const string FieldsPanelTypeName = "Beutl.Editor.Components.PropertyEditors.Views.PropertyFieldsPanel";

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!this.GetVisualAncestors().Any(x => x.GetType().FullName == FieldsPanelTypeName)) return;

        // 中身はタブと同じ 8 px の余白を持つので、その分だけ広げて、周りのフィールドと両端をそろえる。
        Margin = new Thickness(-8, 0);
        Inner.Margin = new Thickness(8, 0);
        // 本体は、リンクを表示するための行で本文のエディターを包んで渡す。
        if ((Inner.Content as Control)?.GetSelfAndLogicalDescendants().OfType<PropertyEditor>().FirstOrDefault() is { } text)
            text.EditorStyle = PropertyEditorStyle.Field;
    }

    private void RefreshChoices(object? sender, EventArgs e)
    {
        if (DataContext is TtsControllerViewModel model) model.RefreshLipSyncChoices();
    }
}
