// SPDX-License-Identifier: AGPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CouchSubs.Core.Dubbing;
using CouchSubs.Shell;

namespace CouchSubs.App.Services;

/// <summary>
/// Canlı dublaj ElevenLabs ile, yalnız ana karakterler (Jason, Lucia…). Ayarlar oyunun hazır dublaj klasöründe:
/// <c>roller.json</c> {"jason": 2, "lucia": 3, …} karakter numarası (sesinden tanınan) → rol;
/// <c>eleven-roller.json</c> {"jason": "&lt;voice_id&gt;", …} rol → ElevenLabs sesi. Yalnız eleven-roller.json'da tek bir
/// ses kimliği olan roller okunur, gerisi (yan karakterler, arka plan) sessiz kalır.
/// Anahtar: %LOCALAPPDATA%\CouchSubs\studio-tts\elevenlabs.key (anahtar.ps1, DPAPI). Seslendirilen satır hazır dublaja
/// (ses\*.wav + index.json, eleven.py ile aynı biçim) yazılır; bir daha bedava ve beklemeden çalar.
/// </summary>
internal sealed class ElevenLabsVoice(Action<string, long, string> log) : ICloudVoice
{
    private const string Model = "eleven_flash_v2_5";
    private const int Rate = 24000;
    private static readonly HttpClient Http = new() { BaseAddress = new Uri("https://api.elevenlabs.io"), Timeout = TimeSpan.FromSeconds(10) };
    private static readonly string KeyPath = Path.Combine(AppPaths.Data, "studio-tts", "elevenlabs.key");

    private readonly object gate = new();
    private string? key;
    private DateTime keyStamp;
    private readonly Dictionary<string, (DateTime Stamp, JsonObject? Json)> files = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Hesap kapandı ya da kredi bitti: bu oturumda bir daha denenmez, satırlar her zamanki gibi okunur.</summary>
    private volatile bool broken;

    public bool IsReady(string packDirectory) =>
        !broken && Key() is not null && Json(Path.Combine(packDirectory, "eleven-roller.json")) is not null;

    public string? Role(string packDirectory, SpokenLine line, VoicePrompt? prompt) =>
        line.Background ? null : Who(Json(Path.Combine(packDirectory, "roller.json")), line, prompt);

    public async Task<CloudSpeech?> SpeakAsync(string packDirectory, SpokenLine line, VoicePrompt? prompt, CancellationToken cancellationToken = default)
    {
        if (broken || Key() is not { } apiKey) return null;
        var voices = Json(Path.Combine(packDirectory, "eleven-roller.json"));
        if (voices is null) return null;
        var who = Who(Json(Path.Combine(packDirectory, "roller.json")), line, prompt);
        if (line.Background || who is null) return new CloudSpeech(null, who ?? "yan");
        if (voices[who] is not JsonValue value || !value.TryGetValue<string>(out var voice) || voice.Length == 0)
            return new CloudSpeech(null, who);

        var body = new JsonObject { ["text"] = line.Turkish, ["model_id"] = Model, ["language_code"] = "tr" };
        // eleven-hiz.json {"lucia": 1.1}: rolün konuşma hızı (0.7–1.2)
        if (Json(Path.Combine(packDirectory, "eleven-hiz.json"))?[who] is JsonValue speedValue && speedValue.TryGetValue<double>(out var speed))
            body["voice_settings"] = new JsonObject { ["speed"] = Math.Clamp(speed, 0.7, 1.2) };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/text-to-speech/{voice}/stream?output_format=pcm_{Rate}")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("xi-api-key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("audio/pcm"));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var first = clock.ElapsedMilliseconds;
        if (!response.IsSuccessStatusCode)
        {
            var message = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (message.Length > 200) message = message[..200];
            log("eleven-hata", clock.ElapsedMilliseconds, $"{(int)response.StatusCode} {message}");
            if ((int)response.StatusCode is 401 or 402 || message.Contains("quota", StringComparison.OrdinalIgnoreCase)) broken = true;
            return null;
        }
        var pcm = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var samples = new float[pcm.Length / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(pcm, i * 2) / 32768f;
        var audio = new SpeechAudio(samples, Rate);
        log("eleven", clock.ElapsedMilliseconds, $"ilk ses {first} ms, {audio.Duration:F1} sn | {who} | {line.Turkish}");
        Save(packDirectory, line.Turkish, who, voice, audio);
        return new CloudSpeech(audio, who);
    }

    /// <summary>Konuşan ana karakter mi: önce altyazıdaki ad, sonra sesinden tanınan karakter numarası.</summary>
    private static string? Who(JsonObject? roles, SpokenLine line, VoicePrompt? prompt)
    {
        if (roles is null) return null;
        foreach (var (role, value) in roles)
        {
            if (value is not JsonValue single || !single.TryGetValue<int>(out var id)) continue; // listeler: yan karakterler
            if (line.Speaker is { } speaker && speaker.Contains(role, StringComparison.OrdinalIgnoreCase)) return role;
            if (line.Speaker is null && prompt is not null && prompt.CharacterId == id) return role;
        }
        return null;
    }

    /// <summary>eleven.py ile aynı: ses\&lt;sha1(anahtar)[:16]&gt;.wav ve index.json'a bir satır.</summary>
    private void Save(string packDirectory, string turkish, string who, string voice, SpeechAudio audio)
    {
        try
        {
            var packKey = DubbingPack.Key(turkish);
            if (packKey.Length == 0) return;
            var name = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(packKey)))[..16] + ".wav";
            Directory.CreateDirectory(Path.Combine(packDirectory, "ses"));
            File.WriteAllBytes(Path.Combine(packDirectory, "ses", name), audio.ToWav());
            lock (gate)
            {
                var indexPath = Path.Combine(packDirectory, "index.json");
                var index = File.Exists(indexPath) ? JsonNode.Parse(File.ReadAllText(indexPath)) as JsonObject ?? [] : [];
                index[packKey] = new JsonObject { ["file"] = name, ["who"] = who, ["character"] = voice, ["mood"] = "normal", ["engine"] = "elevenlabs-canli" };
                File.WriteAllText(indexPath + ".tmp", index.ToJsonString());
                File.Move(indexPath + ".tmp", indexPath, overwrite: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            log("eleven-kayit-hatasi", 0, error.Message);
        }
    }

    private string? Key()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(KeyPath)) return key = null;
                var stamp = File.GetLastWriteTimeUtc(KeyPath);
                if (key is not null && stamp == keyStamp) return key;
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), Encoding.UTF8.GetBytes("altyazi-elevenlabs"), DataProtectionScope.CurrentUser);
                key = Encoding.UTF8.GetString(plain).Trim();
                keyStamp = stamp;
                broken = false;
                return key;
            }
            catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>Küçük ayar dosyası; değişince yeniden okunur (uygulama açıkken elle düzenlenebilsin).</summary>
    private JsonObject? Json(string path)
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var stamp = File.GetLastWriteTimeUtc(path);
                if (files.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Json;
                var json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                files[path] = (stamp, json);
                return json;
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
