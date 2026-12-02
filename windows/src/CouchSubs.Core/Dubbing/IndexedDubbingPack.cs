// SPDX-License-Identifier: AGPL-3.0-only
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CouchSubs.Core.Dubbing;

/// <summary>
/// Imported dialogue recordings, matched against the English subtitle and speaker, independently of the
/// selected Turkish translation. All alternatives remain in the index, including recordings not downloaded
/// yet, so an incomplete download never makes an ambiguous line appear unique. No network requests.
/// </summary>
public sealed class IndexedDubbingPack(string directory, Func<DateTimeOffset>? utcNow = null)
{
    /// <summary>The versioned application bundle wins over older manually installed packs.
    /// Development builds without a bundle retain the local pack fallback.</summary>
    public static string ResolveRoot(string bundledRoot, string localRoot) =>
        File.Exists(Path.Combine(bundledRoot, "gta6-capiche", "index.json")) &&
        Directory.Exists(Path.Combine(bundledRoot, "gta6-capiche", "audio")) ? bundledRoot : localRoot;

    private readonly object gate = new();
    private DateTime checkedAt, loadedStamp;
    private PackData? data;
    private Dictionary<string, VoiceRow[]> rows = new(StringComparer.Ordinal);
    private HashSet<string> conflictingAudio = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SpeechAudio> cache = new(StringComparer.Ordinal);
    private readonly Queue<string> cacheOrder = new();
    private readonly Func<DateTimeOffset> now = utcNow ?? (() => DateTimeOffset.UtcNow);
    private readonly List<Observation> recent = new();
    private Dictionary<int, VoiceRow> byId = new();
    private long contextEpoch, selectionGeneration;
    private sealed record Observation(string Key, VoiceRow[] Candidates, DateTimeOffset At);
    private sealed record Selection(IndexedDubbingPack Owner, int Id, long Epoch, long Generation, DateTimeOffset At);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public bool HasRecordings
    {
        get { lock (gate) { Refresh(); return data?.Rows.Any(row => row.File is not null) == true; } }
    }
    public int RecordingCount
    {
        get { lock (gate) { Refresh(); return data?.Rows.Count(row => row.File is not null) ?? 0; } }
    }

    public SpeechAudio? Find(SpokenLine line)
    {
        lock (gate)
        {
            Refresh();
            if (Resolve(line) is not { File: { } file, Sha256: { } hash }) return null;
            if (cache.TryGetValue(hash, out var cached)) return cached;
            try
            {
                var path = Path.Combine(directory, "audio", file);
                var bytes = System.IO.File.ReadAllBytes(path);
                if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), hash, StringComparison.Ordinal)) return null;
                var audio = Decode(bytes, Path.GetExtension(file));
                cache.Add(hash, audio);
                cacheOrder.Enqueue(hash);
                while (cacheOrder.Count > 8) cache.Remove(cacheOrder.Dequeue());
                return audio;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }
    }

    private VoiceRow[] Candidates(SpokenLine line)
    {
        // A character label is mandatory: never infer a male/female voice from the sentence or turn order.
        if (data is null || string.IsNullOrWhiteSpace(line.Speaker)) return [];
        var text = Normalize(PackKey.StripTags(line.English));
        if (text.Length == 0) return [];
        var signature = Signature(text, data.SaltHash, data.Bits);
        if (data.BlockedSignatures.Contains(signature) || !rows.TryGetValue(signature, out var choices)) return [];
        var speaker = Fingerprint(Normalize(line.Speaker), data.SaltHash, data.Bits);
        var ids = data.SpeakerFingerprints.Select((value, id) => (value, id)).Where(x => x.value == speaker).ToArray();
        if (ids.Length != 1) return [];
        // Unknown source text must remain an alternative; incomplete recovery must not create uniqueness.
        return [.. choices.Where(row => row.Speaker == ids[0].id && (string.IsNullOrEmpty(row.English)
            || MatchesEnglish(row, line.English)))];
    }

    private static bool MatchesEnglish(VoiceRow row, string english)
    {
        if (string.IsNullOrEmpty(row.English)) return false;
        var canonical = PackKey.Canon(english);
        if (canonical == PackKey.Canon(row.English)) return true;
        // Only explicit, per-record reviewed spellings are accepted. Never globally
        // fold apostrophes: e.g. well/we'll have different meanings despite one signature.
        var normalized = Normalize(row.English);
        return row.EnglishAliases?.Any(alias => !string.IsNullOrWhiteSpace(alias)
            && Normalize(alias) == normalized && PackKey.Canon(alias) == canonical) == true;
    }

    private VoiceRow? Resolve(SpokenLine line)
    {
        var choices = Candidates(line);
        VoiceRow? selected = null;
        if (line.RecordedSelection is Selection ticket)
        {
            if (!ReferenceEquals(ticket.Owner, this) || ticket.Epoch != contextEpoch || ticket.Generation != selectionGeneration
                || now() - ticket.At > TimeSpan.FromSeconds(12)) return null;
            var matching = choices.Where(row => row.Id == ticket.Id).ToArray();
            if (matching.Length == 1) selected = matching[0];
        }
        else if (choices.Length == 1) selected = choices[0];
        if (selected is not { File: { } file, Sha256: { } hash }) return null;
        if (Normalize(PackKey.StripTags(line.English)).Length < 4 && !selected.ShortTextVerified) return null;
        // Imported recordings also carry the recovered source sentence. Check its full canonical spelling
        // so provider normalization cannot conflate e.g. "we'll" and "well".
        if (!MatchesEnglish(selected, line.English)) return null;
        if (Path.GetFileName(file) != file || file.Contains('\\') || file.Contains('/') || !Regex.IsMatch(hash, "^[a-f0-9]{64}$")) return null;
        if (conflictingAudio.Contains(hash)) return null;
        return selected;
    }

    public void ResetContext()
    {
        lock (gate) { recent.Clear(); contextEpoch++; }
    }

    private VoiceRow? Observe(SpokenLine line)
    {
        var at = now();
        if (recent.Any(item => at - item.At > TimeSpan.FromSeconds(12))) ResetContext();
        var candidates = Candidates(line);
        if (candidates.Length == 0 || candidates.Any(row => string.IsNullOrEmpty(row.English)))
        {
            ResetContext(); return candidates.Length == 1 ? candidates[0] : null;
        }
        var key = candidates[0].Speaker + ":" + PackKey.Canon(candidates[0].English ?? line.English);
        // OCR overlap/repeated frames are not new dialogue turns.
        if (recent.Count > 0 && recent[^1].Key == key)
            return null; // Never reissue the previous take: this could also be a second identical source turn.
        var selected = candidates.Length == 1 ? candidates[0] : null;
        if (selected is null && recent.Count == 2)
        {
            var first = recent[0].Candidates.Select(row => row.Id).ToHashSet();
            var second = recent[1].Candidates.Select(row => row.Id).ToHashSet();
            var sequential = candidates.Where(row => first.Contains(row.Id - 2) && second.Contains(row.Id - 1)
                && byId.TryGetValue(row.Id - 2, out var a) && byId.TryGetValue(row.Id - 1, out var b)
                && a.Mission == row.Mission && b.Mission == row.Mission && a.Scene == row.Scene && b.Scene == row.Scene).ToArray();
            // Source order is not a game branch/take identifier. Even a matching prefix cannot distinguish
            // alternate recordings of the same utterance within one scene. Keep all such takes held.
            if (sequential.Length == 1 && candidates.Count(row => row.Mission == sequential[0].Mission
                && row.Scene == sequential[0].Scene) == 1) selected = sequential[0];
        }
        recent.Add(new(key, selected is null ? candidates : [selected], at));
        while (recent.Count > 2) recent.RemoveAt(0);
        return selected;
    }

    /// <summary>Only metadata is read on the capture path. MP3 decoding runs on the dubbing worker.</summary>
    public IReadOnlyList<SpokenLine> ReadyLines(string source)
    {
        lock (gate)
        {
            Refresh();
            selectionGeneration++;
            var parsed = ParseLabeledLines(source);
            // Unlabeled/ignored portions cannot serve as dialogue history.
            var complete = PackKey.Canon(string.Join(" ", parsed.Select(line => $"{line.Speaker}: {line.English}"))) == PackKey.Canon(source);
            if (!complete) ResetContext();
            var result = new List<SpokenLine>();
            for (var i = 0; i < parsed.Count; i++)
            {
                var line = parsed[i];
                if (complete && i + 1 < parsed.Count && Normalize(line.Speaker!) == Normalize(parsed[i + 1].Speaker!))
                {
                    var joined = line with { English = line.English + " " + parsed[i + 1].English };
                    var group = Resolve(joined);
                    if (group?.SourceIds is { Length: 2 } members && byId.TryGetValue(members[0], out var a)
                        && byId.TryGetValue(members[1], out var b) && a.Speaker == group.Speaker && b.Speaker == group.Speaker
                        && PackKey.Canon(a.English ?? "") == PackKey.Canon(line.English)
                        && PackKey.Canon(b.English ?? "") == PackKey.Canon(parsed[i + 1].English))
                    { line = joined; i++; }
                }
                var selected = complete ? Observe(line) : null;
                var ready = selected is null ? line : line with {
                    RecordedSelection = new Selection(this, selected.Id, contextEpoch, selectionGeneration, now()),
                    RecordedKey = selected.Id + ":" + selected.Sha256 };
                if (Resolve(ready) is { File: { } file } resolved && System.IO.File.Exists(Path.Combine(directory, "audio", file)))
                    result.Add(ready with { RecordedKey = resolved.Id + ":" + resolved.Sha256 });
            }
            return result;
        }
    }

    public static IReadOnlyList<SpokenLine> ParseLabeledLines(string source)
    {
        var result = new List<SpokenLine>();
        string? speaker = null;
        var body = new StringBuilder();
        void Flush()
        {
            if (speaker is not null && body.Length > 0) result.Add(new(body.ToString(), "", speaker));
            body.Clear();
        }
        foreach (var raw in PackKey.StripTags(source).Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var label = Regex.Match(line, @"^(?:[-–—]\s*)?(?<name>[\p{L}][\p{L}\d .’'&\-]{0,63})[:;]\s*(?<body>.*)$");
            if (label.Success)
            {
                Flush(); speaker = label.Groups["name"].Value.Trim(); body.Append(label.Groups["body"].Value);
            }
            else if (line[0] is '-' or '–' or '—') { Flush(); speaker = null; }
            else if (speaker is not null) { if (body.Length > 0) body.Append(' '); body.Append(line); }
        }
        Flush();
        return result;
    }

    public static SpeechAudio Decode(byte[] bytes, string extension)
    {
        if (extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)) return SpeechAudio.FromWav(bytes);
        if (!extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Desteklenmeyen ses dosyası.");
        using var input = new MemoryStream(bytes, writable: false);
        using var decoder = new NLayer.MpegFile(input);
        if (decoder.Channels is < 1 or > 2 || decoder.SampleRate is < 8000 or > 96000)
            throw new InvalidDataException("Geçersiz ses biçimi.");
        var buffer = new float[8192];
        var mono = new List<float>();
        int read;
        while ((read = decoder.ReadSamples(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i + decoder.Channels <= read; i += decoder.Channels)
                mono.Add(decoder.Channels == 1 ? buffer[i] : (buffer[i] + buffer[i + 1]) / 2);
            if (mono.Count > decoder.SampleRate * 180) throw new InvalidDataException("Dublaj kaydı çok uzun.");
        }
        if (mono.Count == 0) throw new InvalidDataException("Boş ses kaydı.");
        return new SpeechAudio([.. mono], decoder.SampleRate);
    }

    private void Refresh()
    {
        if (now().UtcDateTime - checkedAt < TimeSpan.FromSeconds(5)) return;
        checkedAt = now().UtcDateTime;
        var path = Path.Combine(directory, "index.json");
        try
        {
            if (!System.IO.File.Exists(path)) { data = null; return; }
            var stamp = System.IO.File.GetLastWriteTimeUtc(path);
            if (data is not null && stamp == loadedStamp) return;
            var next = JsonSerializer.Deserialize<PackData>(System.IO.File.ReadAllText(path), Json);
            if (next is null || next.Format != 1 || next.Language != "tr" || next.Bits is < 8 or > 16
                || next.Rows is null || next.SpeakerFingerprints is null || next.BlockedSignatures is null) return;
            rows = next.Rows.GroupBy(row => row.Signature).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            // Identical audio attributed to different characters is suspect even when the text metadata matches.
            conflictingAudio = next.Rows.Where(row => row.Sha256 is not null).GroupBy(row => row.Sha256!)
                .Where(group => group.Select(row => row.Speaker).Distinct().Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            data = next;
            byId = next.Rows.GroupBy(row => row.Id).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single());
            ResetContext();
            loadedStamp = stamp;
            cache.Clear(); cacheOrder.Clear();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
    }

    // Compatibility with the provider's published fp.js. Never use the lossy signature alone for fuzzy matches.
    public static string Normalize(string value) => Regex.Replace(
        Regex.Replace(value.Normalize(NormalizationForm.FormKC).Replace("İ", "i̇").ToLowerInvariant()
            .Replace('|', 'i').Replace('’', '\'').Replace('‘', '\'').Replace('`', '\''), "[^a-z0-9' ]+", " ")
            .Replace("'", ""), @"\s+", " ").Trim();

    private static uint Hash(ReadOnlySpan<byte> value, uint seed)
    {
        foreach (var b in value) seed = unchecked((seed ^ b) * 16777619);
        return seed;
    }

    public static string Fingerprint(string normalized, uint salt, int bits)
    {
        var text = Encoding.ASCII.GetBytes(" " + normalized.Replace(" ", "") + " ");
        var values = new SortedSet<ushort>();
        for (var i = 0; i + 2 < text.Length; i++) values.Add((ushort)(Hash(text.AsSpan(i, 3), salt) & ((1u << bits) - 1)));
        var bytes = new byte[values.Count * 2];
        var at = 0;
        foreach (var value in values) { BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), value); at += 2; }
        return Convert.ToBase64String(bytes);
    }

    public static string Signature(string normalized, uint salt, int bits)
    {
        var skeleton = new byte[normalized.Length];
        Span<byte> one = stackalloc byte[1];
        for (var i = 0; i < normalized.Length; i++)
        {
            one[0] = (byte)normalized[i];
            skeleton[i] = normalized[i] == ' ' ? (byte)15 : (byte)(Hash(one, salt ^ 1540483477) % 15);
        }
        // The source index's len counts characters WITHOUT spaces; skeleton preserves spaces.
        var value = normalized.Replace(" ", "").Length + ":" + Fingerprint(normalized, salt, bits) + ":" + Convert.ToBase64String(skeleton);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
    }

    public sealed record VoiceRow(string Signature, int Speaker, string? File, string? Sha256, int Id = 0, int Mission = 0, int Scene = 0, string? English = null, bool ShortTextVerified = false, int[]? SourceIds = null)
    {
        public string[]? EnglishAliases { get; init; }
    }
    public sealed record PackData(int Format, string Language, uint SaltHash, int Bits, string[] SpeakerFingerprints,
        VoiceRow[] Rows, string[] BlockedSignatures);
}
