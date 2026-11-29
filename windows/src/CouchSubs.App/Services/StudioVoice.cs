// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.IO;
using CouchSubs.Core.Dubbing;

namespace CouchSubs.App.Services;

/// <summary>
/// Stüdyo ses motoru: ekran kartında çalışan, karakterin örnek sesinden çok daha doğal Türkçe okuyan TTS
/// (windows/tools/studio-tts/server.py; Chatterbox Multilingual ya da XTTS-v2). %LOCALAPPDATA%\CouchSubs\studio-tts
/// altına kuruluysa dublaj onu kullanır, değilse pocket-tts. Kurulu motor adı <c>motor.txt</c> dosyasındadır.
/// </summary>
internal static class StudioVoice
{
    public static string Directory { get; } = Path.Combine(AppPaths.Data, "studio-tts");
    private static string Script => Path.Combine(Directory, "server.py");
    private static string EngineFile => Path.Combine(Directory, "motor.txt");
    private static string? Engine => File.Exists(EngineFile) ? File.ReadAllText(EngineFile).Trim() : null;
    /// <summary>Her motorun kendi Python ortamı var (bağımlılıkları çakışıyor): venv-chatterbox, venv-xtts.</summary>
    private static string PythonOf(string engine) => Path.Combine(Directory, $"venv-{engine}", "Scripts", "python.exe");

    public static bool Installed => File.Exists(Script) && Engine is { Length: > 0 } engine && File.Exists(PythonOf(engine));

    public static PocketTtsServer CreateServer()
    {
        var engine = Engine ?? "chatterbox";
        var python = PythonOf(engine);
        // Model ekran kartına ilk yüklenişte yarım dakikayı bulabilir.
        return new PocketTtsServer("stüdyo ses motoru", TimeSpan.FromSeconds(180), port =>
        {
            var start = new ProcessStartInfo(python) { WorkingDirectory = Directory };
            foreach (var argument in new[] { "-I", Script, "--engine", engine, "--host", "127.0.0.1", "--port", port.ToString() })
                start.ArgumentList.Add(argument);
            start.Environment["HF_HOME"] = Path.Combine(Directory, "hf");
            start.Environment["PYTHONIOENCODING"] = "utf-8";
            start.Environment["COQUI_TOS_AGREED"] = "1";
            return start;
        });
    }
}
