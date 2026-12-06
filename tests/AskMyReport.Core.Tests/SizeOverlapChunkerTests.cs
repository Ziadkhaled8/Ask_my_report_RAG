using AskMyReport.Core.Chunking;

namespace AskMyReport.Core.Tests;

public class SizeOverlapChunkerTests
{
    [Fact]
    public async Task ChunksRespectBoundaries_HaveOverlap_AndNeverEmpty()
    {
        string doc = string.Join(" ", Enumerable.Range(1, 20).Select(i =>
            $"Sentence number {i} provides important context about system telemetry and diagnostics."));

        var chunker = new SizeOverlapChunker(targetChars: 350, overlapChars: 100);
        var chunks = await chunker.ChunkAsync(doc);

        Assert.True(chunks.Count >= 4);
        Assert.All(chunks, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Text));
            Assert.True(c.Text.EndsWith('.'));
            Assert.Equal("sized", c.Strategy);
        });

        // Verify consecutive chunks share overlapping sentence content
        for (int i = 0; i < chunks.Count - 1; i++)
        {
            var prevSentences = SentenceSplitter.Split(chunks[i].Text);
            var nextSentences = SentenceSplitter.Split(chunks[i + 1].Text);
            Assert.Contains(prevSentences[^1], nextSentences);
        }
    }

    [Fact]
    public async Task SingleOversizedSentence_SplitsCleanlyWithoutInfiniteLoop()
    {
        string doc = string.Join(" ", Enumerable.Repeat("word", 120)) + ".";
        var chunker = new SizeOverlapChunker(targetChars: 150, overlapChars: 30);
        var chunks = await chunker.ChunkAsync(doc);

        Assert.True(chunks.Count >= 3);
        Assert.All(chunks, c => Assert.False(string.IsNullOrWhiteSpace(c.Text)));
    }

    [Fact]
    public void SentenceSplitter_PreservesAbbreviationsDecimalsAndIps()
    {
        string text = "Overall revenue grew 3.1% (e.g. via subsidiary sales). Team leads J.P. and K.L. blocked IP 198.51.100.24 immediately. Everything stabilized.";
        var sentences = SentenceSplitter.Split(text);

        Assert.Equal(3, sentences.Count);
        Assert.Contains("3.1% (e.g. via subsidiary sales).", sentences[0]);
        Assert.Contains("J.P. and K.L.", sentences[1]);
        Assert.Contains("198.51.100.24", sentences[1]);
        Assert.Equal("Everything stabilized.", sentences[2]);
    }
}
