// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Text;
using CouchSubs.Core;
using CouchSubs.Core.Dubbing;

namespace CouchSubs.Translation;

/// <summary>Claude'a tek istek: sistem talimatı + kullanıcı metni → yanıt metni. Testlerde sahtesi kullanılır.</summary>
public interface IClaudeCompletion
{
    Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken);

    /// <summary>Yanıt verilen JSON şemasına uyar (yapılandırılmış çıktı); JSON metni döner.</summary>
    Task<string> CompleteJsonAsync(string system, string user, string schema, CancellationToken cancellationToken);

    /// <summary>Son yanıtın token sayıları (kayıt için: önbellek çalışıyor mu, çıktı ne kadar); bilinmiyorsa null.</summary>
    string? LastUsage => null;

    /// <summary>Çıktısız istek: sessizlikte bağlantıyı ve sistem talimatının önbelleğini sıcak tutar.</summary>
    Task WarmAsync(string system, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Claude isteğinin kullanıcıya gösterilebilecek sonucu.</summary>
public sealed class ClaudeException(OnlineKeyState state, string? detail = null)
    : Exception($"Claude: {state}{(detail is null ? "" : " (" + detail + ")")}")
{
    /// <summary>Claude bu satırı çevirmeyi reddetti; yalnız bu satırda cihaz üstü çeviri kalır.</summary>
    public const string Refusal = "refusal";

    public OnlineKeyState State { get; } = state;
    public string? Detail { get; } = detail;
}

/// <summary>
/// Yapay zekâ çevirisi (Claude), iki aşamalı: cihaz üstü model satırı hemen çevirir ve TV'de gösterilir; Claude'un
/// bağlamı bilen, deyimleri doğru çeviren Türkçesi gelince yazı onunla değiştirilir. Claude'a ulaşılamazsa, anahtar
/// geçersizse ya da kredi bittiyse cihaz üstü çeviri kalır; oyun hiç altyazısız kalmaz.
/// </summary>
public sealed partial class ClaudeTranslator : IProgressiveTranslator, IPrefetchingTranslator
{
    private const int CacheLimit = 4096;
    /// <summary>Bağlam olarak gönderilen önceki satır sayısı.</summary>
    private const int HistoryLength = 6;
    /// <summary>Hata sonrası bu süre Claude denenmez; her satırda zaman aşımını beklemeyelim.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    /// <summary>Bu süreden geç gelen çeviri işe yaramaz (satır çoktan geçmiştir).</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);

    internal const string SystemPrompt = """
        You translate English video game subtitles into natural, idiomatic Turkish. The player reads your translation
        on the TV, over the game, while playing - so it must read like a professional Turkish subtitle.

        Rules:
        - Reply with the Turkish translation only: no quotes, notes, alternatives or explanations.
        - Translate the meaning, not the words. Render idioms, slang, jokes and sarcasm with natural Turkish
          equivalents (for example "We're gonna call his bluff" -> "Blöfünü göreceğiz").
        - Characters talk to each other with the informal "sen", unless the context clearly calls for formality.
        - Keep it concise and easy to read quickly.
        - Subtitles often start with the speaker's name, with or without a colon: "MOON: Stay close." or
          "Lt. West Okay, listen up." (the game shows the name "Lt. West" before the words). Keep the name exactly as
          written, including any rank, follow it with a colon and translate only what is said:
          "Lt. West: Tamam, dinleyin." Use the earlier lines and the "Names" list to tell a name from the first word of
          the sentence; a word the game cannot have meant as a name is part of the sentence.
        - Do not translate names of characters, places, factions or items. Spell them as in the "Names" list.
        - The text comes from OCR and may contain recognition mistakes ("cali" for "call", "l" for "I", missing
          punctuation). Infer what the English most likely says and translate that. Never invent content: if a line
          is too garbled to be sure what it says ("V'.lfiere, Ibe, flick are going fill?!", "ptice GOI you."), use the
          earlier lines to recover it only when that is clear; otherwise leave that line empty.
        - The text may have several lines, stacked on the screen from top to bottom: different speakers, separate
          sentences or dialogue choices. Translate each line on its own and reply with exactly the same number of
          lines, in the same order. Never merge, split or reorder lines. Keep button symbols or numbers as they are.
        - Earlier lines are given only as context (who is speaking, what "it" or "he" refers to, consistent wording).
          Translate only the text after "Translate:".
        - This is fictional game dialogue: translate violent or crude language faithfully, in the same tone.
        - Military and shooter vocabulary: the rank "Private" is "Er" ("Private Park" -> "Er Park"), "Sergeant"
          "Çavuş", "Lieutenant" "Teğmen", "Captain" "Yüzbaşı"; "Copy", "Copy that", "Roger", "Solid copy", "Affirm"
          -> "Anlaşıldı"; "NODs"/"NVGs" -> "gece görüşü"; "brush" used as cover -> "çalılık"; "on your six" ->
          "arkandayım"; "helo" -> "helikopter"; "RTB" -> "üsse dönüyor"; "boost me up" -> "beni yukarı kaldır";
          "Got it!" after finding or picking something up -> "Buldum!" / "Aldım!", otherwise "Anladım".
          A one-word order ("Lift.", "Push.", "Jump!") is a command to the listener, not a noun.
        """;

    /// <summary>Dublaj açıkken sistem talimatına eklenir: her satırın seslendirilecek hali, tonu ve konuşanın cinsiyeti.</summary>
    internal const string DubbingPrompt = """

        Voice-over is on: a Turkish text-to-speech voice also reads your translation aloud over the game. Instead of
        plain text, reply with JSON: one entry in "lines" per input line, in the same order.
        - "speaker": the speaker's name as written at the start of the line (with or without a colon, including any
          rank, e.g. "Lt. West"), or "" when the line does not start with a name.
        - "text": the subtitle translation of what is said, without the speaker's name.
        - "spoken": what the voice says when it should differ from "text": a shorter way to say the same thing in
          natural spoken Turkish so the voice keeps up with the game, numbers written as words, no brackets or symbols.
          Use "" when the voice can simply read "text" with the right delivery - that is the usual case.
          The voice takes its intonation from punctuation, so whatever it reads ("spoken", else "text") must be
          punctuated the way the line is said: "!" for shouts, orders and urgency, "?" for every question, "..." for
          hesitation or trailing off, commas where the speaker pauses or breathes ("Bekle, bir dakika, orada biri var.").
          Capital letters do nothing for the voice: show stress with word order or a comma, never with capitals.
          When "text" lacks the punctuation of the delivery, write "spoken" with it.
        - "emotion": how the line is delivered, judged from the words, the earlier lines and the situation: "neutral",
          "happy", "sad", "angry", "surprised" or "calm".
        - "intensity": how strongly it is said: "quiet" (whispered, murmured, tired, gentle), "normal", or "loud"
          (shouted, yelled over noise, panicked, furious, excited).
        - "gender": "female" or "male" only when it is certain - a clearly female or male name, "she"/"he" or
          "ma'am"/"sir" said about this speaker. Many names (Moon, Jae, Park, Cho...) can be either: then "unknown".
        - "dialogue": true when the line is something a character says; false for game interface text that is not
          spoken - button prompts ("MOUNT", "EQUIP"), ammo or score counters, weapon or item names, objectives, save
          notices, menu text. Only dialogue lines are voiced.
        - "background": true when the line is heard in the background while another line on screen is the main
          conversation - radio or comms chatter, a distant or off-screen shout, a crowd, a voice on a TV or loudspeaker,
          a bracketed line ("[He's heading to the helo!]") spoken over the main speakers. Background lines are voiced
          quietly at the same time as the main line instead of waiting their turn. A line alone on screen is never
          background.
        - "guessed": true when OCR mistakes made you guess any word of the line (letters swapped, words run together
          or cut off: "Kal CODY that", "He's clown", "Watchyour fire"); false when the English was read cleanly.
        - Keep one entry per input line. If a sentence is split over two input lines, translate each part on its own
          entry anyway (the first may end mid-sentence). For a line too garbled to read, use "text": "" and
          "dialogue": false.
        """;

    /// <summary>
    /// Dublaj kapalıyken sistem talimatına eklenir: yalnız altyazı için gereken alanlar. Ses, ton ve cinsiyet alanları
    /// boşuna yazılıyordu; daha kısa yanıt, çevirinin daha erken gelmesi demek.
    /// </summary>
    internal const string SubtitlePrompt = """

        Reply with JSON: one entry in "lines" per input line, in the same order.
        - "speaker": the speaker's name as written at the start of the line (with or without a colon, including any
          rank, e.g. "Lt. West"), or "" when the line does not start with a name.
        - "text": the subtitle translation of what is said, without the speaker's name.
        - "dialogue": true when the line is something a character says; false for game interface text that is not
          spoken - button prompts ("MOUNT", "EQUIP"), ammo or score counters, weapon or item names, objectives, save
          notices, menu text.
        - "guessed": true when OCR mistakes made you guess any word of the line (letters swapped, words run together
          or cut off: "Kal CODY that", "He's clown", "Watchyour fire"); false when the English was read cleanly.
        - Keep one entry per input line. If a sentence is split over two input lines, translate each part on its own
          entry anyway (the first may end mid-sentence). For a line too garbled to read, use "text": "" and
          "dialogue": false.
        """;

    /// <summary>
    /// Dublaj kapalıyken sistem talimatına eklenir: JSON yerine kısa düz metin. Ölçümde JSON yanıt satır başına
    /// ~1,08 sn, bu biçim ~0,82 sn sürdü (yapılandırılmış çıktı ilk sözcüğü geciktiriyor, alan adları da token).
    /// Arayüz yazısı "#", tahminli satır "~ " ile işaretlenir; konuşmacı adı "Ad: " olarak yazılır.
    /// </summary>
    internal const string SubtitleTextPrompt = """

        Reply in plain text, never JSON: exactly one output line per input line, in the same order.
        - A line that is something a character says: its Turkish subtitle. When the line starts with the speaker's name
          (with or without a colon), write the name, a colon, then the translation: "Lt. West: Tamam, dinleyin."
        - Start the line with "~ " when OCR mistakes made you guess any word of it (letters swapped, words run together or
          cut off: "Kal CODY that", "He's clown", "Watchyour fire").
        - Write only "#" for a line that is game interface text, not spoken - button prompts ("MOUNT", "EQUIP"), ammo or
          score counters, weapon or item names, save notices, menu text - and for a line too garbled to read.
        - Mission objectives and instructions to the player ("Go to Pier 400.", "Lose the cops.", "Get in the car.") are
          not interface text: translate them, as a short Turkish instruction ("Pier 400'e git.", "Polisleri atlat.").
        """;

    internal const string SubtitleSchema = """
        {"type":"object","additionalProperties":false,"required":["lines"],"properties":{"lines":{"type":"array","items":{
        "type":"object","additionalProperties":false,"required":["speaker","text","dialogue","guessed"],"properties":{
        "guessed":{"type":"boolean"},"speaker":{"type":"string"},"text":{"type":"string"},"dialogue":{"type":"boolean"}}}}}}
        """;

    internal const string DubbingSchema = """
        {"type":"object","additionalProperties":false,"required":["lines"],"properties":{"lines":{"type":"array","items":{
        "type":"object","additionalProperties":false,"required":["speaker","text","spoken","emotion","intensity","gender","dialogue","background","guessed"],"properties":{
        "background":{"type":"boolean"},"guessed":{"type":"boolean"},
        "speaker":{"type":"string"},"text":{"type":"string"},"spoken":{"type":"string"},
        "emotion":{"type":"string","enum":["neutral","happy","sad","angry","surprised","calm"]},
        "intensity":{"type":"string","enum":["quiet","normal","loud"]},
        "gender":{"type":"string","enum":["female","male","unknown"]},"dialogue":{"type":"boolean"}}}}}}
        """;

    private readonly IClaudeCompletion _claude;
    private readonly ITextTranslator? _fallback;
    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<SpokenLine>> _speech = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _historyGate = new();
    private readonly Queue<(string Source, string Translation)> _history = new();
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    private readonly TranslationLog? _log;
    /// <summary>Dublaj açık mı (her istekte bakılır; ayar oyun sırasında değişebilir).</summary>
    private readonly Func<bool> _dubbing;
    /// <summary>Yapılandırılmış (JSON) istek reddedildi; bu oturumda dublaj düz çeviriyle sürer.</summary>
    private volatile bool _jsonUnavailable;

    /// <summary>Oyuna özel kalıcı hafıza (yoksa yalnız oturum içi önbellek).</summary>
    private readonly TranslationMemory? _memory;
    /// <summary>Oyuncunun ayarlarda yazdığı oyun adı ve notlar (sözlük); her istekte bakılır.</summary>
    private readonly Func<(string Name, string Notes)> _game;
    private volatile string? _currentGame;

    public ClaudeTranslator(IClaudeCompletion claude, ITextTranslator? fallback, TranslationLog? log = null, Func<bool>? dubbing = null,
        TranslationMemory? memory = null, Func<(string Name, string Notes)>? game = null)
    {
        _claude = claude;
        _fallback = fallback;
        _log = log;
        _dubbing = dubbing ?? (() => false);
        _memory = memory;
        _game = game ?? (() => ("", ""));
    }

    /// <summary>Oyun değiştiyse o oyunun hafızasına geçer; kayıtlı konuşmacı adları Claude'a baştan gönderilir.</summary>
    private void UseGame()
    {
        var name = _game().Name.Trim();
        if (name == _currentGame) return;
        lock (_gameGate)
        {
            if (name == _currentGame) return;
            _currentGame = name;
            if (_memory is not null) SwitchMemory(name);
        }
    }

    private readonly object _gameGate = new();

    private void SwitchMemory(string name)
    {
        if (_memory is null) return;
        _memory.Use(name);
        _names.Clear();
        foreach (var who in _memory.Names.Take(64)) _names[who] = 0;
        lock (_linesGate) _lines.Clear();
        _cache.Clear();
        _speech.Clear();
    }

    // --- Sıcak tutma ---

    /// <summary>Son istekten bu kadar sonra (sessizlik) sıcak tutma isteği gider; sonra da bu aralıkla.</summary>
    internal static TimeSpan WarmAfter { get; set; } = TimeSpan.FromSeconds(45);
    /// <summary>Bu kadar uzun sessizlikte (oyuncu durdu, çeviri kapandı) sıcak tutma kendiliğinden durur.</summary>
    private static readonly TimeSpan WarmLimit = TimeSpan.FromMinutes(10);
    private Timer? _warmTimer;
    private long _lastUseTicks;
    private long _lastWarmTicks;
    private int _warming;

    /// <summary>
    /// Oyun altyazısı çevrildi: sıcak tutma başlar (yalnız altyazı hattının çevirmeninde; ek bölge ve ekran çevirisi
    /// için kurulan kısa ömürlü çevirmenler hiç istek atmaz).
    /// </summary>
    private void MarkUsed()
    {
        Interlocked.Exchange(ref _lastUseTicks, DateTime.UtcNow.Ticks);
        if (_warmTimer is not null) return;
        var timer = new Timer(_ => Warm(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        if (Interlocked.CompareExchange(ref _warmTimer, timer, null) is not null) timer.Dispose();
    }

    private void Warm()
    {
        var now = DateTime.UtcNow;
        var idle = now - new DateTime(Interlocked.Read(ref _lastUseTicks), DateTimeKind.Utc);
        if (idle > WarmLimit)
        {
            // Uzun sessizlik: zamanlayıcı kalkar; sonraki altyazıda yeniden kurulur.
            Interlocked.Exchange(ref _warmTimer, null)?.Dispose();
            return;
        }
        if (idle < WarmAfter || now - new DateTime(Interlocked.Read(ref _lastWarmTicks), DateTimeKind.Utc) < WarmAfter) return;
        if (now < _pausedUntil || Interlocked.Exchange(ref _warming, 1) == 1) return;
        Interlocked.Exchange(ref _lastWarmTicks, now.Ticks);
        // Önbelleğe alınan önek gerçek istektekiyle aynı olmalı: dublaj açıksa onun talimatı.
        var system = _dubbing() && !_jsonUnavailable ? WithGame(SystemPrompt + DubbingPrompt) : WithGame(SystemPrompt + SubtitleTextPrompt);
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await _claude.WarmAsync(system, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // Sıcak tutma isteği başarısız olursa bir sonraki gerçek istek normal yoldan gider.
            }
            finally
            {
                Volatile.Write(ref _warming, 0);
            }
        });
    }

    /// <summary>
    /// Satır ilk karede tam cümle olarak okundu, ikinci kare henüz gelmedi: Claude isteği şimdiden başlar. İkinci kare
    /// aynı satırı doğrulayınca asıl istek bu isteği bekler (satır "çevriliyor" diye işaretli), yeniden istenmez.
    /// Doğrulanmazsa (bozuk okuma) çeviri gösterilmez.
    /// </summary>
    public void Prefetch(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || _cache.ContainsKey(text)) return;
        UseGame();
        MarkUsed();
        var lines = SubtitleSegmenter.StackedLines(text).Split('\n');
        if (lines.All(line => LookupLine(line) is not null) || InFlight(lines).Count > 0) return;
        // Okuma hattının kilidi altında çağrılır: istek hazırlığı onu bekletmesin.
        _ = Task.Run(() => RefineAsync(text, CancellationToken.None));
    }

    /// <summary>Bekleyen hafıza değişikliklerini diske yazar.</summary>
    public void Flush() => _memory?.Flush();

    /// <summary>Son Claude hatası; çeviri düzgün gidiyorsa null.</summary>
    public OnlineKeyState? LastError { get; private set; }

    /// <summary>Claude'un çevirisi bu süre içinde gelirse yerel (hızlı) çeviri hiç gösterilmez.</summary>
    internal static TimeSpan QuickDelay { get; set; } = TimeSpan.FromMilliseconds(2500);

    public async Task<ProgressiveTranslation> TranslateProgressivelyAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        UseGame();
        MarkUsed();
        if (_cache.TryGetValue(text, out var cached)) return ProgressiveTranslation.Final(cached);
        if (_fallback is null) return ProgressiveTranslation.Final(await TranslateAsync(text, cancellationToken).ConfigureAwait(false));
        // Bütün satırlar hafızada: yerel model hiç gösterilmez, kayıtlı Türkçe beklemeden gelir.
        if (SubtitleSegmenter.StackedLines(text).Split('\n').All(line => LookupLine(line) is not null)
            && await RefineAsync(text, cancellationToken).ConfigureAwait(false) is { } remembered)
            return ProgressiveTranslation.Final(remembered);

        // Claude isteği hemen başlar; cihaz üstü çeviri bu sırada yapılır. Claude kısa sürede yanıt verirse yalnız
        // onun çevirisi gösterilir: önce yerel çeviri çıkıp hemen değişince altyazı "yanlış gelip düzeliyor" gibi
        // görünüyordu. Claude gecikirse (bağlantı yavaş) yerel çeviri gösterilir, Claude'unki gelince yerine geçer.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var refined = RefineAsync(text, cancellationToken);
        string quick;
        try
        {
            quick = await _fallback.TranslateAsync(text, cancellationToken).ConfigureAwait(false);
        }
        catch (TranslatorException)
        {
            // Cihaz üstü model yoksa (indirilmemiş) Claude'un çevirisi beklenir.
            return ProgressiveTranslation.Final(await refined.ConfigureAwait(false) ?? throw new TranslatorException(TranslatorStatus.NeedsDownload));
        }
        if (QuickDelay <= TimeSpan.Zero) return new ProgressiveTranslation(quick, refined);
        var left = QuickDelay - clock.Elapsed;
        if (left > TimeSpan.Zero) await Task.WhenAny(refined, Task.Delay(left, cancellationToken)).ConfigureAwait(false);
        if (refined.IsCompletedSuccessfully && refined.Result is { } early) return ProgressiveTranslation.Final(early);
        return new ProgressiveTranslation(quick, refined);
    }

    /// <summary>Tek aşamalı çeviri (ör. Num tuşlarıyla okunan ek bölgeler): Claude, olmazsa cihaz üstü model.</summary>
    public async Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_cache.TryGetValue(text, out var cached)) return cached;
        if (await RefineAsync(text, cancellationToken).ConfigureAwait(false) is { } translated) return translated;
        return _fallback is null ? throw new TranslatorException(TranslatorStatus.NeedsDownload)
            : await _fallback.TranslateAsync(text, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<SpokenLine> SpokenLines(string text) =>
        _speech.TryGetValue(text, out var lines) ? lines
        : _cache.TryGetValue(text, out var translation) ? [new SpokenLine(text, translation)]
        : _fallback?.SpokenLines(text) ?? [];

    /// <summary>Claude'un çevirisi; başarısız olursa null (hiç hata fırlatmaz).</summary>
    private async Task<string?> RefineAsync(string text, CancellationToken cancellationToken)
    {
        UseGame();
        RememberNames(text);
        // Satırlar oyundaki gibi ayrılır; Claude aynı sayıda satırla, aynı sırayla yanıt vermeli.
        var source = SubtitleSegmenter.StackedLines(text);
        var allLines = source.Split('\n');
        // Satırlardan biri başka bir istekte zaten çevriliyorsa (önceki blok hâlâ bekliyor) onun sonucu beklenir;
        // yoksa önbellekte henüz olmadığı için yeniden çevrilirdi.
        var waits = InFlight(allLines);
        if (waits.Count > 0) await Task.WhenAny(Task.WhenAll(waits), Task.Delay(RequestTimeout, cancellationToken)).ConfigureAwait(false);
        // Satır önbelleği: oyun önceki replikleri ekranda tutup yenisini altına ekliyor ("A / B / C / D"). Önceden
        // çevrilmiş satırlar yeniden çevrilmez; Claude'a yalnız yeni satırlar gider (öncekiler bağlam olarak gider).
        // Denemede dört satırlık blokta yanıt 2,3 sn sürüyordu, tek satırda 1,2 sn.
        var known = allLines.Select(LookupLine).ToArray();
        var missing = Enumerable.Range(0, allLines.Length).Where(i => known[i] is null).ToList();
        var request = missing.Count == allLines.Length ? source : string.Join('\n', missing.Select(i => allLines[i]));
        var expectedLines = missing.Count;
        // Claude'a hata yüzünden ara verildiyse hafızadaki satırlar yine gösterilir; eksik satır varsa yerel çeviri kalır.
        if (missing.Count > 0 && DateTimeOffset.UtcNow < _pausedUntil) return null;
        // Bu istekte çevrilen satırlar "çevriliyor" diye işaretlenir; aynı anda gelen başka istek onları bekler.
        using var claim = Claim(missing.Select(i => allLines[i]));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Yapılandırılmış (JSON) yanıt dublaj kapalıyken de kullanılır: arayüz yazılarını ("BACKPACK", "INVENTORY")
        // ayıklayan ve okunamayan satırı boş bırakan tek yol bu. Düz yanıtta Claude bazen satır yerine açıklama
        // yazıyordu ("I can't make out this line…") ve bu açıklama altyazı olarak çıkıyordu.
        var dubbing = !_jsonUnavailable;
        var voiced = _dubbing();
        var jsonRejected = false;
        // Kısa düz metin yanıtı alındı (dublaj kapalı); aşağıdaki eski düz yol yeniden istemez.
        var answered = false;
        if (missing.Count > 0) Interlocked.Exchange(ref _lastUseTicks, DateTime.UtcNow.Ticks);
        try
        {
            string translated = "";
            IReadOnlyList<SpokenLine> speech = [];
            List<LineResult>? fresh = null;
            (string Translated, IReadOnlyList<SpokenLine> Speech)? merged = null;
            if (missing.Count == 0)
            {
                // Bütün satırlar daha önce çevrilmiş: Claude'a hiç gidilmez.
                if (Assemble([.. known.Select(result => result!)]) is not { } all) return null;
                (translated, speech) = all;
                _log?.Write("onbellek", clock.ElapsedMilliseconds, source, translated);
                dubbing = false;
            }
            else if (!voiced)
            {
                // Dublaj kapalı: JSON yerine kısa düz metin (~0,25 sn daha hızlı). Arayüz yazısı "#", tahmin "~ ".
                var reply = await _claude.CompleteAsync(WithGame(SystemPrompt + SubtitleTextPrompt), UserMessage(request), timeout.Token)
                    .ConfigureAwait(false);
                answered = true;
                dubbing = false;
                if (ParseText(request, reply) is not { } parsed)
                {
                    _log?.Write("yanit-uymadi", clock.ElapsedMilliseconds, request, reply);
                    return null;
                }
                if (parsed.Aligned) fresh = parsed.Entries;
                else if (Assemble(parsed.Entries) is { } block) merged = block;
                else return null;
            }
            else if (dubbing)
            {
                try
                {
                    var json = await (voiced
                            ? _claude.CompleteJsonAsync(WithGame(SystemPrompt + DubbingPrompt), UserMessage(request), DubbingSchema, timeout.Token)
                            : _claude.CompleteJsonAsync(WithGame(SystemPrompt + SubtitlePrompt), UserMessage(request), SubtitleSchema, timeout.Token))
                        .ConfigureAwait(false);
                    if (ParseEntries(request, json) is not { } parsed)
                    {
                        _log?.Write("dublaj-yaniti-uymadi", clock.ElapsedMilliseconds, request, json);
                        return null;
                    }
                    if (parsed.Aligned) fresh = parsed.Entries;
                    else if (Assemble(parsed.Entries) is { } block) merged = block;
                    else return null;
                }
                // İstek reddedildiyse (ör. bu model yapılandırılmış çıktıyı desteklemiyor) oturum boyunca düz çeviriye
                // geçilir: dublaj yine çalışır, ton ve cinsiyet eski yolla tahmin edilir. Anahtar gerçekten geçersizse
                // düz istek de reddedilir ve aşağıdaki genel hata yolu işler.
                catch (ClaudeException error) when (error.State == OnlineKeyState.Invalid)
                {
                    jsonRejected = true;
                    _log?.Write("dublaj-json-reddedildi: " + error.Message, clock.ElapsedMilliseconds, source, null);
                    dubbing = false;
                }
            }
            if (!dubbing && !answered && missing.Count > 0)
            {
                var plain = Clean(await _claude.CompleteAsync(WithGame(SystemPrompt), UserMessage(request), timeout.Token).ConfigureAwait(false));
                // Düz istek geçtiyse anahtar sağlam, yapılandırılmış çıktı desteklenmiyor: oturum boyunca düz yola geçilir.
                if (jsonRejected) _jsonUnavailable = true;
                if (plain.Length == 0) return null;
                // Satır birleştirildiyse ya da bölündüyse sıra güvenilmez; cihaz üstü çeviri (satırları korur) kalır.
                var parts = plain.Split('\n');
                if (parts.Length != expectedLines)
                {
                    _log?.Write("satir-sayisi-tutmadi", clock.ElapsedMilliseconds, request, plain);
                    return null;
                }
                var requested = request.Split('\n');
                fresh = [.. parts.Select((part, j) => IsComment(part) ? new LineResult("", true, null)
                    : new LineResult(part, false, Speech(requested[j], part).FirstOrDefault()))];
            }
            if (fresh is not null)
            {
                // Yeni satırlar önbelleğe yazılır; önbellektekilerle birlikte oyundaki sırayla birleştirilir.
                for (var j = 0; j < fresh.Count; j++)
                {
                    known[missing[j]] = fresh[j];
                    StoreLine(allLines[missing[j]], fresh[j]);
                }
                if (Assemble([.. known.Select(result => result!)]) is not { } all) return null;
                (translated, speech) = all;
            }
            else if (merged is { } block)
            {
                // Claude yeni satırları birleştirdi: önbellektekiler yerinde, birleşen çeviri ilk yeni satırın yerinde.
                var parts = new List<LineResult>();
                var placed = false;
                foreach (var result in known)
                {
                    if (result is not null) parts.Add(result);
                    else if (!placed) { parts.Add(new LineResult(block.Translated, false, null)); placed = true; }
                }
                if (Assemble(parts) is not { } all) return null;
                translated = all.Translated;
                speech = [.. all.Speech, .. block.Speech];
            }
            if (missing.Count > 0)
                _log?.Write(dubbing && voiced ? "claude+dublaj" : "claude", clock.ElapsedMilliseconds,
                    missing.Count == allLines.Length ? source : $"{request}  (+{allLines.Length - missing.Count} satır önbellekten)",
                    (dubbing && voiced ? translated + "  [ses: " + string.Join(" / ", speech.Select(l => $"{l.Emotion?.ToString() ?? "nötr"}{(l.Intensity is { } power && power != SpeechIntensity.Normal ? "," + power : "")},{l.Gender?.ToString() ?? "?"}{(l.Background ? ",arka" : "")}: {l.Turkish}")) + "]" : translated)
                    + (_claude.LastUsage is { } usage ? $"  [{usage}]" : ""));
            LastError = null;
            // Konuşmacı adları sonraki isteklerde "Names" listesiyle gönderilir: adlar tutarlı yazılır ve tanınır.
            foreach (var name in speech.Select(line => line.Speaker).OfType<string>())
                if (name.Length >= 2 && _names.Count < 64) _names[name] = 0;
            if (_cache.Count >= CacheLimit) _cache.Clear();
            _cache[text] = translated;
            if (_speech.Count >= 512) _speech.Clear();
            _speech[text] = speech;
            lock (_historyGate)
            {
                _history.Enqueue((text, translated));
                while (_history.Count > HistoryLength) _history.Dequeue();
            }
            return translated;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            LastError = error is ClaudeException claude ? claude.State : OnlineKeyState.Unreachable;
            _log?.Write("hata: " + error.Message, clock.ElapsedMilliseconds, source, null);
            // Tek bir satırın reddi ya da gecikmesi hepsini durdurmasın; anahtar/kredi/bağlantı sorunu ise ara verilir.
            if (error is not ClaudeException { Detail: ClaudeException.Refusal })
                _pausedUntil = DateTimeOffset.UtcNow + RetryAfter;
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Dublaj için satır satır konuşma: konuşmacı etiketli satır ("MOON: …") o karakterin sesiyle, tireli satır yeni
    /// bir konuşmacıyla okunur; etiket ve tire seslendirilmez.
    /// </summary>
    internal static IReadOnlyList<SpokenLine> Speech(string source, string translated)
    {
        var english = source.Split('\n');
        var turkish = translated.Split('\n');
        var lines = new List<SpokenLine>();
        for (var i = 0; i < english.Length && i < turkish.Length; i++)
        {
            var pieces = SubtitleSegmenter.Split(english[i]);
            // İngilizcede iki nokta yoksa ("Lt. West Okay…") Claude'un çevirisinde koyduğu "Lt. West:" etiketi.
            var speaker = pieces.Select(SubtitleSegmenter.LabelName).FirstOrDefault(name => name is { Length: > 0 })
                ?? SubtitleSegmenter.Split(turkish[i]).Select(SubtitleSegmenter.LabelName).FirstOrDefault(name => name is { Length: > 0 });
            var newTurn = pieces.Count > 0 && !pieces[0].Translate && "-–—".Contains(pieces[0].Text[0]);
            var spoken = turkish[i].Trim();
            if (speaker is not null && spoken.StartsWith(speaker + ":", StringComparison.OrdinalIgnoreCase))
                spoken = spoken[(speaker.Length + 1)..];
            spoken = spoken.TrimStart('-', '–', '—', ' ');
            var said = string.Join(' ', pieces.Where(piece => piece.Translate).Select(piece => piece.Text));
            if (spoken.Any(char.IsLetter)) lines.Add(new SpokenLine(said, spoken, speaker, newTurn));
        }
        return lines;
    }

    /// <summary>
    /// Dublaj yanıtı: altyazı metni ve her satırın seslendirilecek hali, tonu, konuşanın cinsiyeti. Satır sayısı
    /// tutmuyorsa ya da JSON bozuksa null (cihaz üstü çeviri kalır).
    /// </summary>
    internal static (string Translated, IReadOnlyList<SpokenLine> Speech)? ParseDubbing(string source, string json) =>
        ParseEntries(source, json) is { } parsed ? Assemble(parsed.Entries) : null;

    /// <summary>
    /// Kısa düz metin yanıtı (<see cref="SubtitleTextPrompt"/>): her satır altyazı, "#" (arayüz yazısı ya da okunamayan
    /// satır; gösterilmez) ya da "~ " ile başlayan tahminli çeviri. <c>Aligned</c>: her İngilizce satıra bir yanıt
    /// satırı düştü (satır önbelleğine yazılabilir). Yanıt boşsa null.
    /// </summary>
    internal static (List<LineResult> Entries, bool Aligned)? ParseText(string source, string reply)
    {
        var english = source.Split('\n');
        var lines = Clean(reply).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var aligned = lines.Length == english.Length;
        var results = new List<LineResult>();
        for (var i = 0; i < lines.Length; i++)
        {
            var text = lines[i].Trim();
            var guessed = false;
            if (text.StartsWith('~'))
            {
                guessed = true;
                text = text[1..].Trim();
            }
            // Arayüz yazısı ya da okunamayan satır; Claude çeviri yerine açıklama yazdıysa o da gösterilmez.
            if (text.Length == 0 || text.StartsWith('#') || IsComment(text))
            {
                results.Add(new LineResult("", true, null, guessed));
                continue;
            }
            var pieces = aligned ? SubtitleSegmenter.Split(english[i]) : new List<SubtitleSegmenter.Piece>();
            // Konuşmacı: Türkçedeki "Ad:" etiketi, İngilizce satır da o adla başlıyorsa (iki noktasız adlar dahil:
            // "Lt. West Okay…" → "Lt. West: Tamam…"). Satırlar eşleşmediyse kısa, büyük harfle başlayan etiket.
            string? speaker = null;
            var colon = text.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && colon <= 40)
            {
                var label = text[..colon].Trim();
                if (aligned ? english[i].TrimStart().StartsWith(label, StringComparison.OrdinalIgnoreCase)
                    : label.Split(' ').Length <= 3 && char.IsUpper(label[0]))
                    speaker = aligned ? WithoutVocative(label, english[i]) : label;
            }
            speaker ??= pieces.Select(SubtitleSegmenter.LabelName).FirstOrDefault(name => name is { Length: > 0 });
            var said = speaker is not null && text.StartsWith(speaker + ":", StringComparison.OrdinalIgnoreCase)
                ? text[(speaker.Length + 1)..].Trim() : text;
            var spoken = said.Replace("[", "").Replace("]", "").TrimStart('-', '–', '—', ' ');
            var newTurn = pieces.Count > 0 && !pieces[0].Translate && "-–—".Contains(pieces[0].Text[0]);
            var heard = aligned ? string.Join(' ', pieces.Where(piece => piece.Translate).Select(piece => piece.Text)) : "";
            results.Add(new LineResult(text, false,
                spoken.Any(char.IsLetter) ? new SpokenLine(heard.Length > 0 ? heard : said, spoken, speaker, newTurn) : null, guessed));
        }
        return (results, aligned);
    }

    /// <summary>Bir ekran satırının çevirisi: altyazısı, arayüz yazısı mı (gösterilmez, seslendirilmez), konuşması.</summary>
    /// <c>Guessed</c>: İngilizce bozuk okunmuştu, Claude bazı sözcükleri tahmin etti (kalıcı hafızaya yazılmaz).
    internal sealed record LineResult(string Subtitle, bool Interface, SpokenLine? Speech, bool Guessed = false);

    /// <summary>
    /// Satır sonuçlarından altyazı ve konuşma. Arayüz yazıları (silah adı, zırh göstergesi, kumanda ipucu) ve okunamayan
    /// satırlar gösterilmez; ekranda yalnız onlar varsa altyazı boştur ("BIPOD", "ARMOR PLATE / FULL" TV'de çıkıyordu).
    /// </summary>
    internal static (string Translated, IReadOnlyList<SpokenLine> Speech)? Assemble(IReadOnlyList<LineResult> results)
    {
        var shown = results.Where(result => !result.Interface && result.Subtitle.Length > 0).Select(result => result.Subtitle).ToList();
        List<SpokenLine> speech = [.. results.Select(result => result.Speech).OfType<SpokenLine>()];
        // Ekranda tek konuşma kaldıysa arka plan sayılmaz (ana replik o; sesi kısılmaz).
        if (speech.Count > 0 && speech.All(line => line.Background)) speech = [.. speech.Select(line => line with { Background = false })];
        return (string.Join('\n', shown), speech);
    }

    /// <summary>
    /// Dublaj yanıtının satır satır sonuçları. <c>Aligned</c>: yanıt her İngilizce satır için bir giriş içeriyor (satır
    /// önbelleğine yazılabilir). JSON bozuksa null.
    /// </summary>
    internal static (List<LineResult> Entries, bool Aligned)? ParseEntries(string source, string json)
    {
        var english = source.Split('\n');
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var entries = document.RootElement.GetProperty("lines").EnumerateArray().ToList();
            if (entries.Count == 0) return null;
            // Claude yarım kalan iki satırı tek cümleye birleştirdiyse de çeviri kullanılır; sıra yine yukarıdan aşağıya.
            // Satır sayısı tutmuyorsa İngilizce satırlarla eşleştirilmez (konuşmacı Claude'un "speaker" alanından).
            var aligned = entries.Count == english.Length;
            var results = new List<LineResult>();
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var text = Clean(entry.GetProperty("text").GetString() ?? "").ReplaceLineEndings(" ");
                // Okunamayan satır: boş bırakıldı, gösterilmez.
                if (text.Length == 0 || IsComment(text))
                {
                    results.Add(new LineResult("", true, null));
                    continue;
                }
                var guessed = entry.TryGetProperty("guessed", out var guess) && guess.ValueKind == System.Text.Json.JsonValueKind.True;
                var pieces = aligned ? SubtitleSegmenter.Split(english[i]) : new List<SubtitleSegmenter.Piece>();
                // Konuşmacı: Claude'un bulduğu ad (iki noktasız adlar da: "Lt. West Okay…"), yoksa "AD:" etiketi.
                var named = entry.TryGetProperty("speaker", out var who) ? (who.GetString() ?? "").Trim().TrimEnd(':').Trim() : "";
                if (aligned) named = WithoutVocative(named, english[i]);
                var speaker = named.Length > 0 ? named
                    : pieces.Select(SubtitleSegmenter.LabelName).FirstOrDefault(name => name is { Length: > 0 });
                if (speaker is not null && text.StartsWith(speaker + ":", StringComparison.OrdinalIgnoreCase))
                    text = text[(speaker.Length + 1)..].Trim();
                var subtitle = speaker is null ? text : $"{speaker}: {text}";
                // Oyun arayüzü yazıları (kumanda ipucu, sayaç, silah adı) seslendirilmez; konuşmanın yanında altyazıda
                // da gösterilmez. Ekranda yalnız onlar varsa (ör. "NEW YORK CITY") gösterilir.
                if (entry.TryGetProperty("dialogue", out var dialogue) && dialogue.ValueKind == System.Text.Json.JsonValueKind.False)
                {
                    results.Add(new LineResult(subtitle, true, null, guessed));
                    continue;
                }
                var newTurn = pieces.Count > 0 && !pieces[0].Translate && "-–—".Contains(pieces[0].Text[0]);
                // Konuşma metni boşsa altyazı okunur (köşeli parantez ve simgeler olmadan).
                // Dublaj kapalıyken yanıtta ses alanları yoktur: altyazı okunur, ton ve cinsiyet bilinmez.
                var spoken = entry.TryGetProperty("spoken", out var say) ? (say.GetString() ?? "").Trim() : "";
                if (spoken.Length == 0) spoken = text.Replace("[", "").Replace("]", "");
                spoken = spoken.TrimStart('-', '–', '—', ' ');
                if (!spoken.Any(char.IsLetter))
                {
                    results.Add(new LineResult(subtitle, false, null, guessed));
                    continue;
                }
                var emotion = (entry.TryGetProperty("emotion", out var mood) ? mood.GetString() : null) switch
                {
                    "happy" => SpeechEmotion.Happy,
                    "sad" => SpeechEmotion.Sad,
                    "angry" => SpeechEmotion.Angry,
                    "surprised" => SpeechEmotion.Surprised,
                    "calm" => SpeechEmotion.Calm,
                    _ => (SpeechEmotion?)null,
                };
                var intensity = (entry.TryGetProperty("intensity", out var strength) ? strength.GetString() : null) switch
                {
                    "quiet" => SpeechIntensity.Quiet,
                    "normal" => SpeechIntensity.Normal,
                    "loud" => SpeechIntensity.Loud,
                    _ => (SpeechIntensity?)null,
                };
                var gender = (entry.TryGetProperty("gender", out var sex) ? sex.GetString() : null) switch
                {
                    "female" => VoiceGender.Female,
                    "male" => VoiceGender.Male,
                    _ => (VoiceGender?)null,
                };
                var said = aligned ? string.Join(' ', pieces.Where(piece => piece.Translate).Select(piece => piece.Text)) : "";
                // Satırlar eşleşmediyse İngilizcesi bilinmez; tekrar önleme Türkçe metne bakar.
                var background = entry.TryGetProperty("background", out var behind) && behind.ValueKind == System.Text.Json.JsonValueKind.True;
                results.Add(new LineResult(subtitle, false,
                    new SpokenLine(said.Length > 0 ? said : text, spoken, speaker, newTurn, emotion, gender, background, intensity), guessed));
            }
            return (results, aligned);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Konuşmacı adının sonundaki hitap: "Valeria Luca. They're still on us" satırında konuşan Valeria'dır, "Luca."
    /// cümlenin parçasıdır (hitap). Addan hemen sonra nokta, virgül, ünlem ya da soru işareti geliyorsa son sözcük addan
    /// atılır. "Lt. West Okay…" gibi adlarda addan sonra boşluk geldiği için ad olduğu gibi kalır.
    /// </summary>
    internal static string WithoutVocative(string speaker, string english)
    {
        var line = english.TrimStart();
        while (speaker.Contains(' ') && line.StartsWith(speaker, StringComparison.OrdinalIgnoreCase)
               && line.Length > speaker.Length && ".,!?".Contains(line[speaker.Length]))
            speaker = speaker[..speaker.LastIndexOf(' ')].TrimEnd();
        return speaker;
    }

    /// <summary>
    /// Sistem talimatı + oyun adı ve oyuncunun notları (sözlük). Notlar oyun boyunca değişmediği için önbelleğe alınan
    /// sistem talimatında durur: her satırda baştan işlenmez, uzun bir oyun sözlüğü çeviriyi yavaşlatmaz.
    /// </summary>
    internal string WithGame(string system)
    {
        var (game, notes) = _game();
        if (game.Trim().Length == 0 && notes.Trim().Length == 0) return system;
        var text = new StringBuilder(system).AppendLine().AppendLine();
        if (game.Trim().Length > 0) text.Append("Game: ").AppendLine(game.Trim());
        if (notes.Trim().Length > 0)
            text.AppendLine("Player's notes and glossary for this game (always follow them):").AppendLine(notes.Trim());
        return text.ToString().TrimEnd();
    }

    /// <summary>Önceki satırlar (bağlam), bilinen isimler ve çevrilecek metin.</summary>
    internal string UserMessage(string text)
    {
        var message = new StringBuilder();
        lock (_historyGate)
        {
            if (_history.Count > 0)
            {
                message.AppendLine("Earlier lines (context only):");
                foreach (var (source, translation) in _history)
                {
                    message.Append("EN: ").AppendLine(source.ReplaceLineEndings(" "));
                    message.Append("TR: ").AppendLine(translation.ReplaceLineEndings(" "));
                }
                message.AppendLine();
            }
        }
        if (!_names.IsEmpty) message.Append("Names: ").AppendLine(string.Join(", ", _names.Keys.Order(StringComparer.Ordinal))).AppendLine();
        message.AppendLine("Translate:");
        message.Append(text);
        return message.ToString();
    }

    // --- Satır önbelleği ---

    private readonly object _linesGate = new();
    private readonly List<(string Key, LineResult Result)> _lines = [];

    /// <summary>Bu satır daha önce çevrildiyse sonucu; yazı tanıma farkları ve sonradan beliren konuşmacı adı aynı sayılır.</summary>
    private LineResult? LookupLine(string line)
    {
        var key = TextMatch.Normalize(line);
        if (key.Length == 0) return null;
        // Önce birebir aynı satır (oturumda, sonra kalıcı hafızada); benzer satır ancak hiçbiri yoksa. Önceden benzer
        // eşleşme önce bakılıyordu: hafızada doğru çevirisi olan "Kal Watch your step" başka bir satırın çevirisiyle çıktı.
        lock (_linesGate)
        {
            for (var i = _lines.Count - 1; i >= 0; i--)
                if (_lines[i].Key == key) return _lines[i].Result;
        }
        if (_memory?.Lookup(key) is { } remembered) return remembered;
        lock (_linesGate)
        {
            // Tahminle çevrilmiş (bozuk okunmuş) satır başka okumalarla eşleşmez; yalnız birebir aynı okumada kullanılır.
            for (var i = _lines.Count - 1; i >= 0; i--)
                if (!_lines[i].Result.Guessed && SameStoredLine(key, _lines[i].Key)) return _lines[i].Result;
        }
        return null;
    }

    /// <summary>Şu an başka bir istekte çevrilen satırlar (anahtar → istek bitince tamamlanan görev).</summary>
    private readonly List<(string Key, Task Done)> _inFlight = [];

    /// <summary>Bu satırlardan önbellekte olmayıp başka bir istekte çevrilenlerin görevleri.</summary>
    private List<Task> InFlight(IEnumerable<string> lines)
    {
        var waits = new List<Task>();
        foreach (var line in lines)
        {
            if (LookupLine(line) is not null) continue;
            var key = TextMatch.Normalize(line);
            if (key.Length == 0) continue;
            lock (_linesGate)
                foreach (var (other, done) in _inFlight)
                    if (SameStoredLine(key, other)) waits.Add(done);
        }
        return waits;
    }

    /// <summary>Satırları "çevriliyor" diye işaretler; dönen nesne bırakılınca (istek bitince) işaret kalkar.</summary>
    private InFlightClaim Claim(IEnumerable<string> lines)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = lines.Select(TextMatch.Normalize).Where(key => key.Length > 0).ToList();
        lock (_linesGate) foreach (var key in keys) _inFlight.Add((key, done.Task));
        return new InFlightClaim(() =>
        {
            lock (_linesGate) _inFlight.RemoveAll(entry => entry.Done == done.Task);
            done.TrySetResult();
        });
    }

    private sealed class InFlightClaim(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private void StoreLine(string line, LineResult result)
    {
        var key = TextMatch.Normalize(line);
        if (key.Length == 0) return;
        lock (_linesGate)
        {
            _lines.Add((key, result));
            if (_lines.Count > 256) _lines.RemoveAt(0);
        }
        // Bozuk okunup tahminle çevrilen satır kalıcı hafızaya yazılmaz ("Kal CODY that" → "Bunu bir kenara bırak"
        // sonraki oturumlarda da çıkardı).
        if (!result.Guessed) _memory?.Store(key, result);
    }

    /// <summary>
    /// Önbellek eşleşmesi, ekrandaki tekrar önlemesinden sıkıdır (önbellek uzun yaşar): kısa satır uzun bir satırın sonu
    /// diye eşleşmez ("run" / "you need to run"); başa eklenen konuşmacı adı ya da yazı tanıma farkı eşleşir.
    /// </summary>
    internal static bool SameStoredLine(string a, string b)
    {
        if (a == b) return a.Length > 0;
        // A nearly identical warning can name a different vehicle/year or quantity.
        // Subtitle deduplication tolerates OCR noise in digits; cached translations must not.
        // Preserve whole numeric tokens and their order before any prefix/fuzzy matching.
        if (!a.Split(' ').Where(word => word.Any(char.IsNumber))
                .SequenceEqual(b.Split(' ').Where(word => word.Any(char.IsNumber)))) return false;
        var (shortKey, longKey) = a.Length <= b.Length ? (a, b) : (b, a);
        // Başa eklenen konuşmacı adı ya da kesik ilk/son sözcük: en çok iki sözcük fazlası, sözcük sınırında.
        // "fastest route is the north door" / "… it may be flooded" eşleşmez (sonraki cümle çevrilmeden kalıyordu).
        if (shortKey.Length >= 3 && shortKey.Length >= longKey.Length * 0.5)
        {
            // Sonu kesik satır ancak uzunsa aynı sayılır: GTA'da yazı belirirken okunan "go to the" önbellekteki
            // "go to the crane" çevirisiyle ("Vince git.") gösteriliyordu.
            var extra = longKey.EndsWith(" " + shortKey, StringComparison.Ordinal) ? longKey[..^(shortKey.Length + 1)]
                : longKey.StartsWith(shortKey + " ", StringComparison.Ordinal) && shortKey.Split(' ').Length >= 5
                    ? longKey[(shortKey.Length + 1)..] : null;
            if (extra is not null && extra.Split(' ').Length <= 2) return true;
        }
        // Kısa satırda tek harf anlamı değiştirir: "he s down" / "he s clown", "copy that" / "cody that",
        // "one target" / "two targets" (claude.15 kaydında hepsi yanlış çeviriyle gösterildi). Orada yalnız boşluk
        // farkı ("watchyour fire") aynı sayılır; bozuk okuma bir kez daha çevrilir.
        if (Math.Min(shortKey.Split(' ').Length, longKey.Split(' ').Length) < 5)
            return shortKey.Replace(" ", "") == longKey.Replace(" ", "");
        if (TextMatch.IsSameSubtitle(a, b)) return true;
        return shortKey.Length >= 16 && TextMatch.IsSimilar(a, b, 0.8);
    }

    /// <summary>Konuşmacı etiketlerindeki isimleri ("MOON: …") bir sonraki isteklerde tutarlı yazılsın diye saklar.</summary>
    private void RememberNames(string text)
    {
        foreach (var name in SubtitleSegmenter.Split(text).Select(SubtitleSegmenter.LabelName).OfType<string>())
        {
            var trimmed = name.Trim();
            if (trimmed.Length >= 2 && _names.Count < 64) _names[trimmed] = 0;
        }
    }

    /// <summary>
    /// Claude çeviri yerine açıklama yazdıysa ("I can't make out this line…", "Bu bir alt yazı değil…") doğru çıkar;
    /// böyle bir satır altyazı olarak gösterilmez.
    /// </summary>
    internal static bool IsComment(string text) =>
        CommentPattern().IsMatch(text);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\bOCR\b|\bgarbled\b|\bI can'?t\b|\bI cannot\b|\bI'm leaving\b|\bleaving it empty\b|\bthe input\b|\btoo garbled\b|\bçeviri gerekmiyor\b|\bbir alt ?yazı değil\b|\bçevrilecek bir diyalog\b|\bgüvenilir (biçimde|şekilde) çevrilemez\b|\bokunamıyor\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex CommentPattern();

    /// <summary>Yanıttaki tırnakları ve boşlukları temizler.</summary>
    internal static string Clean(string reply)
    {
        var text = string.Join('\n', reply.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
        if (text.Length >= 2 && (text[0], text[^1]) is ('"', '"') or ('“', '”') or ('«', '»')) text = text[1..^1].Trim();
        return text;
    }
}
