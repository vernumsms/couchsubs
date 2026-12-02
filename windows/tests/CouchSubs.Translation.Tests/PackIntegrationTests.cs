// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CouchSubs.Core;
using CouchSubs.Core.Dubbing;
using Xunit.Abstractions;

namespace CouchSubs.Translation.Tests;

public class PackIntegrationTests(ITestOutputHelper output)
{
    private sealed record Vector(string input, string canon, string key);
    private static string Folder([CallerFilePath] string source = "") => Path.GetDirectoryName(source)!;
    private static readonly Lazy<ReadySubtitlePack> RealPack = new(() => ReadySubtitlePack.Load(RealFiles()));

    private static (string Path, string Sha256)[] RealFiles()
    {
        var folder = Path.GetFullPath(Path.Combine(Folder(), "../../src/CouchSubs.App/Assets/GamePacks"));
        return [
            (Path.Combine(folder, "gta-6.json.gz"), "25e67628710f32a2406e3377acb63e512e662ce92883dc814f929193be5fe1b3"),
            (Path.Combine(folder, "pool-gta-6.json.gz"), "e29ea73678c593e0702208425ef1971011899a3c516ff5bb781e33eb2f93598b"),
            (Path.Combine(folder, "gta-6-compared.json.gz"), "06ca9069e8bc0f1de5376d6ca7dbab3b8b39abf6f076a12fe48891aac4919d54"),
            (Path.Combine(folder, "gta-6-dubbing-recovered.json.gz"), "e82a7f111eef622f64f0443fb90014255ec8dba18a84ba99c702c6f8a88dc80b"),
            (Path.Combine(folder, "gta-6-reviewed.json.gz"), "aa461757801bea18865555cc8f60f8b21d356bdb44b649f8dda4e23e26e11493"),
            (Path.Combine(folder, "gta-6-quality-reviewed.json.gz"), "f2b51e60eadf95ddf01d30ef1a22075a818d80bdff170b2a15513c63da050fb8"),
            (Path.Combine(folder, "gta-6-session-reviewed.json.gz"), "0ac3f2a06bca3d75b27b2eac1de5a929247d1f2313fad44cae6d9acdd9aa3dc6")];
    }

    [Fact]
    public void LatestReleaseIncludesTheFinalReviewedSubtitleOverlay()
    {
        var folder = Path.GetDirectoryName(RealFiles()[0].Path)!;
        var pack = ReadySubtitlePack.Load([.. RealFiles(),
            (Path.Combine(folder, "gta-6-full-audit-reviewed.json.gz"), "26daddcc42572a1a085d18550f216b82033766f3583fdeb011084e0402b7ff1f")]);
        Assert.Equal(818595, pack.Count);
        Assert.Equal("Teşekkürler.", pack.Find("Thank you."));
        Assert.Null(pack.Find("codex release missing sentence 928495138"));
    }

    [Fact]
    public void AndroidPackKeysMatchAllGoldenVectors()
    {
        var vectors = JsonSerializer.Deserialize<List<Vector>>(File.ReadAllText(Path.Combine(Folder(), "Fixtures/pack-golden-vectors.json")))!;
        Assert.Equal(15, vectors.Count);
        foreach (var vector in vectors)
        {
            Assert.Equal(vector.canon, PackKey.Canon(vector.input));
            Assert.Equal(vector.key, PackKey.Key(vector.input) ?? "");
        }
        Assert.Equal("a b", PackKey.Canon("A\ud800 B"));
        Assert.Equal("a b", PackKey.Canon("A<" + string.Concat(Enumerable.Repeat("😀", 40)) + ">B"));
    }

    [Fact]
    public void BundledFilesLoadAndLookupWithoutNetwork()
    {
        var watch = Stopwatch.StartNew();
        var pack = RealPack.Value;
        output.WriteLine($"Load (including any wait for shared fixture): {watch.ElapsedMilliseconds} ms");
        Assert.Equal(818106, pack.Count);
        Assert.Equal(151, pack.ExcludedCount);
        Assert.Equal("Teşekkürler.", pack.Find("Thank you."));
        Assert.Equal("Teşekkürler.", pack.Find("<b>THANK   YOU!</b>"));
        Assert.Null(pack.Find("codex pack integration missing sentence 928495138"));
        watch.Restart();
        for (var i = 0; i < 20000; i++) Assert.Equal("Teşekkürler.", pack.Find("Thank you."));
        output.WriteLine($"20,000 direct lookups: {watch.Elapsed.TotalMilliseconds:F1} ms; mean {watch.Elapsed.TotalMicroseconds / 20000:F2} µs");
    }

    [Fact]
    public void ChangedFileIsRejectedBeforeLoading()
    {
        var file = RealFiles()[0];
        Assert.Throws<InvalidDataException>(() => ReadySubtitlePack.Load([(file.Path, new string('0', 64))]));
    }

    [Fact]
    public async Task ReviewedSessionCanonicalLinesAndOnlyApprovedOcrAliasesUseLocalPack()
    {
        var files = RealFiles();
        var session = ReadySubtitlePack.Load([files[^1]]);
        Assert.Equal(24, session.Count);
        using var provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(files[^1].Path)!, "session-reviewed-source.json")));
        var rows = provenance.RootElement.GetProperty("reviewed").EnumerateArray().ToArray();
        Assert.Equal(8, rows.Length);
        Assert.Equal(16, rows.Sum(row => row.GetProperty("aliases").GetArrayLength()));
        var fallback = new TrackingTranslator();
        var translator = new PackFirstTranslator(RealPack.Value.Find, fallback);
        foreach (var row in rows)
        {
            var expected = row.GetProperty("turkish").GetString();
            var english = row.GetProperty("english").GetString()!;
            Assert.Equal(row.GetProperty("key").GetString(), PackKey.Key(english));
            Assert.Equal(expected, session.Find(english));
            Assert.Equal(expected, await translator.TranslateAsync(english));
            foreach (var alias in row.GetProperty("aliases").EnumerateArray())
            {
                var source = alias.GetProperty("english").GetString()!;
                Assert.Equal(alias.GetProperty("canon").GetString(), PackKey.Canon(source));
                Assert.Equal(alias.GetProperty("key").GetString(), PackKey.Key(source));
                translator.Prefetch(source);
                Assert.Equal(expected, session.Find(source));
                Assert.Equal(expected, await translator.TranslateAsync(source));
            }
        }
        Assert.Equal(0, fallback.Calls + fallback.Prefetches);
    }

    [Theory]
    [InlineData("Thanoou!")]
    [InlineData("Rescue Raul")]
    [InlineData("Don't rescue Rafa")]
    [InlineData("Rescue Rafa immediately")]
    [InlineData("Escape with Raul")]
    [InlineData("Don't escape with Rafa")]
    [InlineData("Don't play with me, kid, Escape with Rafa")]
    [InlineData("Give Rafa to Lucia")]
    [InlineData("Give Gustavo to Rafa")]
    [InlineData("Mr. Li? Please wake up.")]
    [InlineData("I am so fucking tired. They do know what a rest day is.")]
    [InlineData("Did I tell you I ran into Raul the other day, outside the gym?")]
    [InlineData("But skip to the part when you come in.")]
    [InlineData("But sKip'to the pail come in.")]
    [InlineData("Ohsno, Bait. take two!")]
    [InlineData("Oh no, wait. I'll take three!")]
    [InlineData("Butskiplto the.pqrt wheml come in. A completely unknown continuation.")]
    public void ReviewedSessionDoesNotMatchOtherNamesNegationsQuantitiesOrUnapprovedFragments(string source)
    {
        var session = ReadySubtitlePack.Load([RealFiles()[^1]]);
        var fallback = new TrackingTranslator();
        Assert.Null(session.Find(source));
        Assert.Null(new PackFirstTranslator(session.Find, fallback).ReadyTranslation(source));
        Assert.Equal(0, fallback.Calls + fallback.Prefetches);
    }

    [Fact]
    public void ReviewedSessionKeepsExplicitSpeakerAndWholeDialogue()
    {
        const string english = "I am so fucking tired. They don't know what a rest day is.";
        const string turkish = "Çok yoruldum, lan. Dinlenme günü nedir bilmiyorlar.";
        var translator = new PackFirstTranslator(RealPack.Value.Find, new TrackingTranslator());
        Assert.Equal("Lucia: " + turkish, translator.ReadyTranslation("Lucia: " + english));
        var spoken = Assert.Single(translator.SpokenLines("Lucia: " + english));
        Assert.Equal("Lucia", spoken.Speaker);
        Assert.Equal(english, spoken.English);
        Assert.Equal(turkish, spoken.Turkish);
    }

    [Fact]
    public void WakeupAliasCannotCaptureThePrecedingThankYouUtterance()
    {
        var session = ReadySubtitlePack.Load([RealFiles()[^1]]);
        Assert.Equal("Bay Ye? Lütfen uyanın.", session.Find("•Mr. Ye? Please vVåké up."));
        Assert.Null(session.Find("Thanoou!"));
        Assert.NotEqual("Bay Ye? Lütfen uyanın.", RealPack.Value.Find("Thanoou!"));
    }

    [Fact]
    public void FullComparisonChangesLoadWhileEarlierReviewsRemainProtected()
    {
        var folder = Path.GetDirectoryName(RealFiles()[0].Path)!;
        using var source = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "full-comparison-source.json")));
        var rows = source.RootElement.GetProperty("reviewed").EnumerateArray().ToArray();
        Assert.Equal(276, rows.Length);
        Assert.Equal(263, rows.Count(row => row.GetProperty("old").ValueKind == JsonValueKind.Null));
        foreach (var row in rows)
            Assert.Equal(row.GetProperty("turkish").GetString(), RealPack.Value.Find(row.GetProperty("english").GetString()!));
        // The model preferred a literal rendering; keep the contextual Turkish expression.
        Assert.Equal("Off... Bir bu eksikti.", RealPack.Value.Find("Ughh... Just what I needed."));
    }

    [Fact]
    public void RecoveredDubbingFragmentsHaveReviewedSubtitles()
    {
        var folder = Path.GetDirectoryName(RealFiles()[0].Path)!;
        using var source = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "dubbing-recovered-source.json")));
        var rows = source.RootElement.GetProperty("reviewed").EnumerateArray().ToArray();
        Assert.Equal(62, rows.Length);
        foreach (var row in rows)
            Assert.Equal(row.GetProperty("turkish").GetString(), RealPack.Value.Find(row.GetProperty("en").GetString()!));
        Assert.Equal("Bu kadar mı?", RealPack.Value.Find("That's it?"));
        Assert.Equal("Ekipte yani. Abi, biz... Bak...", RealPack.Value.Find("In the outfit. Man, we- look"));
        Assert.Equal("Hey! Sende bana ait bir şey var!", RealPack.Value.Find("Hey! You got somethin' that belongs to me!"));
        Assert.Equal("Bu helikopteri de mi satacaksın?", RealPack.Value.Find("You gonna sell this chopper, too?"));
    }

    [Fact]
    public void ReviewedCorrectionsWinWithoutImportingMisalignedOrAmbiguousTranslations()
    {
        var folder = Path.GetDirectoryName(RealFiles()[0].Path)!;
        using var source = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "console-reviewed-source.json")));
        var rows = source.RootElement.GetProperty("reviewed").EnumerateArray().ToArray();
        Assert.Equal(34, rows.Length);
        Assert.Equal(19, rows.Count(row => row.GetProperty("kind").GetString() == "addition"));
        foreach (var row in rows)
            Assert.Equal(row.GetProperty("turkish").GetString(), RealPack.Value.Find(row.GetProperty("english").GetString()!));

        Assert.Equal("Ödleğin teki.", RealPack.Value.Find("Soft-ass dude."));
        Assert.Equal("diva ortalığı silip süpürdü", RealPack.Value.Find("the diva left no crumbs"));
        // Yeni kaynakta başka cümlenin çevirisiyle eşleşmiş satır eski doğru sonucu korumalı.
        Assert.Equal("Evet, muhtemelen o yatta parti yapıyor, hayatını yaşıyorlardır,",
            RealPack.Value.Find("Yeah, how they're probably like back on that yacht, partying, living the life,"));
        // Bağlamı bilinmeyen çoklu çeviri adaylarından rastgele seçim yapılmaz.
        Assert.Equal("Çık! Çık! Çık dışarı!", RealPack.Value.Find("Get out! Get out! Get out!"));
        // Hatalı hizalanmış yeni bir parçanın paket sonucu olarak sunulmasını önler.
        Assert.Null(RealPack.Value.Find("to select a station, and press"));
    }

    [Fact]
    public void MixedSourceReviewLoadsWithCorrectKeysAndPreservesBetterBaselineTranslations()
    {
        var folder = Path.GetDirectoryName(RealFiles()[0].Path)!;
        using var source = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "quality-reviewed-source.json")));
        var rows = source.RootElement.GetProperty("reviewed").EnumerateArray().ToArray();
        Assert.Equal(299, rows.Length);
        Assert.Equal(214, rows.Count(row => row.GetProperty("kind").GetString() == "addition"));
        Assert.Equal(3, rows.Select(row => row.GetProperty("selectedSource").GetString()).Distinct().Count());
        foreach (var row in rows)
        {
            var english = row.GetProperty("english").GetString()!;
            Assert.Equal(row.GetProperty("key").GetString(), PackKey.Key(english));
            Assert.Equal(row.GetProperty("turkish").GetString(), RealPack.Value.Find(english));
        }

        Assert.Equal("Olay mı çıkarmaya çalışıyorsun?", RealPack.Value.Find("You trying to start shit?"));
        Assert.Equal("Gidelim. Rezillik bitti.", RealPack.Value.Find("Let's go. Shitshow's over."));
        Assert.Equal("20 Mermilik", RealPack.Value.Find("20 round"));
        Assert.Equal("30 Mermilik", RealPack.Value.Find("30 round"));
        Assert.Equal("Cephaneyi Tamamla", RealPack.Value.Find("BUY MAX AMMO"));
        Assert.Equal("Yolumdan çekil.", RealPack.Value.Find("Out of my way!"));

        // Alternatif kaynaklardaki saat, yer adı, bilardo ve eksik cümle hataları aktarılmamalı.
        Assert.Equal("12.00", RealPack.Value.Find("1200hrs"));
        Assert.Equal("0013 Maroon Key", RealPack.Value.Find("0013 maroon key"));
        Assert.Equal("8 Numara Deliğe Girdi", RealPack.Value.Find("8 ball pocketed"));
        Assert.Null(RealPack.Value.Find("to help spot cops and keep a low profile."));
        Assert.Null(RealPack.Value.Find("Go to the"));
    }

    [Fact]
    public async Task MixedSourceReadyHitWorksWithoutOnlineTranslation()
    {
        var fallback = new TrackingTranslator();
        var translator = new PackFirstTranslator(RealPack.Value.Find, fallback);
        Assert.Equal("Cephaneyi Tamamla", await translator.TranslateAsync("BUY MAX AMMO"));
        Assert.Equal("Yolumdan çekil.", await translator.TranslateAsync("Out of my way!"));
        Assert.Equal(0, fallback.Calls + fallback.Prefetches);
    }

    [Theory]
    [InlineData("Onlar∞∞", true)]
    [InlineData("Nişan almak için [KULLAN]", true)]
    [InlineData("Sonsuz cephane ∞", false)]
    [InlineData("Hayır hayır hayır hayır!", false)]
    [InlineData("Sherwin Boatworks", false)]
    public void QualityGateDoesNotRemoveLegitimateNamesRepetitionsOrSymbols(string text, bool rejected) =>
        Assert.Equal(rejected, ReadySubtitlePack.HasUnresolvedArtifact(text));

    private static PackFirstTranslator Translator(ITextTranslator fallback) => new(text => PackKey.Canon(text) switch
    {
        "thank you" => "Teşekkürler.",
        "hold the gate" => "Kapıyı tut.",
        "open the gate" => "Kapıyı aç.",
        "we have twenty seconds left" => "Yirmi saniyemiz kaldı.",
        "we have thirty seconds left" => "Otuz saniyemiz kaldı.",
        _ => null
    }, fallback);

    [Theory]
    [InlineData("How do.l: look")]
    [InlineData("How do I: look")]
    [InlineData("How do l: look")]
    [InlineData("Objective: look")]
    [InlineData("Note: look")]
    [InlineData("Shop owner says: look")]
    public void OcrSentenceFragmentsAndHeadingsAreNotInventedSpeakerNames(string source)
    {
        var fallback = new TrackingTranslator();
        var translator = new PackFirstTranslator(text => PackKey.Canon(text) == "look" ? "Bak." : null, fallback);
        // A false label made a noisy reread a new ready hit, replacing the correct subtitle.
        Assert.Null(translator.ReadyTranslation(source));
        Assert.Equal(0, fallback.Calls + fallback.Prefetches);
    }

    [Theory]
    [InlineData("Kolt & Associates")]
    [InlineData("CO Wilson")]
    [InlineData("J-Wang")]
    [InlineData("San4San")]
    [InlineData("Hostage taker")]
    [InlineData("FAP Guerilla")]
    [InlineData("Crowd member")]
    [InlineData("DJ TipDollaz")]
    [InlineData("Guardia member")]
    [InlineData("Sam the Bookie")]
    [InlineData("PTT Youngin")]
    [InlineData("Baggage staff")]
    [InlineData("San4San member")]
    [InlineData("PTT member")]
    [InlineData("Makeup artist")]
    [InlineData("Ground crew")]
    [InlineData("Shop owner")]
    [InlineData("M7 member")]
    public void FullTurnMatchingKeepsNamedGroupsAndRoles(string speaker)
    {
        var translator = new PackFirstTranslator(text => PackKey.Canon(text) == "hold the gate thank you"
            ? "Kapıyı tut. Teşekkürler." : null, new TrackingTranslator());
        Assert.Equal(speaker + ": Kapıyı tut. Teşekkürler.",
            translator.ReadyTranslation(speaker + ": Hold the gate. Thank you."));
    }

    [Theory]
    [InlineData("Raul:")]
    [InlineData("Raul: ")]
    [InlineData("Raul;")]
    [InlineData("Shop owner: ")]
    public void EmptySpeakerLabelDoesNotBecomeSpokenDialogue(string source)
    {
        var fallback = new TrackingTranslator();
        var translator = new PackFirstTranslator(text => PackKey.Canon(text) switch
        {
            "raul" => "Raul!",
            "shop owner" => "Dükkan sahibi!",
            "note" => "Not:",
            _ => null
        }, fallback);
        Assert.Null(translator.ReadyTranslation(source));
        Assert.Empty(translator.SpokenLines(source));
        Assert.Equal("Raul!", translator.ReadyTranslation("Raul!"));
        Assert.Equal("Not:", translator.ReadyTranslation("Note:"));
        Assert.Equal(0, fallback.Calls + fallback.Prefetches);
    }

    [Fact]
    public async Task ReadyHitSkipsPrefetchAndBothTranslationStages()
    {
        var fallback = new TrackingTranslator();
        var translator = Translator(fallback);
        translator.Prefetch("Thank you.");
        Assert.Equal("Teşekkürler.", await translator.TranslateAsync("THANK YOU!"));
        var result = await translator.TranslateProgressivelyAsync("Thank you.");
        Assert.Equal("Teşekkürler.", result.Quick);
        Assert.Null(await result.Refined);
        Assert.Equal(0, fallback.Calls + fallback.Prefetches);
        Assert.Equal("Teşekkürler.", Assert.Single(translator.SpokenLines("Thank you.")).Turkish);
    }

    [Fact]
    public async Task UnknownTextKeepsProgressiveFallbackAndPrefetch()
    {
        var fallback = new TrackingTranslator();
        var translator = Translator(fallback);
        translator.Prefetch("Unknown dialogue.");
        var result = await translator.TranslateProgressivelyAsync("Unknown dialogue.");
        Assert.Equal("Hızlı çeviri", result.Quick);
        Assert.Equal("İyileştirilmiş çeviri", await result.Refined);
        Assert.Equal(1, fallback.Calls);
        Assert.Equal(1, fallback.Prefetches);
    }

    [Fact]
    public void SpeakerAndMultipleLinesArePreservedAndPartialHitsAreRejected()
    {
        var translator = Translator(new TrackingTranslator());
        var source = "JASON: Thank you.\nLUCIA: Hold the gate.";
        Assert.Equal("JASON: Teşekkürler.\nLUCIA: Kapıyı tut.", translator.ReadyTranslation(source));
        Assert.Equal(["JASON", "LUCIA"], translator.SpokenLines(source).Select(x => x.Speaker));
        Assert.Null(translator.ReadyTranslation("Thank you. A totally unknown continuation."));
    }

    [Fact]
    public void CompleteLabeledUtteranceUsesReviewedFullTranslationBeforeFragments()
    {
        const string english = "Wait. I-I- I can explain.";
        var fallback = new TrackingTranslator();
        var translator = new PackFirstTranslator(text => PackKey.Canon(text) == PackKey.Canon(english) ? "Bekle. A-açıklayabilirim." : null, fallback);
        const string source = "JASON: Wait.\nI-I- I can explain.";
        Assert.Equal("JASON: Bekle. A-açıklayabilirim.", translator.ReadyTranslation(source));
        var spoken = Assert.Single(translator.SpokenLines(source));
        Assert.Equal(english, spoken.English);
        Assert.Equal("JASON", spoken.Speaker);
        Assert.Equal(0, fallback.Calls);
    }

    [Theory]
    [InlineData("Billy")]
    [InlineData("BILLY")]
    public void SpeakerLabelDoesNotBecomeANameAddressedByTheDialogue(string speaker)
    {
        const string english = "Still with me?";
        const string body = "Hâlâ benimle misin?";
        const string addressed = "Billy, hâlâ benimle misin?";
        var translator = new PackFirstTranslator(text => PackKey.Canon(text) switch
        {
            "still with me" => body,
            "billy still with me" => addressed,
            _ => null
        }, new TrackingTranslator());

        Assert.Equal($"{speaker}: {body}", translator.ReadyTranslation($"{speaker}: {english}"));
        var spoken = Assert.Single(translator.SpokenLines($"{speaker}: {english}"));
        Assert.Equal(speaker, spoken.Speaker);
        Assert.Equal(english, spoken.English);
        Assert.Equal(body, spoken.Turkish);
        Assert.Equal(addressed, translator.ReadyTranslation("Billy, still with me?"));
    }

    [Theory]
    [InlineData("Unknown Language", "[Bilinmeyen dilde]")]
    [InlineData("In Spanish", "[İspanyolca]")]
    [InlineData("In Italian", "[İtalyanca]")]
    [InlineData("In Serbian", "[Sırpça]")]
    public void LanguageAnnotationIsNotInventedAsASpeaker(string annotation, string translatedAnnotation)
    {
        var source = annotation + ": Finish them off!";
        var expected = translatedAnnotation + " İşlerini bitirin!";
        var translator = new PackFirstTranslator(text =>
            PackKey.Canon(text) == PackKey.Canon(source) ? expected :
            PackKey.Canon(text) == "finish them off" ? "İşlerini bitirin!" : null,
            new TrackingTranslator());
        Assert.Equal(expected, translator.ReadyTranslation(source));
        Assert.Null(Assert.Single(translator.SpokenLines(source)).Speaker);
        Assert.False(SubtitleSegmenter.IsSpeakerLabelName(annotation));
        Assert.All(SubtitleSegmenter.Split(source), piece => Assert.Null(SubtitleSegmenter.LabelName(piece)));
    }

    [Theory]
    [InlineData("Unknown introduction.\nJASON: Wait. I-I- I can explain.")]
    [InlineData("JASON: Wait. I-I- I can explain.\n- Unknown other speaker.")]
    [InlineData("JASON: Wait. I-I- I can explain.\nLUCIA: Unknown other line.")]
    public void LabeledWholeLookupCannotDropUnknownDialogue(string source)
    {
        var translator = new PackFirstTranslator(text => PackKey.Canon(text) == "wait i i i can explain" ? "Bekle. Açıklayabilirim." : null, new TrackingTranslator());
        Assert.Null(translator.ReadyTranslation(source));
    }

    [Fact]
    public async Task FirstFrameShowsReadyHitAndDoesNotRepeatSpeechOrDisplay()
    {
        var fallback = new TrackingTranslator();
        var sender = new Sender();
        var pipeline = new SubtitlePipeline(new Reader("Hold the gate", "Hold the gate"), Translator(fallback), sender, instant: true);
        var spoken = new List<SpokenLine>();
        pipeline.SpeechReady += lines => spoken.AddRange(lines);
        await Frame(pipeline);
        Assert.Equal(["Kapıyı tut."], sender.Sent);
        await Frame(pipeline);
        Assert.Single(sender.Sent);
        Assert.Single(spoken);
        Assert.Equal(0, fallback.Calls + fallback.Prefetches);
    }

    [Fact]
    public async Task SimilarButDifferentReadyLinesAreNotReplacedWithRecentTranslation()
    {
        var sender = new Sender();
        var pipeline = new SubtitlePipeline(new Reader("We have twenty seconds left.", "We have thirty seconds left."),
            Translator(new TrackingTranslator()), sender, instant: true);
        await Frame(pipeline);
        await Frame(pipeline);
        Assert.Equal(["Yirmi saniyemiz kaldı.", "Otuz saniyemiz kaldı."], sender.Sent);
    }

    [Fact]
    public async Task SubtitleDisappearanceClearsReadyTranslation()
    {
        var sender = new Sender();
        var pipeline = new SubtitlePipeline(new Reader("Hold the gate"), Translator(new TrackingTranslator()), sender, instant: true);
        await Frame(pipeline);
        for (var i = 0; i < 6; i++) await Frame(pipeline);
        Assert.Equal(1, sender.Clears);
    }

    [Fact]
    public async Task LateModelResponseCannotOverwriteNewReadyLine()
    {
        var slow = new SlowTranslator();
        var sender = new Sender();
        var pipeline = new SubtitlePipeline(new Reader("This is unknown dialogue.", "This is unknown dialogue.", "Hold the gate"),
            Translator(slow), sender, instant: true);
        await Frame(pipeline);
        await Frame(pipeline);
        Assert.Equal(1, slow.Calls);
        await Frame(pipeline);
        slow.Done.SetResult("Eski satır");
        await pipeline.WaitForTranslationsAsync();
        Assert.Equal(["Kapıyı tut."], sender.Sent);
    }

    [Fact]
    public async Task CancellationIsRespectedForReadyHits()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Translator(new TrackingTranslator()).TranslateAsync("Thank you.", cancelled.Token));
    }

    private static Task Frame(SubtitlePipeline pipeline) => pipeline.ProcessAsync(Core.Frame.Blank(64, 64), new CropRegion());

    private sealed class Reader(params string[] lines) : ITextReader
    {
        private readonly Queue<string> remaining = new(lines);
        public string Read(Core.Frame image) => remaining.TryDequeue(out var line) ? line : "";
    }

    private sealed class Sender : ISubtitleSender
    {
        public List<string> Sent { get; } = [];
        public int Clears { get; private set; }
        public void SendSubtitle(string text, int durationMs = 15000, TextBox? box = null) => Sent.Add(text);
        public void Clear() => Clears++;
    }

    private sealed class TrackingTranslator : IProgressiveTranslator, IPrefetchingTranslator
    {
        public int Calls { get; private set; }
        public int Prefetches { get; private set; }
        public void Prefetch(string text) => Prefetches++;
        public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult("Model çevirisi"); }
        public Task<ProgressiveTranslation> TranslateProgressivelyAsync(string text, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ProgressiveTranslation("Hızlı çeviri", Task.FromResult<string?>("İyileştirilmiş çeviri")));
        }
    }

    private sealed class SlowTranslator : ITextTranslator
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<string> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default) { Calls++; return Done.Task; }
    }
}
