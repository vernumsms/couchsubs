// SPDX-License-Identifier: AGPL-3.0-only
using CouchSubs.Core;

namespace CouchSubs.Translation;

/// <summary>Only reviewed whole objective OCR variants are repaired, before stability and pack lookup.</summary>
public sealed class ReviewedObjectiveReader(ITextReader reader) : ITextReader
{
    // Verified against the source dictionary and the user's 2026-12-01 session.
    // Do not use fuzzy matching: names, negations and longer dialogue must remain distinct.
    private static readonly HashSet<string> RafaReadings = new(StringComparer.Ordinal)
    {
        "rescue rafa", "rescuetr afa", "rescue irafa", "rafa q escue",
    };

    public static string? CanonicalObjective(string text) =>
        RafaReadings.Contains(PackKey.Canon(text)) ? "Rescue Rafa" : null;

    public static Reading Repair(Reading reading)
    {
        // Colored name fragments can be reported in reversed order on separate lines.
        if (reading.Lines.Count <= 2 && CanonicalObjective(reading.Text) is { } whole)
            return new Reading([new TextLine(whole, reading.Box)]);
        return new Reading(reading.Lines.Select(line => CanonicalObjective(line.Text) is { } objective
            ? line with { Text = objective } : line));
    }

    public string Read(Frame image) => ReadLines(image, true).Text;
    public string Read(Frame image, bool deep) => ReadLines(image, deep).Text;
    public Reading ReadLines(Frame image, bool deep) => Repair(reader.ReadLines(image, deep));
}
