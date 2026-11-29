// SPDX-License-Identifier: AGPL-3.0-only

using CouchSubs.Core.Dubbing;
using Xunit;

namespace CouchSubs.Core.Tests;

public class DubbingPackTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "couchsubs-pack-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    /// <summary>Anahtarlar hazirla.py'nin ürettikleriyle aynı olmalı (beklenenler Python'da hesaplandı).</summary>
    [Theory]
    [InlineData("Annemin arabasıyla ne yapıyorsun, ha?", "annemin arabasıyla ne yapıyorsun ha")]
    [InlineData("İyi misin, HANIMEFENDİ?", "iyi misin hanimefendi")]
    [InlineData("  Sakin ol... \"vay\" — 3 kez!", "sakin ol vay 3 kez")]
    public void KeyMatchesThePythonPreparer(string text, string expected) => Assert.Equal(expected, DubbingPack.Key(text));

    [Fact]
    public void FindsPreparedLineRegardlessOfPunctuation()
    {
        Directory.CreateDirectory(Path.Combine(folder, "ses"));
        var wav = new SpeechAudio(new float[24000], 24000).ToWav();
        File.WriteAllBytes(Path.Combine(folder, "ses", "a.wav"), wav);
        File.WriteAllText(Path.Combine(folder, "index.json"),
            """{"sadece temkinli": {"file": "a.wav", "who": "lucia", "mood": "sakin"}}""");
        var pack = new DubbingPack(folder);
        Assert.Equal(1, pack.Count);
        var audio = pack.Find("Sadece temkinli.");
        Assert.NotNull(audio);
        Assert.Equal(1.0, audio!.Duration, 2);
        Assert.Null(pack.Find("Polis değil."));
    }
}
