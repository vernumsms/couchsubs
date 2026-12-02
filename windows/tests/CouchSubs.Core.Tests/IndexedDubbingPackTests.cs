using System.Security.Cryptography;
using System.Text.Json;
using CouchSubs.Core.Dubbing;

namespace CouchSubs.Core.Tests;

public sealed class IndexedDubbingPackTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "couchsubs-indexed-" + Guid.NewGuid().ToString("N"));
    private const uint Salt = 123456789;
    private const string English = "We should get out of here right now.";
    private const string Signature = "a0c3a760bb335fe792ab05a352d36b4a743f2bb4cede37ef1aa5947b5f5e8c1b";
    private static readonly string[] Speakers = [IndexedDubbingPack.Fingerprint("jason", Salt, 14), IndexedDubbingPack.Fingerprint("lucia", Salt, 14)];

    // Golden values produced by the provider's published JS implementation, not by this C# implementation.
    [Theory]
    [InlineData("Hello, Jason!", "bfb036557535217158189e19e5991d9a3989f04a4bc085afcb695621cbf3e728")]
    [InlineData(English, Signature)]
    [InlineData("I can’t do that.", "e795adb0c275fd4bd6ab375e73e33ad61cce12b168de6f0184c7bd4181af5718")]
    public void SignatureAgreesWithIndependentJavascript(string text, string expected) =>
        Assert.Equal(expected, IndexedDubbingPack.Signature(IndexedDubbingPack.Normalize(text), Salt, 14));

    private IndexedDubbingPack.VoiceRow Recording(int speaker, string file, float value = 0.25f)
    {
        Directory.CreateDirectory(Path.Combine(folder, "audio"));
        var wav = new SpeechAudio(Enumerable.Repeat(value, 2400).ToArray(), 24000).ToWav();
        File.WriteAllBytes(Path.Combine(folder, "audio", file), wav);
        return new(Signature, speaker, file, Convert.ToHexStringLower(SHA256.HashData(wav)), English: English);
    }
    private IndexedDubbingPack Pack(params IndexedDubbingPack.VoiceRow[] rows)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.json"), JsonSerializer.Serialize(new IndexedDubbingPack.PackData(1, "tr", Salt, 14, Speakers, rows, [])));
        return new(folder);
    }

    [Fact]
    public void CleanInstallPlaysBundledAudioAndAnOldLocalPackCannotShadowTheUpdate()
    {
        Pack(Recording(0, "j.wav"));
        var bundle = Path.Combine(folder, "bundle");
        var local = Path.Combine(folder, "local");
        var target = Path.Combine(bundle, "gta6-capiche");
        Directory.CreateDirectory(target);
        Directory.Move(Path.Combine(folder, "audio"), Path.Combine(target, "audio"));
        File.Move(Path.Combine(folder, "index.json"), Path.Combine(target, "index.json"));
        Assert.False(Directory.Exists(local));
        Assert.Equal(bundle, IndexedDubbingPack.ResolveRoot(bundle, local));
        Assert.NotNull(new IndexedDubbingPack(target).Find(new(English, "tr", "Jason")));
        Directory.CreateDirectory(Path.Combine(local, "gta6-capiche", "audio"));
        File.WriteAllText(Path.Combine(local, "gta6-capiche", "index.json"), "{}");
        Assert.Equal(bundle, IndexedDubbingPack.ResolveRoot(bundle, local));
        Assert.Equal(local, IndexedDubbingPack.ResolveRoot(Path.Combine(folder, "development"), local));
        File.Delete(Path.Combine(target, "index.json"));
        Assert.Equal(local, IndexedDubbingPack.ResolveRoot(bundle, local));
    }

    [Fact]
    public void SelectsTheSpeakerAndIgnoresChangedTurkishTranslation()
    {
        var pack = Pack(Recording(0, "j.wav"), Recording(1, "l.wav", -0.25f));
        Assert.True(pack.Find(new(English, "Birinci çeviri", "Jason"))!.Samples[0] > 0);
        Assert.True(pack.Find(new(English, "Düzeltilmiş çeviri", "LUCIA"))!.Samples[0] < 0);
        Assert.Null(pack.Find(new(English, "tr")));
        Assert.Null(pack.Find(new(English, "tr", "Donnie")));
        Assert.Null(pack.Find(new("We should NOT get out of here right now.", "tr", "Jason")));
    }

    [Fact]
    public void UndownloadedAlternativeStillPreventsAmbiguousPlayback()
    {
        var pack = Pack(Recording(0, "a.wav"), new(Signature, 1, null, null));
        Assert.Null(pack.Find(new(English, "tr")));
        Assert.NotNull(pack.Find(new(English, "tr", "Jason")));
        Assert.Null(pack.Find(new(English, "tr", "Lucia")));
    }

    [Fact]
    public void MultipleTakesForTheSameSpeakerArePreservedWithoutGuessing()
    {
        var pack = Pack(Recording(0, "a.wav"), Recording(0, "b.wav"));
        Assert.Null(pack.Find(new(English, "tr", "Jason")));
    }

    [Fact]
    public void IdenticalAudioAttributedToDifferentCharactersIsQuarantined()
    {
        var pack = Pack(Recording(0, "a.wav"), Recording(1, "b.wav"));
        Assert.Null(pack.Find(new(English, "tr", "Jason")));
        Assert.Null(pack.Find(new(English, "tr", "Lucia")));
    }

    [Fact]
    public void EvenUniqueLongLinesRequireAnExplicitSpeaker()
    {
        var row = Recording(0, "a.wav");
        Assert.Null(Pack(row).Find(new(English, "tr")));
        Assert.NotNull(Pack(row).Find(new(English, "tr", "Jason")));
        var shortRow = row with { Signature = IndexedDubbingPack.Signature("hello jason", Salt, 14), English = "Hello, Jason!" };
        var shortPack = Pack(shortRow);
        Assert.Null(shortPack.Find(new("Hello, Jason!", "tr")));
        Assert.NotNull(shortPack.Find(new("Hello, Jason!", "tr", "Jason")));
    }

    [Fact]
    public void MissingModifiedOrEscapingFilesDoNotPlay()
    {
        var row = Recording(0, "a.wav");
        var pack = Pack(row);
        File.WriteAllBytes(Path.Combine(folder, "audio", "a.wav"), [1, 2, 3]);
        Assert.Null(pack.Find(new(English, "tr", "Jason")));
        File.Delete(Path.Combine(folder, "audio", "a.wav"));
        Assert.Null(pack.Find(new(English, "tr", "Jason")));
        Assert.Null(Pack(row with { File = "../a.wav" }).Find(new(English, "tr", "Jason")));
    }

    [Fact]
    public void LabeledWrappedDialogueKeepsWholeUtterancesAndNeverGuessesAnUnlabeledTurn()
    {
        var rows = IndexedDubbingPack.ParseLabeledLines("JASON: We should get out\nof here. Right now.\nLUCIA: Wait for me.\n- Come on.\nUnknown speaker.");
        Assert.Equal(2, rows.Count);
        Assert.Equal("We should get out of here. Right now.", rows[0].English);
        Assert.Equal("JASON", rows[0].Speaker);
        Assert.Equal("LUCIA", rows[1].Speaker);
        Assert.Empty(IndexedDubbingPack.ParseLabeledLines("We should get out of here."));
    }

    [Fact]
    public void FullEnglishCheckRejectsAmbiguousProviderNormalization()
    {
        var english = "We'll get out of here right now.";
        var row = Recording(0, "a.wav") with { English = english, Signature = IndexedDubbingPack.Signature(IndexedDubbingPack.Normalize(english), Salt, 14) };
        var pack = Pack(row);
        Assert.NotNull(pack.Find(new(english, "tr", "Jason")));
        Assert.Null(pack.Find(new("Well get out of here right now.", "tr", "Jason")));
    }

    [Fact]
    public void DecodesMp3WithoutExternalPlayerOrNetwork()
    {
        var audio = IndexedDubbingPack.Decode(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "test-tone.mp3")), ".mp3");
        Assert.Equal(24000, audio.SampleRate);
        Assert.InRange(audio.Duration, 0.19, 0.4);
        Assert.Contains(audio.Samples, sample => Math.Abs(sample) > 0.02);
        Assert.Equal(audio.Samples.Length, SpeechAudio.FromWav(audio.ToWav()).Samples.Length);
    }

    public void Dispose() { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
}
