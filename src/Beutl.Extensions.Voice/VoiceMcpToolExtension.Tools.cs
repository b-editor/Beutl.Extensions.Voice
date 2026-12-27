using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Extensibility;

namespace Beutl.Extensions.Voice;

public sealed partial class VoiceMcpToolExtension
{
    private const string VoiceSchema = """
        {"type":"object","description":"Voice selection and optional tuning. AquesTalkPlayer applies prePhonemeLength, postPhonemeLength and aquesTalkPlayerVoice instead of the other scales. Irodori-TTS applies speedScale, prePhonemeLength, postPhonemeLength and irodori.","properties":{
          "engineId":{"type":"string","default":"voicevox-core"},
          "speakerUuid":{"type":"string","minLength":1},
          "styleId":{"type":"integer"},
          "speedScale":{"type":"number","exclusiveMinimum":0,"default":1},
          "pitchScale":{"type":"number","default":0},
          "intonationScale":{"type":"number","minimum":0,"default":1},
          "volumeScale":{"type":"number","minimum":0,"default":1},
          "prePhonemeLength":{"type":"number","minimum":0,"default":0.1},
          "postPhonemeLength":{"type":"number","minimum":0,"default":0.1},
          "tempoDynamicsScale":{"type":"number","minimum":0,"description":"AivisSpeech tempo dynamics."},
          "analyzeWithVoiceVox":{"type":"boolean","default":false,"description":"AquesTalkPlayer only: speak VOICEVOX Core's analysis of the text (the edited analysis passed to voice_generate or voice_regenerate, or one made when none is) instead of the app's own reading."},
          "irodori":{"type":"object","description":"Irodori-TTS only. Tags in the text direct the delivery locally: free-form ones in English such as [cheerful] or [soft breathy giggle], and <whisper>, <emphasis>, <soft>, <fast>, <slow>, <stress> and <forceful> with closing tags. Tags are not read aloud and are left out of subtitles.","properties":{
            "styleCaption":{"type":"string","description":"How the whole text is spoken, in Japanese or English."},
            "voiceCaption":{"type":"string","description":"Who speaks, in Japanese or English. Used only by voices whose acceptsVoiceCaption is true."},
            "seed":{"type":"integer","minimum":0,"maximum":2147483647,"default":0,"description":"The same seed repeats the same speech; another seed gives another take."}
          },"additionalProperties":false},
          "aquesTalkPlayerVoice":{"type":"object","description":"AquesTalkPlayer values in the app's units, spoken through a temporary preset. Omit to speak the preset as the app has it; voice_list_voices returns each preset's values to start from.","properties":{
            "engine":{"type":"string","enum":["AquesTalk1","AquesTalk2","AquesTalk10"]},
            "voice":{"type":"string","pattern":"^[A-Za-z0-9_-]{1,32}$","description":"Voice type of the engine, such as f1 or F1E."},
            "flatReading":{"type":"boolean"},
            "speed":{"type":"integer","minimum":50,"maximum":300},"volume":{"type":"integer","minimum":0,"maximum":300},
            "height":{"type":"integer","minimum":20,"maximum":200,"description":"AquesTalk10 only."},
            "accent":{"type":"integer","minimum":0,"maximum":200,"description":"AquesTalk10 only."},
            "quality":{"type":"integer","minimum":0,"maximum":200,"description":"AquesTalk10 only."},
            "frequencyScale":{"type":"integer","minimum":50,"maximum":200,"description":"Pitch by sample rate; also changes the speed."}
          },"required":["engine","voice"],"additionalProperties":false}
        },"required":["speakerUuid","styleId"],"additionalProperties":false}
        """;

    private static IReadOnlyList<McpToolDefinition> CreateTools() => Array.AsReadOnly(CreateDeclaredTools().Select(WithListedNames).ToArray());

    // The declared names stay as the handler dispatches them; only the texts an agent reads name tools as they are listed.
    private static McpToolDefinition WithListedNames(McpToolDefinition tool) =>
        new(tool.Name, Listed(tool.Description), JsonDocument.Parse(Listed(tool.InputSchema.GetRawText())).RootElement)
        {
            Title = tool.Title,
            ReadOnlyHint = tool.ReadOnlyHint, DestructiveHint = tool.DestructiveHint,
            IdempotentHint = tool.IdempotentHint, OpenWorldHint = tool.OpenWorldHint
        };

    private static McpToolDefinition[] CreateDeclaredTools() =>
    [
        new("voice_list_engines", "Lists VOICEVOX Core and the registered engines (HTTP engines, AquesTalkPlayer, Irodori-TTS and Chibi-TTS) without connecting to them. Also reports VOICEVOX Core installation progress in coreInstall.")
        {
            ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false
        },
        new("voice_discover_engines", "Finds installed VOICEVOX, AivisSpeech, SHAREVOX and AquesTalkPlayer applications and reports whether they are running and registered, their application paths, download URLs and VOICEVOX Core installation state. It changes nothing itself. When an app is missing, downloadUrl is its official download page; an agent may obtain and install the app with its own tools, then call voice_setup_engine with applicationPath. Also reports Irodori-TTS and Chibi-TTS, which need no application: voice_setup_engine has Beutl install them (downloadMegabytes), and downloadProgress tells how far a download is. In state cancelled the user stopped the installation, so ask before starting it again.")
        {
            ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_list_voices", "Lists live speakers, speech styles and capabilities. AquesTalkPlayer lists each of its presets as a speaker with styleId 0 and the preset's aquesTalkPlayerVoice. Irodori-TTS lists the user's reference recordings and a voice without one. Does not install or start engines.", Input("""
            {"engineId":{"type":"string","default":"voicevox-core","description":"ID from voice_list_engines."}}
            """, []))
        {
            ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_list_presets", "Lists preset IDs, voice settings and lip sync/subtitle availability.")
        {
            ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false
        },
        new("voice_generate", "Synthesizes speech and adds a new element to the scene selected at call start. Save the project or scene first. Supply exactly one of presetId or voice. Presets apply lip sync and subtitles. Optional analysis is an edited result from voice_analyze. Adds the preset's character when createNewCharacter is true and the scene shows the same PSD; otherwise the nearest existing one is used. Avoids locked/occupied layers and supports Undo/Redo. Returns actual placement and IDs.", Input("""
            {"text":{"type":"string","minLength":1},
             "presetId":{"type":"string","format":"uuid"},
             "startSeconds":{"type":"number","minimum":0,"description":"Defaults to the playhead at call start."},
             "layer":{"type":"integer","minimum":0,"default":1,"description":"Preferred layer; actual placement is returned."},
             "createNewCharacter":{"type":"boolean","default":false,"description":"Add the preset's PSD character even when the scene already shows the same PSD. false reuses the nearest existing character or adds one when none exists."}}
            """, ["text"], voice: true, analysis: true))
        {
            ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = false, OpenWorldHint = true
        },
        new("voice_regenerate", "Regenerates an existing speech element by elementId, updating the speech element's name and length plus the text, names and lengths of linked subtitles. Preserves placement, trim and effects. Omit text and voice selection to use its pending settings. Optional presetId or voice replaces the voice; optional analysis supplies edited accents. Updates the speech and subtitles atomically with Undo/Redo.", Input("""
            {"elementId":{"type":"string","format":"uuid"},
             "text":{"type":"string","minLength":1},
             "presetId":{"type":"string","format":"uuid"}}
            """, ["elementId"], voice: true, analysis: true))
        {
            ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = false, OpenWorldHint = true
        },
        new("voice_generate_script", "Generates a whole script using speaker-to-preset assignments in the scene selected at call start. Save first. Uses actual WAV durations, applies preset characters/subtitles, and places the batch as one Undo operation. Failure or cancellation removes the entire batch and its generated files.", Input("""
            {"script":{"type":"string","minLength":1},
             "speakerPresets":{"type":"object","additionalProperties":{"type":"string","format":"uuid"},"description":"Speaker name to preset ID. Use the empty-string key for lines without speaker names."},
             "hasSpeakerNames":{"type":"boolean","default":true},
             "startSeconds":{"type":"number","minimum":0,"description":"Defaults to the playhead at call start."},
             "gapSeconds":{"type":"number","minimum":0,"default":0.2},
             "firstLayer":{"type":"integer","minimum":0,"default":1},
             "separateLayers":{"type":"boolean","default":false}}
            """, ["script", "speakerPresets"]))
        {
            ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = false, OpenWorldHint = true
        },
        new("voice_save_preset", "Creates or updates a global preset. Create with name and either voice or elementId. elementId captures the speech element's pending voice and current lip sync/subtitle snapshots. presetId updates an existing preset; omitted fields retain current values. Explicit null lipSyncTargetId/subtitleElementId clears that association. Does not change existing speech and has no scene Undo.", Input("""
            {"presetId":{"type":"string","format":"uuid"},
             "name":{"type":"string","minLength":1},
             "elementId":{"type":"string","format":"uuid"},
             "lipSyncTargetId":{"type":["string","null"],"format":"uuid"},
             "subtitleElementId":{"type":["string","null"],"format":"uuid"},
             "useDefaultSubtitle":{"type":"boolean","default":false}}
            """, [], voice: true))
        {
            ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = false, OpenWorldHint = false
        },
        new("voice_analyze", "Analyzes text into an AudioQuery without generating audio or editing the scene. Supply exactly one of presetId or voice. Returns analysis with text, voice settings and audioQuery; edit accent_phrases/moras/pitch and pass analysis to voice_generate or voice_regenerate. Keep the text and voice IDs associated with the query. For AquesTalkPlayer, VOICEVOX Core analyzes the text without pitches or lengths, and only accent positions, accent phrase boundaries, pauses, readings and interrogatives reach the app (as phonetic symbols), when the voice sets analyzeWithVoiceVox; otherwise AquesTalkPlayer reads the text itself. Chibi-TTS also takes readings, accent positions and pauses without pitches or lengths; keep the other fields of its accent phrases. Irodori-TTS has no analysis.", Input("""
            {"text":{"type":"string","minLength":1},"presetId":{"type":"string","format":"uuid"}}
            """, ["text"], voice: true))
        {
            ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_setup_engine", "Finds an installed local engine, starts its application when it is not running, waits up to 60 seconds for its HTTP API, and registers it globally. Supports voicevox, aivisspeech, sharevox, aquestalkplayer, irodori-tts and chibi-tts. AquesTalkPlayer only has its presets read and is not started. irodori-tts and chibi-tts need no application: Beutl installs them from GitHub and Hugging Face, about 1.8 GB for irodori-tts, so ask the user first, and 17 MB for chibi-tts. An installation that takes long goes on in the background and is returned as state installing; call again once voice_discover_engines says ready. Supply applicationPath when the app is not in a standard location; accepted layouts are an app bundle, the app executable, or a standalone engine run file beside a valid engine_manifest.json. This tool does not download third-party applications itself: obtain a missing app from the downloadUrl returned by voice_discover_engines, then pass its applicationPath. Returns the engineId for voice_list_voices. Repeat calls refresh the registration.", Input("""
            {"engineKey":{"type":"string","enum":["voicevox","aivisspeech","sharevox","aquestalkplayer","irodori-tts","chibi-tts"]},
             "applicationPath":{"type":"string","description":"The app, its executable, or a folder that contains either."},
             "launch":{"type":"boolean","default":true,"description":"Start the application when it is not running. false only registers an already running engine or AquesTalkPlayer."}}
            """, ["engineKey"]))
        {
            ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_install_core", "Starts installing or updating the bundled VOICEVOX Core in the background and returns immediately. Poll voice_list_engines coreInstall for progress, status and errors; this call starts nothing when an installation is already running. Downloads Core, the OpenJTalk dictionary, ONNX Runtime and voice models, so it can take several minutes and needs network access. force=true reinstalls an existing installation. Does not install the VOICEVOX, AivisSpeech or SHAREVOX applications.", Input("""
            {"force":{"type":"boolean","default":false,"description":"Reinstall even when Core is already installed."}}
            """, []))
        {
            ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_cancel_core_install", "Stops a VOICEVOX Core installation started by voice_install_core. The incomplete download is removed and a previous installation is restored when possible. Returns cancelled=true when an installation was running; otherwise it reports the current state without changing anything. No scene Undo.")
        {
            ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false
        },
        new("voice_register_engine", "Connects to a VOICEVOX-compatible HTTP engine or an Irodori-TTS-Server and registers it globally. Reuses an existing connection ID for the same URL, preserving its name and API key. A server that asks for an API key is registered by the user, in the voice tab. Returns the ID for voice_list_voices. Does not install or start the engine; no scene Undo.", Input("""
            {"url":{"type":"string"},"name":{"type":"string"}}
            """, ["url"]))
        {
            ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_set_lip_sync", "Reads or changes an existing speech element's lip sync. Omit targetId to list current links and candidate target IDs. Set targetId to a candidate ID to connect, or explicitly null to disconnect. Changes use Undo/Redo and restore original character inputs when the final voice is disconnected.", Input("""
            {"elementId":{"type":"string","format":"uuid"},"targetId":{"type":["string","null"],"format":"uuid"}}
            """, ["elementId"]))
        {
            ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false
        },
        new("voice_list_dictionary_words", "Searches and pages through an engine's user dictionary, returning word IDs, editable phrases and supported word types. Defaults to VOICEVOX Core and 50 words per page. Use nextOffset for the next page; voice_export_dictionary returns the complete native JSON. No open scene is needed.", Input("""
            {"engineId":{"type":"string","default":"voicevox-core"},
             "search":{"type":"string","description":"Case-insensitive substring search in surface or pronunciation."},
             "offset":{"type":"integer","minimum":0,"default":0},
             "limit":{"type":"integer","minimum":1,"default":50}}
            """, []))
        {
            ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_save_dictionary_word", "Creates or updates a word in an engine's user dictionary. Omit wordId to create; supply wordId to update, preserving omitted phrases, wordType and priority. Dictionary changes are global, notify the voice UI, and have no scene Undo. Existing analyzed queries and generated audio remain unchanged until explicitly analyzed/regenerated.", Input("""
            {"engineId":{"type":"string","default":"voicevox-core"},
             "wordId":{"type":"string","format":"uuid","description":"Existing word ID. Omit to create a new word."},
             "phrases":{"type":"array","minItems":1,"description":"Required for a new word. Multiple phrases require compound accent support.","items":{
               "type":"object","properties":{"surface":{"type":"string","minLength":1},
                 "pronunciation":{"type":"string","minLength":1,"description":"Full-width katakana."},
                 "accentType":{"type":"integer","minimum":0,"description":"0 for flat accent, otherwise the accent mora position."}},
               "required":["surface","pronunciation","accentType"],"additionalProperties":false}},
             "wordType":{"type":"string","description":"ID from voice_list_dictionary_words. Defaults to PROPER_NOUN for new words."},
             "priority":{"type":"integer","minimum":0,"maximum":10,"description":"Defaults to 5 for new words. Omitted fields retain stored values on update."}}
            """, []))
        {
            ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = false, OpenWorldHint = true
        },
        new("voice_delete_dictionary_word", "Deletes a user dictionary word from the specified engine. Defaults to VOICEVOX Core. This global dictionary edit has no scene Undo; existing generated speech remains unchanged.", Input("""
            {"engineId":{"type":"string","default":"voicevox-core"},"wordId":{"type":"string","format":"uuid"}}
            """, ["wordId"]))
        {
            ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_export_dictionary", "Returns an engine's complete user dictionary as a UUID-keyed JSON object. Preserves word IDs, engine-specific fields and compound accents. Pass the returned dictionary to voice_import_dictionary. No file or scene is created.", Input("""
            {"engineId":{"type":"string","default":"voicevox-core"}}
            """, []))
        {
            ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = true
        },
        new("voice_import_dictionary", "Imports a UUID-keyed dictionary JSON object using the UI's compatibility and conversion rules. Unsupported entries are reported and skipped. Existing IDs are skipped unless overwrite=true. dryRun=true reports applicability without writing. Returns per-entry errors/duplicates and submittedCount. Dictionary edits have no scene Undo.", Input("""
            {"engineId":{"type":"string","default":"voicevox-core"},
             "dictionary":{"type":"object","additionalProperties":true,"description":"Native UUID-keyed dictionary from voice_export_dictionary or an engine JSON export. Invalid entries are reported individually."},
             "overwrite":{"type":"boolean","default":false},"dryRun":{"type":"boolean","default":false}}
            """, ["dictionary"]))
        {
            ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = true
        }
    ];

    private static JsonElement Input(string properties, string[] required, bool voice = false, bool analysis = false)
    {
        var fields = JsonNode.Parse(properties)!.AsObject();
        if (voice) fields["voice"] = JsonNode.Parse(VoiceSchema);
        if (analysis) fields["analysis"] = JsonNode.Parse("""
            {"type":"object","description":"Edited analysis returned by voice_analyze. Its text and voice must match this generation request.",
             "properties":{"text":{"type":"string"},
               "settings":{"type":"object","properties":{"engineId":{"type":"string"},"speakerUuid":{"type":"string"},"styleId":{"type":"integer"}},"required":["engineId","speakerUuid","styleId"],"additionalProperties":true},
               "audioQuery":{"type":"object","additionalProperties":true}},
             "required":["text","settings","audioQuery"],"additionalProperties":false}
            """);
        return JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = fields, required, additionalProperties = false
        });
    }
}
