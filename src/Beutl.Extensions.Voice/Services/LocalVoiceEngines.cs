using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Beutl.RuntimeComponents;
using Microsoft.Win32;

namespace Beutl.Extensions.Voice.Services;

// An engine with a VOICEVOX-compatible HTTP API at Url; AquesTalkPlayer, which speaks through its command line and has no URL;
// or Irodori-TTS or Chibi-TTS, which this extension speaks itself (see EngineComponent). Key is the stable name MCP tools use;
// DownloadUrl is where a missing application is obtained, or where the downloaded model is described.
public sealed record LocalVoiceEngine(
    string Name, string ApplicationName, string Url, bool IsAquesTalkPlayer = false,
    string Key = "", string DownloadUrl = "", bool IsIrodoriTts = false, bool IsChibiTts = false)
{
    // Whether it is an application that the user installs.
    public bool HasApplication => !IsIrodoriTts && !IsChibiTts;

    // What installs an engine that is not one.
    internal RuntimeComponentInstaller GetInstaller() =>
        (IsIrodoriTts ? IrodoriTtsComponentExtension.Installer : ChibiTtsComponentExtension.Installer)
        ?? throw new InvalidOperationException($"{Name}をインストールする拡張機能が読み込まれていません。");

    internal string Kind => IsAquesTalkPlayer ? "aquestalkplayer" : IsChibiTts ? "chibi-tts" : IsIrodoriTts ? "irodori-tts" : "http";
}

internal static class LocalVoiceEngines
{
    internal static readonly LocalVoiceEngine[] Known =
    [
        new("VOICEVOX ENGINE", "VOICEVOX", "http://127.0.0.1:50021/",
            Key: "voicevox", DownloadUrl: "https://voicevox.hiroshiba.jp/"),
        new("AivisSpeech Engine", "AivisSpeech", "http://127.0.0.1:10101/",
            Key: "aivisspeech", DownloadUrl: "https://aivis-project.com/"),
        new("SHAREVOX Engine", "SHAREVOX", "http://127.0.0.1:50025/",
            Key: "sharevox", DownloadUrl: "https://www.sharevox.app/"),
        new("AquesTalkPlayer", AquesTalkPlayerEngine.ApplicationName, "", IsAquesTalkPlayer: true,
            Key: "aquestalkplayer", DownloadUrl: "https://www.a-quest.com/products/aquestalkplayer.html"),
        new(IrodoriTtsEngine.Name, IrodoriTtsEngine.Name, "",
            Key: "irodori-tts", DownloadUrl: "https://huggingface.co/sakasegawa/Irodori-TTS-v5-Small-PDD-4step-GGUF", IsIrodoriTts: true),
        new(ChibiTtsEngine.Name, ChibiTtsEngine.Name, "",
            Key: "chibi-tts", DownloadUrl: "https://huggingface.co/simulacra-inc/chibi-tts", IsChibiTts: true)
    ];

    // AquesTalkPlayer has no Linux version.
    internal static LocalVoiceEngine[] Available => Known
        .Where(engine => !engine.IsAquesTalkPlayer || AquesTalkPlayerEngine.Host.IsSupported).ToArray();

    internal static string CurrentPlatform => OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "linux";

    internal static string? FindApplication(LocalVoiceEngine engine)
    {
        if (!engine.HasApplication) return null;
        if (engine.IsAquesTalkPlayer) return AquesTalkPlayerEngine.FindApplication();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string platform = CurrentPlatform;
        string[] roots = platform switch
        {
            "macos" => ["/Applications", Path.Combine(home, "Applications")],
            "windows" =>
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            ],
            _ => [Path.Combine(home, ".local", "bin"), Path.Combine(home, "Applications"), "/opt", "/usr/local/bin", "/usr/bin"]
        };
        return FindApplication(engine, roots, platform) ?? (OperatingSystem.IsWindows() ? FindWindowsInstallation(engine) : null);
    }

    internal static string? FindApplication(LocalVoiceEngine engine, IEnumerable<string> roots, string platform)
    {
        string name = engine.ApplicationName;
        string[] relativePaths = platform switch
        {
            "macos" => [name + ".app"],
            "windows" => [Path.Combine(name, name + ".exe")],
            _ => [name.ToLowerInvariant(), name + ".AppImage", Path.Combine(name, name.ToLowerInvariant()),
                Path.Combine(name.ToLowerInvariant(), name.ToLowerInvariant())]
        };
        return roots.Where(x => !string.IsNullOrWhiteSpace(x))
            .SelectMany(root => relativePaths.Select(path => Path.Combine(root, path)))
            .FirstOrDefault(path => platform == "macos"
                ? File.Exists(Path.Combine(path, "Contents", "Info.plist"))
                    && File.Exists(Path.Combine(path, "Contents", "MacOS", name))
                : File.Exists(path));
    }

    // MCP can receive a path without a folder picker, so it only launches the layouts the search recognizes: an app
    // bundle, the app's own executable, or a standalone engine's run executable beside engine_manifest.json.
    internal static bool IsSupportedApplication(LocalVoiceEngine engine, string path, string platform)
    {
        if (!engine.HasApplication) return false;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (engine.IsAquesTalkPlayer) return AquesTalkPlayerEngine.IsApplicationPath(path, platform);
        if (Directory.Exists(path))
            return platform == "macos" && path.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(path, "Contents", "Info.plist"))
                && File.Exists(Path.Combine(path, "Contents", "MacOS", engine.ApplicationName));
        if (!File.Exists(path)) return false;
        string name = Path.GetFileName(path);
        if (platform == "macos")
        {
            if (name.Equals("run", StringComparison.Ordinal)) return HasEngineManifest(path);
            if (!name.Equals(engine.ApplicationName, StringComparison.Ordinal)) return false;
            string? macos = Path.GetDirectoryName(path);
            string? contents = macos == null ? null : Path.GetDirectoryName(macos);
            string? bundle = contents == null ? null : Path.GetDirectoryName(contents);
            return macos != null && contents != null && bundle != null
                && Path.GetFileName(macos) == "MacOS" && Path.GetFileName(contents) == "Contents"
                && File.Exists(Path.Combine(contents, "Info.plist"))
                && Path.GetFileName(bundle).Equals(engine.ApplicationName + ".app", StringComparison.OrdinalIgnoreCase);
        }
        if (platform == "windows")
        {
            if (name.Equals("run.exe", StringComparison.OrdinalIgnoreCase)) return HasEngineManifest(path);
            return name.Equals(engine.ApplicationName + ".exe", StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(Path.Combine(Path.GetDirectoryName(path)!, "resources"));
        }
        return name.Equals(engine.ApplicationName, StringComparison.Ordinal)
            || name.Equals(engine.ApplicationName.ToLowerInvariant(), StringComparison.Ordinal)
            || name.Equals(engine.ApplicationName + ".AppImage", StringComparison.Ordinal)
            || (name.Equals("run", StringComparison.Ordinal) && HasEngineManifest(path));
    }

    private static bool HasEngineManifest(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (directory == null) return false;
        string manifest = Path.Combine(directory, "engine_manifest.json");
        if (!File.Exists(manifest)) return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("uuid", out var uuid)
                && uuid.ValueKind == JsonValueKind.String
                && Guid.TryParse(uuid.GetString(), out _)
                && root.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(name.GetString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    // What was chosen for an app: the app or its executable, or a folder that holds the app, as the folder of a standalone
    // engine holds its run executable. A macOS app is chosen as the folder it is. Null when the folder holds neither.
    internal static string? ResolveChosenApplication(LocalVoiceEngine engine, string path, string platform)
    {
        // The macOS folder picker gives a folder with a separator at the end.
        path = Path.TrimEndingDirectorySeparator(path);
        if (engine.IsAquesTalkPlayer)
        {
            if (!Directory.Exists(path) || path.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return path;
            // AquesTalkPlayer's Windows package is an extracted folder that holds AquesTalkPlayer.exe, often one
            // level below a folder named after the zip. Use its own lookup instead of the HTTP engines' run layout.
            string executable = Path.Combine(path, AquesTalkPlayerEngine.ApplicationName + ".exe");
            return File.Exists(executable) ? executable : AquesTalkPlayerEngine.FindApplication([path], platform);
        }
        if (!Directory.Exists(path) || path.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return path;
        string run = Path.Combine(path, platform == "windows" ? "run.exe" : "run");
        return FindApplication(engine, [path], platform) ?? (File.Exists(run) ? run : null);
    }

    [SupportedOSPlatform("windows")]
    private static string? FindWindowsInstallation(LocalVoiceEngine engine)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall == null) continue;
                foreach (string key in uninstall.GetSubKeyNames())
                {
                    using var item = uninstall.OpenSubKey(key);
                    if (item?.GetValue("DisplayName") is not string name
                        || !(name.Equals(engine.ApplicationName, StringComparison.OrdinalIgnoreCase)
                            || name.StartsWith(engine.ApplicationName + " ", StringComparison.OrdinalIgnoreCase))
                        || item.GetValue("InstallLocation") is not string directory) continue;
                    string path = Path.Combine(directory, engine.ApplicationName + ".exe");
                    if (File.Exists(path)) return path;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return null;
    }

    internal static ProcessStartInfo CreateStartInfo(string applicationPath, bool macOS)
    {
        string path = Path.GetFullPath(applicationPath);
        if (macOS && path.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            var start = new ProcessStartInfo("/usr/bin/open");
            start.ArgumentList.Add("-a");
            start.ArgumentList.Add(path);
            return start;
        }
        return new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false };
    }

    internal static void StartApplication(string path) => Process.Start(CreateStartInfo(path, OperatingSystem.IsMacOS()))?.Dispose();
}
