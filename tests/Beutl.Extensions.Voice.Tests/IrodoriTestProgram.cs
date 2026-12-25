using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Beutl.Extensions.Voice.Services;

namespace Beutl.Extensions.Voice.Tests;

// A script in place of speech.cpp's program that speaks its worker protocol, and downloads for it and a model. Files beside the
// script change what it does.
internal sealed class IrodoriTestProgram : IDisposable
{
    private const string Archive = "speech-0.20.1-test.zip", ModelName = "irodori.gguf";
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

    private readonly EngineFile? _program = IrodoriTtsEngine.Program;
    private readonly EngineFile _model = IrodoriTtsEngine.Model;

    public IrodoriTestProgram()
    {
        var model = new byte[1 << 20];
        new Random(2).NextBytes(model);
        Server = new(new() { [Archive] = CreateArchive(), [ModelName] = model });
        IrodoriTtsEngine.Reset();
        IrodoriTtsEngine.Program = Server.File(Archive);
        IrodoriTtsEngine.Model = Server.File(ModelName);
    }

    public DownloadServer Server { get; }
    public string ProgramDirectory => Path.Combine(IrodoriTtsEngine.ModelDirectory, "speech-0.20.1-test");
    // The command line of each start.
    public string[] Starts => Lines("arguments");
    public JsonNode[] Requests => Lines("requests").Select(line => JsonNode.Parse(line)!).ToArray();

    private string[] Lines(string name) => File.Exists(Path.Combine(ProgramDirectory, name)) ? File.ReadAllLines(Path.Combine(ProgramDirectory, name)) : [];
    public void Set(string name, string content = "") => File.WriteAllText(Path.Combine(ProgramDirectory, name), content);
    public void Clear(string name) => File.Delete(Path.Combine(ProgramDirectory, name));

    // Installing tries it, which the requests here leave out.
    public async Task Install()
    {
        await DownloadedEngine.IrodoriTts.InstallAsync();
        Clear("requests");
    }

    // The sound of the server's test, in two parts and without its WAVE header. Nothing says that the script can be run.
    private static byte[] CreateArchive()
    {
        byte[] sound = IrodoriTtsServerTests.IrodoriServer.Wave()[44..];
        int half = sound.Length / 4 * 2;
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            foreach (var (name, content) in new[]
                     {
                         ("speech", Script), ("sound1", Convert.ToBase64String(sound.AsSpan(0, half))), ("sound2", Convert.ToBase64String(sound.AsSpan(half)))
                     })
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        return stream.ToArray();
    }

    public void Dispose()
    {
        DownloadedEngine.IrodoriTts.Cancel();
        SpinWait.SpinUntil(() => !DownloadedEngine.IrodoriTts.IsDownloading, 5000);
        IrodoriTtsEngine.Reset();
        IrodoriTtsEngine.IdleTime = TimeSpan.FromMinutes(5);
        IrodoriTtsEngine.Program = _program;
        IrodoriTtsEngine.Model = _model;
        Server.Dispose();
    }
}
