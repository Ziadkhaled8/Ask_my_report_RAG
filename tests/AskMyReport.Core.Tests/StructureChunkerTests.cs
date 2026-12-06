using AskMyReport.Core.Chunking;

namespace AskMyReport.Core.Tests;

public class StructureChunkerTests
{
    [Fact]
    public async Task SplitsOnH2_AndIncludesPreamble()
    {
        string doc = """
            # Annual Report

            Introductory preamble paragraph.

            ## Financial Summary

            Revenue grew by 3.1% year-over-year.

            ## Risk Factors

            Supply chain delays remain a concern.
            """;

        var chunker = new StructureChunker();
        var chunks = await chunker.ChunkAsync(doc);

        Assert.Equal(3, chunks.Count);
        Assert.Equal("Annual Report", chunks[0].Heading);
        Assert.Contains("Introductory preamble", chunks[0].Text);

        Assert.Equal("Financial Summary", chunks[1].Heading);
        Assert.StartsWith("## Financial Summary", chunks[1].Text);
        Assert.Contains("3.1%", chunks[1].Text);

        Assert.Equal("Risk Factors", chunks[2].Heading);
        Assert.StartsWith("## Risk Factors", chunks[2].Text);
        Assert.Contains("Supply chain", chunks[2].Text);
    }

    [Fact]
    public async Task DoesNotSplitOnH2InsideFencedCodeBlocks()
    {
        string doc = """
            ## Setup Guide

            Follow these steps:

            ```markdown
            ## Not A Real Heading
            Some code example
            ```

            ~~~bash
            ## Also Not A Heading
            echo hello
            ~~~

            ## Next Section

            Real content here.
            """;

        var chunker = new StructureChunker();
        var chunks = await chunker.ChunkAsync(doc);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("Setup Guide", chunks[0].Heading);
        Assert.Contains("## Not A Real Heading", chunks[0].Text);
        Assert.Contains("## Also Not A Heading", chunks[0].Text);
        Assert.Equal("Next Section", chunks[1].Heading);
    }

    [Fact]
    public async Task OversizedSection_SubSplitsOnH3_ThenParagraphs_WithHeadingPrefix()
    {
        string para1 = new string('A', 180) + ".";
        string para2 = new string('B', 180) + ".";
        string sub1 = new string('C', 150) + ".";

        string doc = $"""
            ## Large Section

            ### Part One

            {para1}

            {para2}

            ### Part Two

            {sub1}
            """;

        var chunker = new StructureChunker(maxChunkChars: 260);
        var chunks = await chunker.ChunkAsync(doc);

        Assert.True(chunks.Count >= 3);
        Assert.All(chunks, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Text));
            Assert.StartsWith("## Large Section", c.Text);
        });
        Assert.Contains(chunks, c => c.Heading == "Large Section > Part One" && c.Text.Contains(para1));
        Assert.Contains(chunks, c => c.Heading == "Large Section > Part One" && c.Text.Contains(para2));
        Assert.Contains(chunks, c => c.Heading == "Large Section > Part Two" && c.Text.Contains(sub1));
    }

    [Fact]
    public async Task EmptyDocument_ReturnsNoChunks()
    {
        var chunker = new StructureChunker();
        var chunks = await chunker.ChunkAsync("   \r\n\t  ");
        Assert.Empty(chunks);
    }
}
