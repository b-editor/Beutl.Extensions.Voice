using System.Text.Json;
using Beutl.Extensibility;
using Beutl.Extensions.Voice.Models;

namespace Beutl.Extensions.Voice.Services;

public static class VoiceEngineStore
{
    private static readonly object s_lock = new();
    private static readonly JsonSerializerOptions s_options = new() { WriteIndented = true };
    public static string GlobalPath => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "voice", "engines.json");
    // API keys by connection, in a file that only the user can read, so that the list itself holds no secret.
    internal static string KeysPath => Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "voice", "engine-keys.json");
    public static event Action? Changed;

    public static VoiceEngineConnection[] Load()
    {
        lock (s_lock)
        {
            if (!File.Exists(GlobalPath)) return [];
            using var stream = Open(GlobalPath);
            var connections = JsonSerializer.Deserialize<VoiceEngineConnection[]>(stream)
                ?? throw new JsonException("接続先を読み込めませんでした。");
            var keys = LoadKeys();
            return [.. connections.Select(connection => connection with
            {
                // What these engines can do is up to this extension, not the version that registered them.
                Capabilities = BuiltInCapabilities(connection) ?? connection.Capabilities,
                ApiKey = keys.GetValueOrDefault(connection.Id, "")
            })];
        }
    }

    // An atomic replacement by another process must not invalidate an open reader.
    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static Dictionary<string, string> LoadKeys()
    {
        if (!File.Exists(KeysPath)) return [];
        try
        {
            using var stream = Open(KeysPath);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
        }
        // The server then asks for the key, which the user can enter again.
        catch (Exception ex) when (ex is JsonException or FileNotFoundException) { return []; }
    }

    private static void SaveKeys(List<VoiceEngineConnection> connections)
    {
        var keys = new Dictionary<string, string>();
        foreach (var connection in connections)
            if (connection.ApiKey.Length > 0) keys[connection.Id] = connection.ApiKey;
        if (keys.Count == 0)
        {
            File.Delete(KeysPath);
            return;
        }
        string temporary = KeysPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temporary, options)) JsonSerializer.Serialize(stream, keys);
            File.Move(temporary, KeysPath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    // Null for a VOICEVOX-compatible engine, which tells its capabilities itself.
    private static VoiceEngineCapabilities? BuiltInCapabilities(VoiceEngineConnection connection) =>
        connection.IsAquesTalkPlayer ? AquesTalkPlayerEngine.Capabilities
        : connection.IsChibiTts ? ChibiTtsEngine.Capabilities
        : connection.IsIrodoriTts ? IrodoriTtsEngine.Capabilities : null;

    public static void Save(VoiceEngineConnection connection, bool allowCreate = true, string? expectedUrl = null) => Change(connections =>
    {
        if (connection.IsCore) throw new InvalidOperationException("内蔵エンジンの接続先は変更できません。");
        int index = FindConnection(connections, connection.Id, expectedUrl);
        if (index < 0)
        {
            if (!allowCreate) throw new InvalidOperationException("接続先が削除されています。");
            connections.Add(connection);
        }
        else connections[index] = connection;
    });

    internal static void UpdateMetadata(VoiceEngineConnection connection) => Change(connections =>
    {
        int index = FindConnection(connections, connection.Id, connection.Url);
        if (index < 0) throw new InvalidOperationException("接続先が削除されています。");
        var current = connections[index];
        connections[index] = current with
        {
            EngineUuid = connection.EngineUuid, Version = connection.Version, IsIrodoriTts = connection.IsIrodoriTts,
            Capabilities = connection.Capabilities, Voices = connection.Voices
        };
    });

    public static void Delete(string id) => Change(connections => connections.RemoveAll(x => x.Id == id));

    internal static VoiceEngineConnection? FindByUrl(IEnumerable<VoiceEngineConnection> connections, string url)
    {
        // Prefer an exact match if both spellings were already registered separately.
        string key = LoopbackKey(url);
        return connections.FirstOrDefault(x => x.Url == url)
            ?? connections.FirstOrDefault(x => LoopbackKey(x.Url) == key);

        static string LoopbackKey(string address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host == "localhost"
                ? new UriBuilder(uri) { Host = "127.0.0.1" }.Uri.AbsoluteUri : address;
    }

    internal static VoiceEngineConnection RegisterDiscovered(VoiceEngineConnection connection, bool allowCreate)
    {
        Change(connections =>
        {
            int index = FindConnection(connections, connection.Id, connection.Url);
            if (index < 0 && FindByUrl(connections, connection.Url) is { } existing)
                index = connections.IndexOf(existing);
            if (index < 0)
            {
                if (!allowCreate) throw new InvalidOperationException("接続先が削除されています。");
                connections.Add(connection);
            }
            else
            {
                connection = connection with
                {
                    Id = connections[index].Id, Name = connections[index].Name, Url = connections[index].Url
                };
                connections[index] = connection;
            }
        });
        return connection;
    }

    private static int FindConnection(List<VoiceEngineConnection> connections, string id, string? expectedUrl)
    {
        int index = connections.FindIndex(x => x.Id == id);
        if (index >= 0 && expectedUrl != null && connections[index].Url != expectedUrl)
            throw new InvalidOperationException("接続先が変更されています。もう一度操作してください。");
        return index;
    }

    private static void Change(Action<List<VoiceEngineConnection>> change)
    {
        lock (s_lock)
        {
            // Include other Beutl processes even when launched in separate login/shell sessions.
            using var mutex = new Mutex(false, "Beutl.Extensions.Voice.Engines",
                new NamedWaitHandleOptions { CurrentSessionOnly = false });
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
                    throw new IOException("別のBeutlが接続先を保存しています。少し待ってからもう一度操作してください。");
            }
            catch (AbandonedMutexException)
            {
                // Ownership is acquired; an interrupted writer leaves the atomically replaced JSON intact.
            }
            try
            {
                var connections = Load().ToList();
                change(connections);
                Directory.CreateDirectory(Path.GetDirectoryName(GlobalPath)!);
                string temporary = GlobalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, JsonSerializer.Serialize(connections, s_options));
                    File.Move(temporary, GlobalPath, overwrite: true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                SaveKeys(connections);
            }
            finally { mutex.ReleaseMutex(); }
        }
        Changed?.Invoke();
    }
}
