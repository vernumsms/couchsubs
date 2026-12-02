// SPDX-License-Identifier: AGPL-3.0-only

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace CouchSubs.Core;

/// <summary>Doğrulanmış yerel paketleri bir kez belleğe alır; kare sırasında yalnız anahtarla arama yapılır.</summary>
public sealed class ReadySubtitlePack
{
    private readonly Dictionary<ulong, string> translations;
    public int Count => translations.Count;
    public int ExcludedCount { get; }

    private ReadySubtitlePack(Dictionary<ulong, string> translations, int excludedCount)
    {
        this.translations = translations;
        ExcludedCount = excludedCount;
    }

    public string? Find(string text) => PackKey.Key(text) is { } key && PackKey.Number(key) is { } number
        && translations.TryGetValue(number, out var value) ? value : null;

    public static ReadySubtitlePack Load(IEnumerable<(string Path, string Sha256)> files)
    {
        var entries = new Dictionary<ulong, string>();
        var segments = new Dictionary<ulong, string>();
        foreach (var (path, expected) in files)
        {
            using var file = File.OpenRead(path);
            var hash = Convert.ToHexStringLower(SHA256.HashData(file));
            if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Paket bütünlüğü doğrulanamadı: {Path.GetFileName(path)}");
            file.Position = 0;
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var json = JsonDocument.Parse(gzip);
            var root = json.RootElement;
            if (root.GetProperty("format").GetInt32() != 2)
                throw new InvalidDataException("Desteklenmeyen hazır altyazı paketi.");
            Read(root.GetProperty("entries"), entries);
            if (root.TryGetProperty("segments", out var parts)) Read(parts, segments);
        }
        // Tam cümleler her paketin parçalarından önce gelir.
        foreach (var (key, text) in segments) entries.TryAdd(key, text);
        // Kalite taramasında doğrulanan yer tutucu/bozuk OCR artıkları. Kaynak paket değişmez;
        // bu kayıtlar hazır sonuç sayılmaz, normal çevirmen ekranda okunan İngilizceyi çevirir.
        var rejected = entries.Where(pair => HasUnresolvedArtifact(pair.Value)).Select(pair => pair.Key).ToArray();
        foreach (var key in rejected) entries.Remove(key);
        if (entries.Count == 0) throw new InvalidDataException("Hazır altyazı paketi boş.");
        return new ReadySubtitlePack(entries, rejected.Length);
    }

    public static bool HasUnresolvedArtifact(string text) =>
        text.Contains("∞∞", StringComparison.Ordinal) || text.Contains("[KULLAN]", StringComparison.Ordinal);

    private static void Read(JsonElement table, Dictionary<ulong, string> target)
    {
        foreach (var item in table.EnumerateObject())
        {
            if (PackKey.Number(item.Name) is not { } key || item.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Geçersiz hazır altyazı kaydı.");
            var text = PackKey.StripTags(item.Value.GetString()!, "").Trim();
            if (text.Length == 0) continue;
            target[key] = text;
        }
    }
}
