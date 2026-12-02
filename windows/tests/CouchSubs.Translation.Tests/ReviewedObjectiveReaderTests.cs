using CouchSubs.Core;

namespace CouchSubs.Translation.Tests;

public class ReviewedObjectiveReaderTests
{
    [Theory]
    [InlineData("Rescue Rafa")]
    [InlineData("RescuetR'afa")]
    [InlineData("Rescue iRafä")]
    [InlineData("Rafa\nQ escue")]
    public void ObservedObjectiveReadingsHaveOneSource(string input) =>
        Assert.Equal("Rescue Rafa", ReviewedObjectiveReader.Repair(Reading.FromText(input)).Text);

    [Theory]
    [InlineData("Rescue Lucia")]
    [InlineData("Don't rescue Rafa")]
    [InlineData("Rafa, it's okay! I'm here!")]
    [InlineData("Jason: Rescue Rafa")]
    [InlineData("Rescue Rafa from Kidnappers")]
    [InlineData("Rafa")]
    [InlineData("escuee")]
    public void DifferentObjectivesDialogueAndUnknownFragmentsArePreserved(string input) =>
        Assert.Equal(input, ReviewedObjectiveReader.Repair(Reading.FromText(input)).Text);

    [Fact]
    public void ObjectiveRepairPreservesOtherLinesAndPosition()
    {
        var box = new TextBox(.3, .7, .7, .8);
        var repaired = ReviewedObjectiveReader.Repair(new Reading([
            new TextLine("Jason: We should leave.", new TextBox(.1, .3, .9, .5)),
            new TextLine("Rescue iRafä", box)]));
        Assert.Equal("Jason: We should leave.\nRescue Rafa", repaired.Text);
        Assert.Equal(box, repaired.Lines[1].Box);
    }

    [Fact]
    public async Task ThirtyAlternatingReadsPublishOneStablePackTranslation()
    {
        var reader = new SequenceReader(Enumerable.Range(0,30).Select(i => new[] {
            "Rescue Rafa", "RescuetR'afa", "Rescue iRafä", "Rafa\nQ escue" }[i % 4]));
        var fallback = new NoFallback();
        var sender = new CaptureSender();
        var translator = new PackFirstTranslator(text => text == "Rescue Rafa" ? "Rafa'yı kurtar" : null, fallback);
        var pipeline = new SubtitlePipeline(new ReviewedObjectiveReader(reader), translator, sender, instant:true);
        var frame = Frame.Blank(64,64);
        for (var i=0;i<30;i++) { await pipeline.ProcessAsync(frame,new CropRegion()); await pipeline.WaitForTranslationsAsync(); }
        Assert.Equal(["Rafa'yı kurtar"],sender.Lines);
        Assert.Equal(0,fallback.Calls);
    }

    private sealed class SequenceReader(IEnumerable<string> values) : ITextReader
    {
        private readonly Queue<string> remaining = new(values);
        public string Read(Frame image) => remaining.Dequeue();
    }
    private sealed class NoFallback : ITextTranslator
    {
        public int Calls;
        public Task<string> TranslateAsync(string text, CancellationToken cancellationToken=default)
        { Calls++; throw new InvalidOperationException("Reviewed objective must use the pack."); }
    }
    private sealed class CaptureSender : ISubtitleSender
    {
        public List<string> Lines { get; }=[];
        public void SendSubtitle(string text,int durationMs=15000,TextBox? box=null) => Lines.Add(text);
        public void Clear() { }
    }
}
