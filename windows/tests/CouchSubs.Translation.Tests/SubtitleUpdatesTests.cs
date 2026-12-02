using System.Security.Cryptography;
using System.Text.Json;
using CouchSubs.Core;

namespace CouchSubs.Translation.Tests;

public sealed class SubtitleUpdatesTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "couchsubs-updates-" + Guid.NewGuid());
    public SubtitleUpdatesTests() => Directory.CreateDirectory(folder);
    public void Dispose() => Directory.Delete(folder, recursive: true);
    private void Publish(string english = "Please open the window.", string turkish = "Lütfen pencereyi aç.", double score = 0.9)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { format = 1, game = "gta6", policy = "incremental-qe-additions-v1",
            rows = new[] { new { english, turkish, key = PackKey.Key(english), score, state = "screened-addition" } } });
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        File.WriteAllBytes(Path.Combine(folder, hash + ".json"), bytes);
        File.WriteAllText(Path.Combine(folder, "current.json"), JsonSerializer.Serialize(new { sha256 = hash }));
    }

    [Fact]
    public void CorruptUpdateKeepsLastVerifiedSnapshot()
    {
        var updates = new SubtitleUpdates(folder);
        Publish(); updates.Refresh();
        Assert.Equal("Lütfen pencereyi aç.", updates.Find("Please open the window!"));
        File.WriteAllText(Path.Combine(folder, "current.json"), "{\"sha256\":\"../outside\"}");
        updates.Refresh();
        Assert.Equal("Lütfen pencereyi aç.", updates.Find("Please open the window."));
        Assert.False(File.Exists(Path.Combine(folder, "outside")));
    }

    [Theory]
    [InlineData(0.69, "Lütfen pencereyi aç.")]
    [InlineData(0.95, "[KULLAN]")]
    public void UnscreenedOrBrokenContentIsNotActivated(double score, string turkish)
    {
        var updates = new SubtitleUpdates(folder);
        Publish(turkish: turkish, score: score); updates.Refresh();
        Assert.Null(updates.Find("Please open the window."));
    }

    [Fact]
    public void NewRevisionInvalidatesNegativeLookupWithoutCallingTranslator()
    {
        var updates = new SubtitleUpdates(folder);
        var translator = new PackFirstTranslator(updates.Find, new NeverTranslate(), () => updates.Revision);
        Assert.Null(translator.ReadyTranslation("Please open the window."));
        Publish(); updates.Refresh();
        Assert.Equal("Lütfen pencereyi aç.", translator.ReadyTranslation("Please open the window."));
    }

    [Fact]
    public void ExistingReviewedTranslationHasPriorityOverUpdates()
    {
        var updates = new SubtitleUpdates(folder);
        Publish(); updates.Refresh();
        var translator = new PackFirstTranslator(text => text == "Please open the window." ? "Pencereyi açar mısın?" : updates.Find(text), new NeverTranslate(), () => updates.Revision);
        Assert.Equal("Pencereyi açar mısın?", translator.ReadyTranslation("Please open the window."));
    }

    private sealed class NeverTranslate : ITextTranslator
    {
        public Task<string> TranslateAsync(string text, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No model call expected");
    }
}
