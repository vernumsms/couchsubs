using System.Security.Cryptography;
using System.Text.Json;
using CouchSubs.Core.Dubbing;

namespace CouchSubs.Core.Tests;

public sealed class RecordedSequenceTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "couchsubs-sequence-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    private const uint Salt = 45678;
    private IndexedDubbingPack.VoiceRow Row(int id, string text, float tone = .25f, int speaker = 0, int scene = 1, bool shortVerified = false)
    {
        Directory.CreateDirectory(Path.Combine(folder, "audio"));
        var wav = new SpeechAudio(Enumerable.Repeat(tone, 2400).ToArray(), 24000).ToWav();
        var file = id + ".wav";
        File.WriteAllBytes(Path.Combine(folder, "audio", file), wav);
        return new(IndexedDubbingPack.Signature(IndexedDubbingPack.Normalize(text), Salt, 14), speaker, file,
            Convert.ToHexStringLower(SHA256.HashData(wav)), id, 1, scene, text, shortVerified);
    }
    private IndexedDubbingPack Pack(params IndexedDubbingPack.VoiceRow[] rows)
    {
        File.WriteAllText(Path.Combine(folder, "index.json"), JsonSerializer.Serialize(new IndexedDubbingPack.PackData(1, "tr", Salt, 14,
            [IndexedDubbingPack.Fingerprint("jason", Salt, 14), IndexedDubbingPack.Fingerprint("lucia", Salt, 14)], rows, [])));
        return new(folder, () => now);
    }
    private IndexedDubbingPack Sequence(int alternativeScene = 2) => Pack(Row(1, "First anchor."), Row(2, "Second anchor."),
        Row(3, "Let's go.", .4f), Row(10, "Let's go.", -.4f, scene: alternativeScene));
    private static void Anchors(IndexedDubbingPack pack)
    {
        pack.ReadyLines("Jason: First anchor.");
        pack.ReadyLines("Jason: Second anchor.");
    }
    [Fact]
    public void TwoExactPriorTurnsSelectTheCorrectSceneWhenItsUtteranceIsUnique()
    {
        var pack = Sequence();
        Assert.Null(pack.Find(new("Let's go.", "", "Jason")));
        Anchors(pack);
        var line = Assert.Single(pack.ReadyLines("Jason: Let's go."));
        Assert.True(pack.Find(line)!.Samples[0] > 0);
        Assert.Null(pack.Find(line with { Speaker = "Lucia" }));
        Assert.Null(pack.Find(line with { English = "Let's stop." }));
        Assert.Null(pack.Find(new("Let's go.", "", "Jason")));
    }
    [Theory]
    [InlineData("unknown")]
    [InlineData("unlabeled")]
    [InlineData("reset")]
    [InlineData("timeout")]
    [InlineData("wrong-order")]
    public void IncompleteOrStaleContextNeverSelectsAnAmbiguousTake(string kind)
    {
        var pack = Sequence();
        Anchors(pack);
        switch (kind)
        {
            case "unknown": pack.ReadyLines("Jason: Unknown dialogue."); break;
            case "unlabeled": pack.ReadyLines("Unlabeled dialogue."); break;
            case "reset": pack.ResetContext(); break;
            case "timeout": now += TimeSpan.FromSeconds(13); break;
            case "wrong-order": pack.ReadyLines("Jason: First anchor."); break;
        }
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
    }
    [Fact]
    public void RepeatedFramesAndOverlappingCaptionsDoNotAdvanceDialogue()
    {
        var pack = Sequence();
        pack.ReadyLines("Jason: First anchor.\nJason: Second anchor.");
        pack.ReadyLines("Jason: Second anchor.");
        var line = Assert.Single(pack.ReadyLines("Jason: Let's go."));
        Assert.True(pack.Find(line)!.Samples[0] > 0);
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
    }
    [Fact]
    public void RepeatingOneAnchorCannotInventTheOther()
    {
        var pack = Sequence();
        pack.ReadyLines("Jason: Second anchor.");
        pack.ReadyLines("Jason: Second anchor.");
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
    }
    [Fact]
    public void IdenticalAdjacentSourceTurnsCannotReuseThePreviousRecording()
    {
        var pack = Pack(Row(1, "First anchor."), Row(2, "Second anchor."), Row(3, "Let's go.", .4f), Row(4, "Let's go.", -.4f));
        Anchors(pack);
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
    }
    [Fact]
    public void SourceOrderAloneDoesNotResolveAlternativeTakesInOneScene()
    {
        var pack = Sequence(alternativeScene: 1);
        Anchors(pack);
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
    }
    [Fact]
    public void SequenceMayNotCrossASceneBoundary()
    {
        var pack = Pack(Row(1, "First anchor.", scene: 1), Row(2, "Second anchor.", scene: 1),
            Row(3, "Let's go.", scene: 2), Row(10, "Let's go.", -.4f, scene: 3));
        Anchors(pack);
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
    }
    [Fact]
    public void IdenticalAlternativeSequencesRemainAmbiguousEvenWhenTheirAudioIsMissing()
    {
        var pack = Pack(Row(1, "First anchor."), Row(2, "Second anchor."), Row(3, "Let's go."),
            Row(8, "First anchor.") with { File = null, Sha256 = null },
            Row(9, "Second anchor.") with { File = null, Sha256 = null },
            Row(10, "Let's go.") with { File = null, Sha256 = null });
        Anchors(pack);
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
    }
    [Fact]
    public void SelectionCannotSurviveResetOrMoveToAnotherPack()
    {
        var pack = Sequence();
        Anchors(pack);
        var line = Assert.Single(pack.ReadyLines("Jason: Let's go."));
        Assert.Null(new IndexedDubbingPack(folder).Find(line));
        pack.ResetContext();
        Assert.Null(pack.Find(line));
    }
    [Fact]
    public void NewSubtitleInvalidatesThePreviousSelection()
    {
        var pack = Sequence();
        Anchors(pack);
        var line = Assert.Single(pack.ReadyLines("Jason: Let's go."));
        pack.ReadyLines("Jason: First anchor.");
        Assert.Null(pack.Find(line));
    }
    [Theory]
    [InlineData("I")]
    [InlineData("Hey.")]
    public void ShortUtterancesNeedExplicitReviewAndSpeaker(string text)
    {
        var row = Row(1, text);
        Assert.Null(Pack(row).Find(new(text, "", "Jason")));
        var pack = Pack(row with { ShortTextVerified = true });
        Assert.NotNull(pack.Find(new(text, "", "Jason")));
        Assert.Null(pack.Find(new(text, "")));
        Assert.Null(pack.Find(new(text, "", "Lucia")));
        Assert.Null(Pack(row with { ShortTextVerified = true }, Row(2, text, -.3f, shortVerified: true)).Find(new(text, "", "Jason")));
    }
    [Fact]
    public void ReloadingTheIndexInvalidatesOldSelections()
    {
        var pack = Sequence();
        Anchors(pack);
        var line = Assert.Single(pack.ReadyLines("Jason: Let's go."));
        File.SetLastWriteTimeUtc(Path.Combine(folder, "index.json"), DateTime.UtcNow.AddMinutes(1));
        now += TimeSpan.FromSeconds(6);
        Assert.Null(pack.Find(line));
        Assert.Empty(pack.ReadyLines("Jason: Let's go."));
    }
    [Theory]
    [InlineData("Aight.", "A'ight.")]
    [InlineData("Sup, man?", "S'up man?")]
    [InlineData("'Sup?", "S'up?")]
    [InlineData("Aight bet.", "A'ight, bet!")]
    public void ReviewedSpellingsSelectTheSameAudioWithoutChangingSpeakerOrShortLineGuards(string primary, string alias)
    {
        var row = Row(1, primary, shortVerified: true) with { EnglishAliases = [alias] };
        var pack = Pack(row);
        Assert.Equal(pack.Find(new(primary, "", "Jason"))!.Samples, pack.Find(new(alias, "", "Jason"))!.Samples);
        Assert.Null(pack.Find(new(alias, "")));
        Assert.Null(pack.Find(new(alias, "", "Lucia")));
        if (IndexedDubbingPack.Normalize(alias).Length < 4)
            Assert.Null(Pack(row with { ShortTextVerified = false }).Find(new(alias, "", "Jason")));
    }
    [Fact]
    public void UnreviewedContractionsAndDifferentWordsRemainDistinct()
    {
        var pack = Pack(Row(1, "Well go."));
        Assert.NotNull(pack.Find(new("Well go.", "", "Jason")));
        Assert.Null(pack.Find(new("We'll go.", "", "Jason")));
        pack = Pack(Row(1, "Aight.") with { EnglishAliases = ["I agree."] });
        Assert.Null(pack.Find(new("I agree.", "", "Jason")));
    }
    [Fact]
    public void SpellingChangesDoNotInventANewDialogueTurn()
    {
        var pack = Pack(Row(1, "First anchor."), Row(2, "Aight.") with { EnglishAliases = ["A'ight."] },
            Row(3, "Let's go.", .4f), Row(10, "Let's go.", -.4f, scene: 2));
        pack.ReadyLines("Jason: First anchor.");
        var first = Assert.Single(pack.ReadyLines("Jason: Aight."));
        var samples = pack.Find(first)!.Samples;
        var repeated = Assert.Single(pack.ReadyLines("Jason: A'ight."));
        Assert.Equal(samples, pack.Find(repeated)!.Samples);
        Assert.True(pack.Find(Assert.Single(pack.ReadyLines("Jason: Let's go.")))!.Samples[0] > 0);
    }
    [Fact]
    public async Task ReviewedSpellingChangesDoNotReplayTheSameAudio()
    {
        var pack = Pack(Row(1, "Aight.") with { EnglishAliases = ["A'ight."] });
        var frames = new[] { "Jason: Aight.", "Jason: Aight.", "Jason: A'ight.", "Jason: A'ight." };
        var pipeline = new SubtitlePipeline(new FakeReader(frames), new FakeTranslator(), new FakeSender(), instant: true)
        { ReadySpeech = pack.ReadyLines, OnlyReadySpeech = () => true };
        var played = new List<SpeechAudio>();
        pipeline.SpeechReady += lines => { foreach (var line in lines) played.Add(pack.Find(line)!); };
        var image = new Frame(new byte[4 * 10 * 10], 10, 10, 40);
        foreach (var _ in frames) { await pipeline.ProcessAsync(image, new CropRegion()); await pipeline.WaitForTranslationsAsync(); }
        Assert.Single(played);
    }
    [Fact]
    public void ReviewedSpellingsCannotChooseBetweenAlternativeTakes()
    {
        var pack = Pack(Row(1, "First anchor."), Row(2, "Second anchor."),
            Row(3, "Aight.", .4f) with { EnglishAliases = ["A'ight."] },
            Row(4, "Aight.", -.4f) with { EnglishAliases = ["A'ight."], File = null, Sha256 = null });
        Anchors(pack);
        Assert.Empty(pack.ReadyLines("Jason: A'ight."));
        Assert.Null(pack.Find(new("Aight.", "", "Jason")));
        Assert.Null(pack.Find(new("A'ight.", "", "Jason")));
    }
    [Fact]
    public void ReviewedGroupsRequireTheCompleteCaptionAndOneExplicitCharacter()
    {
        var a = Row(1, "He is still waiting") with { File = null, Sha256 = null };
        var b = Row(2, "for the call.") with { File = null, Sha256 = null };
        var group = Row(-1, "He is still waiting for the call.", .45f) with { SourceIds = [1, 2] };
        var pack = Pack(a, b, group);
        Assert.Empty(pack.ReadyLines("Jason: He is still waiting"));
        Assert.Empty(pack.ReadyLines("Jason: for the call."));
        Assert.Empty(pack.ReadyLines("Jason: He is still waiting\nLucia: for the call."));
        var whole = Assert.Single(pack.ReadyLines("Jason: He is still waiting for the call."));
        Assert.True(pack.Find(whole)!.Samples[0] > 0);
        var labeledParts = Assert.Single(pack.ReadyLines("Jason: He is still waiting\nJason: for the call."));
        Assert.True(pack.Find(labeledParts)!.Samples[0] > 0);
        Assert.Null(pack.Find(new(group.English!, "")));
        Assert.Null(pack.Find(new(group.English!, "", "Lucia")));
    }
    [Fact]
    public async Task DistinctTakesOfTheSamePhraseAreNotSuppressedByPipelineDeduplication()
    {
        var texts = new[] { "First anchor.", "Second anchor.", "Let's go.", "Another anchor.", "Last anchor.", "Let's go." };
        var pack = Pack(texts.Select((text, i) => Row(i + 1, text, i == 5 ? -.4f : .4f, scene: i < 3 ? 1 : 2)).ToArray());
        var frames = texts.SelectMany(text => new[] { "Jason: " + text, "Jason: " + text }).ToArray();
        var pipeline = new SubtitlePipeline(new FakeReader(frames), new FakeTranslator(), new FakeSender(), instant: true)
        { ReadySpeech = pack.ReadyLines, OnlyReadySpeech = () => true };
        var played = new List<float>();
        pipeline.SpeechReady += lines => { foreach (var line in lines.Where(line => line.English == "Let's go.")) played.Add(pack.Find(line)!.Samples[0]); };
        var image = new Frame(new byte[4 * 10 * 10], 10, 10, 40);
        for (var i = 0; i < frames.Length; i++) { await pipeline.ProcessAsync(image, new CropRegion()); await pipeline.WaitForTranslationsAsync(); }
        Assert.Equal(2, played.Count);
        Assert.True(played[0] > 0);
        Assert.True(played[1] < 0);
    }
    public void Dispose() { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
}
