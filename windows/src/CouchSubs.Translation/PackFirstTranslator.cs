// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using CouchSubs.Core;
using CouchSubs.Core.Dubbing;

namespace CouchSubs.Translation;

/// <summary>Hazır çeviri önce gelir; bulunamayan satır mevcut çevirmenin bütün özelliklerini kullanır.</summary>
public sealed class PackFirstTranslator(Func<string, string?> find, ITextTranslator fallback, Func<long>? revision = null)
    : IReadyTextTranslator, IProgressiveTranslator, IPrefetchingTranslator
{
    private sealed record Match(string Text, IReadOnlyList<SpokenLine> Spoken);
    private readonly object gate = new();
    private readonly Dictionary<string, Match?> cache = new(StringComparer.Ordinal);
    private long cachedRevision = -1;

    public string? ReadyTranslation(string text) => Lookup(text)?.Text;

    private Match? Lookup(string source)
    {
        lock (gate)
        {
            var version = revision?.Invoke() ?? 0;
            if (cachedRevision != version) { cache.Clear(); cachedRevision = version; }
            if (cache.TryGetValue(source, out var cached)) return cached;
            var match = Find(source.Trim());
            if (cache.Count >= 128) cache.Clear();
            cache[source] = match;
            return match;
        }
    }

    private Match? Find(string source)
    {
        if (source.Length == 0) return null;
        // A bare speaker label has no dialogue. Canonical pack keys discard the
        // colon, so looking it up first can invent a spoken name ("Raul:" -> "Raul!").
        if (source[^1] is ':' or ';' && SubtitleSegmenter.IsSpeakerLabelName(source[..^1].Trim())) return null;
        // A labeled turn may have a reviewed full translation even when its individual
        // sentences do not. Prefer the explicit speaker/body structure: punctuation-free
        // whole keys otherwise confuse "Billy: Still with me?" with "Billy, still with me?".
        var turns = IndexedDubbingPack.ParseLabeledLines(source);
        var reconstructed = string.Join("\n", turns.Select(turn => $"{turn.Speaker}: {turn.English}"));
        if (turns.Count > 0 && turns.All(turn => SubtitleSegmenter.IsSpeakerLabelName(turn.Speaker!))
            && PackKey.Canon(reconstructed) == PackKey.Canon(source))
        {
            var translatedTurns = new List<SpokenLine>();
            foreach (var turn in turns)
            {
                if (find(turn.English) is not { } translated) break;
                translatedTurns.Add(turn with { Turkish = translated });
            }
            if (translatedTurns.Count == turns.Count)
                return new(string.Join("\n", translatedTurns.Select(turn => $"{turn.Speaker}: {turn.Turkish}")), translatedTurns);
        }
        if (find(source) is { } whole) return new(whole, [new(source, whole)]);
        var pieces = SubtitleSegmenter.Split(source);
        var text = new StringBuilder();
        var spoken = new List<SpokenLine>();
        string? speaker = null;
        var newTurn = false;
        foreach (var piece in pieces)
        {
            if (!piece.Translate)
            {
                text.Append(piece.Text);
                if (SubtitleSegmenter.LabelName(piece) is { } name) speaker = name;
                else if (piece.Text.Trim() is "-" or "–" or "—") { speaker = null; newTurn = true; }
                else if (piece.Text.Contains('\n')) { speaker = null; newTurn = false; }
                continue;
            }
            // Kısmi çeviri gösterilmez: parçaların tümü bulunmalı.
            if (find(piece.Text) is not { } translated) return null;
            text.Append(translated);
            spoken.Add(new(piece.Text, translated, speaker, newTurn));
            newTurn = false;
        }
        return spoken.Count == 0 ? null : new(text.ToString(), spoken);
    }

    public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Lookup(text) is { } ready ? Task.FromResult(ready.Text) : fallback.TranslateAsync(text, cancellationToken);
    }

    public async Task<ProgressiveTranslation> TranslateProgressivelyAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Lookup(text) is { } ready) return ProgressiveTranslation.Final(ready.Text);
        return fallback is IProgressiveTranslator progressive
            ? await progressive.TranslateProgressivelyAsync(text, cancellationToken)
            : ProgressiveTranslation.Final(await fallback.TranslateAsync(text, cancellationToken));
    }

    public void Prefetch(string text)
    {
        if (Lookup(text) is null && fallback is IPrefetchingTranslator prefetching) prefetching.Prefetch(text);
    }

    public IReadOnlyList<SpokenLine> SpokenLines(string text) => Lookup(text)?.Spoken ?? fallback.SpokenLines(text);
}
