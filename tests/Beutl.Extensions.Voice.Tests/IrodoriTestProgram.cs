using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Beutl.Extensions.Voice.Services;
using Beutl.RuntimeComponents;

namespace Beutl.Extensions.Voice.Tests;

// A script in place of speech.cpp's program that speaks its worker protocol, and downloads for it and a model. Files beside the
// script change what it does.
internal sealed class IrodoriTestProgram : IDisposable
{
    public const string ModelName = "irodori.gguf";
    private const string Archive = "speech.zip", BrokenArchive = "broken.zip";
    private const string Script = """
        #!/bin/sh
        cd "$(dirname "$0")"
        echo "$*" >> arguments
        case "$*" in *"--device cpu"*) cpu=1 ;; esac
        if [ -f broken-gpu ] && [ -z "$cpu" ]; then echo "ggml_vulkan: no memory on the device" >&2; exit 1; fi
        if [ -f broken ]; then echo '{"type":"fatal","error":{"code":"model_file","option":null,"message":"the model is broken"}}'; exit 1; fi
        echo '{"type":"ready","protocol":4,"version":"0.20.1","defaults":{},"model":{"name":"Irodori-TTS","sample_rate":48000,"voices":["none"]}}'
        while IFS= read -r line; do
          printf '%s\n' "$line" >> requests
          id=$(printf '%s' "$line" | sed 's/.*"id":"\([0-9]*\)".*/\1/')
          case "$line" in
            *'"type":"add_voice"'*) echo "{\"type\":\"end\",\"id\":\"$id\"}" ;;
            *'"type":"synthesize"'*)
              if [ -f dies ] && [ -z "$cpu" ]; then echo "ggml_vulkan: device lost" >&2; exit 134; fi
              if [ -f refusal ]; then printf '{"type":"error","id":"%s","error":%s}\n' "$id" "$(cat refusal)"; continue; fi
              echo "{\"type\":\"progress\",\"id\":\"$id\",\"done\":0.5}"
              if [ -f slow ]; then
                IFS= read -r line
                printf '%s\n' "$line" >> requests
                echo "{\"type\":\"cancelled\",\"id\":\"$id\"}"
                continue
              fi
              printf '{"type":"chunk","id":"%s","seq":0,"pcm":"%s"}\n' "$id" "$(cat sound1)"
              printf '{"type":"chunk","id":"%s","seq":1,"pcm":"%s"}\n' "$id" "$(cat sound2)"
              echo "{\"type\":\"end\",\"id\":\"$id\",\"seed\":0,\"samples\":50400,\"stop\":\"complete\"}" ;;
          esac
        done

        """;

    private readonly ComponentHost _host;

    public IrodoriTestProgram(bool isSupported = true, int stallSeconds = 30)
    {
        var model = new byte[1 << 20];
        new Random(2).NextBytes(model);
        Server = new(new() { [Archive] = CreateArchive(), [BrokenArchive] = CreateArchive("broken"), [ModelName] = model });
        IrodoriTtsEngine.Reset();
        _host = new(new IrodoriTtsComponentExtension
        {
            Component = new()
            {
                FindProgram = () => isSupported ? Server.File(IsBroken ? BrokenArchive : Archive) : null, Model = Server.File(ModelName),
                StallTimeout = TimeSpan.FromSeconds(stallSeconds), RetryDelay = TimeSpan.FromMilliseconds(10)
            }
        });
    }

    public DownloadServer Server { get; }
    // Whether the program that is downloaded from here on does not run.
    public bool IsBroken { get; set; }
    public static RuntimeComponentInstaller Installer => IrodoriTtsComponentExtension.Installer!;
    private static string ProgramDirectory => Path.GetDirectoryName(IrodoriTtsEngine.ProgramIn(IrodoriTtsEngine.InstallPath))!;
    // The command line of each start.
    public string[] Starts => Lines("arguments");
    public JsonNode[] Requests => Lines("requests").Select(line => JsonNode.Parse(line)!).ToArray();

    private string[] Lines(string name) => File.Exists(Path.Combine(ProgramDirectory, name)) ? File.ReadAllLines(Path.Combine(ProgramDirectory, name)) : [];
    public void Set(string name, string content = "") => File.WriteAllText(Path.Combine(ProgramDirectory, name), content);
    public void Clear(string name) => File.Delete(Path.Combine(ProgramDirectory, name));

    // Installing tries it, which the requests here leave out.
    public async Task Install()
    {
        var result = await Installer.InstallAsync(reinstall: false, CancellationToken.None);
        Assert.That(result.IsInstalled, Is.True, result.Failure?.Message);
        Clear("requests");
    }

    // The sound of the server's test, in two parts and without its WAVE header. Nothing says that the script can be run.
    private static byte[] CreateArchive(params string[] others)
    {
        byte[] sound = IrodoriTtsServerTests.IrodoriServer.Wave()[44..];
        int half = sound.Length / 4 * 2;
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            foreach (var (name, content) in new[]
                     {
                         ("speech", Script), ("sound1", Convert.ToBase64String(sound.AsSpan(0, half))), ("sound2", Convert.ToBase64String(sound.AsSpan(half)))
                     }.Concat(others.Select(other => (other, ""))))
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        return stream.ToArray();
    }

    public void Dispose()
    {
        _host.Dispose();
        IrodoriTtsEngine.Reset();
        IrodoriTtsEngine.IdleTime = TimeSpan.FromMinutes(5);
        Server.Dispose();
    }
}
