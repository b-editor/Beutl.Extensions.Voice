using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Controls.Styling.Themes;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media.Decoding;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using FluentAvalonia.Styling;
using Microsoft.Extensions.Logging.Abstractions;
using Reactive.Bindings;

[assembly: AvaloniaTestApplication(typeof(Beutl.Extensions.Voice.Tests.TestApp))]
// ReactiveProperty keeps a UI scheduler; keep the dispatcher alive across test cases.
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace Beutl.Extensions.Voice.Tests;

public class TestApp : Application
{
    // The desktop host owns the engine's fonts and hands them to its renderers; scene renders here use these.
    internal static Beutl.Media.FontManager EngineFonts { get; } = new(new Beutl.Configuration.FontConfig());

    // The desktop host owns the decoder registry and its editors serve it; speech is measured and rendered with this one.
    internal static DecoderRegistry Decoders { get; } = CreateDecoders();

    // The desktop host hands both to its renderers and template library as one bundle.
    internal static SceneRenderServices RenderServices { get; } = new(EngineFonts, Decoders);

    private static DecoderRegistry CreateDecoders()
    {
        var decoders = new DecoderRegistry(new Beutl.Configuration.ExtensionConfig());
        decoders.Register(new WaveDecoderInfo());
        return decoders;
    }

    public override void Initialize()
    {
        // The desktop host registers bundled engine fonts and fallbacks during startup.
        // Reproduce the Japanese fallback when rendering captions in this headless host.
        // The Beutl.Controls package no longer embeds the UI fonts, so this subset holds the glyphs the caption test draws;
        // see TestData/NotoSansJP.LICENSE.
        using (var font = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "NotoSansJP-Regular.subset.ttf")))
            EngineFonts.AddFont(font);
        typeof(Beutl.Media.FontManager).GetMethod("SetFallbackFonts",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(EngineFonts, [new[] { new Beutl.Media.FontFamily("Noto Sans JP") }, null]);
        // Beutl's default theme, in place of FluentAvalonia's dark colors.
        Resources.ThemeDictionaries[ThemeVariant.Dark] = new ResourceDictionary
        {
            MergedDictionaries = { new ResourceInclude(new Uri("avares://Beutl.Controls/")) { Source = BeutlDarkBorderTheme.ResourceUri } }
        };
        Styles.Add(new FluentAvaloniaTheme { CustomAccentColor = BeutlDarkBorderTheme.AccentColor });
        Styles.Add(new StyleInclude(new Uri("avares://Beutl.Controls/"))
        {
            Source = new Uri("avares://Beutl.Controls/Styles.axaml")
        });
        // As in Beutl's App.axaml: Enter in a text box moves the focus on.
        Styles.Add(new Style(x => x.OfType<TextBox>())
        {
            Setters = { new Setter(TextBoxAttachment.EnterDownBehaviorProperty, TextBoxAttachment.EnterBehaviorMode.Auto) }
        });
    }
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

internal static class TestTemplates
{
    // A template as the library loads it from its file, with paths relative to the file as a packaged template has them.
    public static ObjectTemplateItem Save(string directory, ICoreSerializable source, string name)
    {
        var item = ObjectTemplateItem.CreateFromInstance(source, name);
        string path = Path.Combine(directory, name + ".json");
        var json = ObjectTemplateItem.ToJson(item);
        json[nameof(ObjectTemplateItem.Json)] = CoreSerializer.SerializeToJsonObject(source,
            new CoreSerializerOptions { BaseUri = new Uri(path) });
        File.WriteAllText(path, json.ToJsonString());
        return ObjectTemplateItem.FromJson(JsonNode.Parse(File.ReadAllText(path))!, name, path, NullLogger.Instance)!;
    }
}

internal sealed class TestEditor : IEditorContext, IEditorClock, IEditorSelection
{
    private bool _disposed;
    private IElementStructureService? _structure;
    private IElementDuplicateService? _duplicate;

    public TestEditor(string scenePath)
    {
        Scene.Uri = new Uri(scenePath);
        History = new HistoryManager(Sequence);
    }

    public Scene Scene { get; } = new();
    public OperationSequenceGenerator Sequence { get; } = new();
    public HistoryManager History { get; }
    public CoreObject Object => Scene;
    public EditorExtension Extension => null!;
    public IReactiveProperty<bool> IsEnabled { get; } = new ReactiveProperty<bool>(true);
    public ReactiveProperty<MediaTime> Time { get; } = new(MediaTime.Zero);
    public IReadOnlyReactiveProperty<MediaTime> CurrentTime => Time;
    public IReadOnlyReactiveProperty<MediaTime> MaximumTime => Time;
    public ReactiveProperty<CoreObject?> Selection { get; } = new();
    public IReadOnlyReactiveProperty<CoreObject?> SelectedObject => Selection;
    public IReadOnlyReactiveProperty<int?> SelectedLayerNumber { get; } = new ReactiveProperty<int?>();
    public ICoreList<Element> SelectedElements { get; } = new CoreList<Element>();
    public void Select(CoreObject? obj, bool notifyIfSelected = false) => Selection.Value = obj;
    public void Seek(MediaTime time) => Time.Value = time;
    // The tool tabs open in this editor.
    public List<IToolContext> ToolTabs { get; } = [];
    // The settings and template library the desktop host's editors give their tool tabs.
    public Beutl.Configuration.GlobalConfiguration Configuration { get; } = new();
    public ObjectTemplateService? Templates { get; set; }
    public T? FindToolTab<T>(Func<T, bool> condition) where T : IToolContext => ToolTabs.OfType<T>().FirstOrDefault(condition);
    public T? FindToolTab<T>() where T : IToolContext => ToolTabs.OfType<T>().FirstOrDefault();
    public bool OpenToolTab(IToolContext item) => false;
    public void CloseToolTab(IToolContext item) { }
    public object? GetService(Type type) => _disposed ? null : type == typeof(Scene) ? Scene : type == typeof(HistoryManager) ? History
        : type == typeof(IEditorClock) || type == typeof(IEditorSelection) ? this
        : type == typeof(Beutl.Configuration.GlobalConfiguration) ? Configuration : type == typeof(ObjectTemplateService) ? Templates
        : type == typeof(DecoderRegistry) ? TestApp.Decoders
        : type == typeof(IElementStructureService) ? _structure ??= EditService<IElementStructureService>(
            "ElementStructureService", History, Configuration.EditorConfig, TestApp.Decoders)
        : type == typeof(IElementDuplicateService) ? _duplicate ??= EditService<IElementDuplicateService>(
            "ElementDuplicateService", History, Configuration.EditorConfig)
        : null;
    // The desktop host's editors serve their split and duplicate commands from Beutl.Editor, which keeps the
    // implementations internal; the test editor creates the same ones so the tests edit as the timeline does.
    private static T EditService<T>(string name, params object[] args) where T : class => (T)Activator.CreateInstance(
        typeof(T).Assembly.GetType($"Beutl.Editor.Services.{name}", throwOnError: true)!, args)!;
    public void Dispose()
    {
        _disposed = true;
        History.Dispose();
    }
}
