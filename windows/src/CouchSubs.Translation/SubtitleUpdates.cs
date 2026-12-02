// SPDX-License-Identifier: AGPL-3.0-only
using System.Security.Cryptography;
using System.Text.Json;
using CouchSubs.Core;

namespace CouchSubs.Translation;

/// <summary>Locally screened additions. Immutable files and a hash-bound pointer keep partial updates inactive.</summary>
public sealed class SubtitleUpdates(string folder)
{
    private sealed record Snapshot(string Hash, long Revision, Dictionary<string, string> Entries);
    private Snapshot current = new("", 0, new(StringComparer.Ordinal));
    private readonly object gate = new();
    private long nextCheck;
    private Task? refresh;

    public long Revision { get { ScheduleRefresh(); return Volatile.Read(ref current).Revision; } }
    public string? Find(string text) => Volatile.Read(ref current).Entries.GetValueOrDefault(PackKey.Canon(text));

    private void ScheduleRefresh()
    {
        var now = Environment.TickCount64;
        if (now < Volatile.Read(ref nextCheck)) return;
        lock (gate)
        {
            if (now < nextCheck || refresh is { IsCompleted: false }) return;
            nextCheck = now + 5000;
            refresh = Task.Run(Refresh);
        }
    }

    public void Refresh()
    {
        lock (gate)
        {
            try
            {
                var pointer = Path.Combine(folder, "current.json");
                if (!File.Exists(pointer)) return;
                using var metadata = JsonDocument.Parse(File.ReadAllBytes(pointer));
                var hash = metadata.RootElement.GetProperty("sha256").GetString()!;
                if (hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigitLower(c))) return;
                if (current.Hash == hash) return;
                var path = Path.Combine(folder, hash + ".json");
                if (new FileInfo(path).Length > 32 * 1024 * 1024) return;
                var bytes = File.ReadAllBytes(path);
                if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash) return;
                using var json = JsonDocument.Parse(bytes);
                var root = json.RootElement;
                if (root.GetProperty("format").GetInt32() != 1 || root.GetProperty("game").GetString() != "gta6"
                    || root.GetProperty("policy").GetString() != "incremental-qe-additions-v1") return;
                var rows = root.GetProperty("rows");
                if (rows.GetArrayLength() > 100000) return;
                var entries = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var row in rows.EnumerateArray())
                {
                    var english = row.GetProperty("english").GetString()!;
                    var turkish = row.GetProperty("turkish").GetString()!;
                    var score = row.GetProperty("score").GetDouble();
                    if (english.Length is < 15 or > 2000 || turkish.Length is < 1 or > 6000
                        || !double.IsFinite(score) || score < 0.7 || ReadySubtitlePack.HasUnresolvedArtifact(turkish)
                        || turkish.Contains('\ufffd') || row.GetProperty("state").GetString() != "screened-addition") return;
                    var canon = PackKey.Canon(english);
                    if (row.GetProperty("key").GetString() != PackKey.Key(english) || canon.Length == 0) return;
                    if (entries.TryGetValue(canon, out var previous) && previous != turkish) return;
                    entries[canon] = turkish;
                }
                Volatile.Write(ref current, new Snapshot(hash, current.Revision + 1, entries));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                or InvalidOperationException or KeyNotFoundException or ArgumentException or NullReferenceException)
            {
                // Keep the last fully verified snapshot; never block subtitle rendering on an update.
            }
        }
    }
}
