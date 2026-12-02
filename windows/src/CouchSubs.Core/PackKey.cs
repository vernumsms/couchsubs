// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CouchSubs.Core.Dubbing;

namespace CouchSubs.Core;

/// <summary>
/// Oyun paketinin anahtarı: ekranda okunan İngilizce satırın sadeleştirilmiş hâlinin SHA-256'sının ilk 8 baytı (hex).
/// Paketlerde İngilizce metin yoktur, yalnız bu anahtar ve Türkçesi. Mac'teki CouchSubsCore/GamePacks.swift ile
/// birebir aynı adımlar; ortak deneme verisi core/Tests/CouchSubsCoreTests/Fixtures/golden-vectors.json.
/// </summary>
public static class PackKey
{
    /// <summary>Biçim etiketi: en çok 40 karakterlik <c>&lt;…&gt;</c> ("&lt;b&gt;", "&lt;/&gt;").</summary>
    internal const int MaxTagLength = 40;

    /// <summary>
    /// 1. etiketler boşluk olur, 2. NFKC, 3. küçük harf, 4. NFD ile aksan ve işaretler atılır,
    /// 5. harf ve rakam dışındaki her şey boşluk olur, 6. boşluklar teklenir, baş ve son kırpılır.
    /// </summary>
    public static string Canon(string text)
    {
        // .NET'in değişmez küçük harfi "İ"yi (U+0130) olduğu gibi bırakıyor; Python ve Swift Unicode'un tam eşlemesiyle
        // "i" + üst nokta yapar (nokta 4. adımda atılır). Aynı sonuç için önce o eşleme uygulanır.
        var lowered = Normalize(StripTags(text), NormalizationForm.FormKC).Replace("İ", "i̇", StringComparison.Ordinal).ToLowerInvariant();
        var output = new StringBuilder(lowered.Length);
        var gap = false;
        foreach (var rune in Normalize(lowered, NormalizationForm.FormD).EnumerateRunes())
        {
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark:
                    continue;
                case UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                    or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                    or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber:
                    if (gap && output.Length > 0) output.Append(' ');
                    gap = false;
                    output.Append(rune.ToString());
                    break;
                default:
                    gap = true;
                    break;
            }
        }
        return output.ToString();
    }

    /// <summary>16 haneli küçük harf hex anahtar; satırda harf ya da rakam yoksa null.</summary>
    public static string? Key(string text)
    {
        var canon = Canon(text);
        if (canon.Length == 0) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canon));
        return Convert.ToHexStringLower(hash, 0, 8);
    }

    /// <summary>
    /// Zaten canon olan metnin UTF-8 baytlarından anahtar sayısı: <c>Number(Key(canon))</c> ile aynı, onaltılık yazıya
    /// çevirmeden (düzeltme adaylarında binlerce kez çağrılır). Bayt boş olmamalı.
    /// </summary>
    public static ulong CanonNumber(ReadOnlySpan<byte> canon)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(canon, hash);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash);
    }

    /// <summary>Anahtarın sayı hâli (sözlükte daha az yer tutar); geçersizse null.</summary>
    public static ulong? Number(string key) =>
        key.Length == 16 && ulong.TryParse(key, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>
    /// <c>&lt;…&gt;</c> etiketlerini (en çok 40 karakter, içinde &lt; ya da &gt; yok) <paramref name="replacement"/> ile değiştirir.
    /// Python'daki <c>re.sub(r"&lt;[^&lt;&gt;]{0,40}&gt;", " ", s)</c> ile aynı: kod noktası sayılır.
    /// </summary>
    public static string StripTags(string text, string replacement = " ")
    {
        if (!text.Contains('<')) return text;
        var runes = text.EnumerateRunes().ToArray();
        var output = new StringBuilder(text.Length);
        var index = 0;
        while (index < runes.Length)
        {
            if (runes[index].Value == '<')
            {
                var end = index + 1;
                while (end < runes.Length && end - index - 1 <= MaxTagLength && runes[end].Value != '<' && runes[end].Value != '>') end++;
                if (end < runes.Length && runes[end].Value == '>' && end - index - 1 <= MaxTagLength)
                {
                    output.Append(replacement);
                    index = end + 1;
                    continue;
                }
            }
            output.Append(runes[index].ToString());
            index++;
        }
        return output.ToString();
    }

    private static bool IsNoncharacter(int value) => (value & 0xFFFE) == 0xFFFE || value is >= 0xFDD0 and <= 0xFDEF;

    /// <summary>Bozuk UTF-16 (tek başına vekil karakter) normalleştirmeyi durdurmasın.</summary>
    private static string Normalize(string text, NormalizationForm form)
    {
        try { return text.Normalize(form); }
        catch (ArgumentException)
        {
            var clean = new StringBuilder(text.Length);
            // Karakter olmayan kod noktaları (U+FFFE, U+FFFF, U+FDD0–U+FDEF) da normalleştirmeyi durdurur; OCR bunları
            // seyrek de olsa üretebiliyor (Mac okumasında ~2 milyon karakterde bir) ve arama istisnayla çöküyordu.
            foreach (var rune in text.EnumerateRunes())
                if (!IsNoncharacter(rune.Value)) clean.Append(rune.ToString());
            return clean.ToString().Normalize(form);
        }
    }
}
