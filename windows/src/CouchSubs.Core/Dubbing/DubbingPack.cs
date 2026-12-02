// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using System.Text.Json;

namespace CouchSubs.Core.Dubbing;

/// <summary>
/// Hazır dublaj: çeviri hafızasındaki satırlar bilgisayar boştayken önceden seslendirilir
/// (windows/tools/studio-tts/etiketle.py + hazirla.py; %LOCALAPPDATA%\CouchSubs\sesler\&lt;oyun&gt;\hazir).
/// Oyunda satır görününce sesi hazırsa beklemeden çalınır; yoksa dublaj canlı seslendirir.
/// <c>index.json</c>: {anahtar: {"file": "….wav", "who": "lucia", "mood": "gergin"}}, anahtar = <see cref="Key"/>.
/// </summary>
public sealed class DubbingPack
{
    private static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(30);

    private readonly string directory;
    private readonly object gate = new();
    private Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private DateTime loadedStamp = DateTime.MinValue;
    private DateTime checkedAt = DateTime.MinValue;

    public DubbingPack(string directory) => this.directory = directory;

    private string IndexPath => Path.Combine(directory, "index.json");

    /// <summary>Hazır satır sayısı.</summary>
    public int Count
    {
        get
        {
            Refresh();
            lock (gate) return entries.Count;
        }
    }

    /// <summary>Hazır sesin kimin ağzından kaydedildiği (index.json "who"); yoksa null.</summary>
    public string? WhoOf(string turkish)
    {
        var key = Key(turkish);
        if (key.Length == 0) return null;
        Refresh();
        lock (gate) return entries.TryGetValue(key, out var entry) ? entry.Who : null;
    }

    /// <summary>Satırın hazır sesi; yoksa ya da dosya okunamazsa null.</summary>
    public SpeechAudio? Find(string turkish)
    {
        var key = Key(turkish);
        if (key.Length == 0) return null;
        Refresh();
        Entry? entry;
        lock (gate) entries.TryGetValue(key, out entry);
        if (entry is null) return null;
        try
        {
            return SpeechAudio.FromWav(File.ReadAllBytes(Path.Combine(directory, "ses", entry.File)));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Hazırlayıcı oyun dışında çalışıp dizini büyütebilir: en çok 30 sn'de bir değişti mi bakılır.</summary>
    private void Refresh()
    {
        lock (gate)
        {
            if (DateTime.UtcNow - checkedAt < RecheckEvery) return;
            checkedAt = DateTime.UtcNow;
        }
        try
        {
            if (!File.Exists(IndexPath)) return;
            var stamp = File.GetLastWriteTimeUtc(IndexPath);
            lock (gate) if (stamp == loadedStamp) return;
            var loaded = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(IndexPath));
            if (loaded is null) return;
            lock (gate)
            {
                entries = new Dictionary<string, Entry>(loaded.Where(pair => pair.Value.File is { Length: > 0 }), StringComparer.Ordinal);
                loadedStamp = stamp;
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// hazirla.py'deki key() ile aynı: küçük harf, harf ve rakam dışındaki her şey boşluk, tek boşluk. "İ" önce "i" olur
    /// (Python ve .NET büyük noktalı İ'yi farklı küçültüyor).
    /// </summary>
    public static string Key(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var raw in text.Replace('İ', 'i').ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(raw))
            {
                if (space && builder.Length > 0) builder.Append(' ');
                builder.Append(raw);
                space = false;
            }
            else space = true;
        }
        return builder.ToString();
    }

    public sealed record Entry
    {
        [System.Text.Json.Serialization.JsonPropertyName("file")]
        public string File { get; init; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("who")]
        public string? Who { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("mood")]
        public string? Mood { get; init; }
    }
}
