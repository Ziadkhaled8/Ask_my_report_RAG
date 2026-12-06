using AskMyReport.Core.Models;
using AskMyReport.Core.Retrieval;

namespace AskMyReport.Core.Tests;

public class RrfFusionTests
{
    private static Chunk MakeChunk(string id, int ordinal) =>
        new(id, "sized", ordinal, null, $"Chunk text for {id}");

    [Fact]
    public void Fuse_ComputesExpectedHandCalculatedRrfScores()
    {
        // Hand calculation with k = 60:
        // Doc A: rank 1 in list1, rank 3 in list2 => 1/61 + 1/63 = 0.01639344 + 0.01587302 = 0.03226646
        // Doc B: rank 2 in list1, rank 1 in list2 => 1/62 + 1/61 = 0.01612903 + 0.01639344 = 0.03252247 (highest!)
        // Doc C: rank 3 in list1 only          => 1/63          = 0.01587302
        // Doc D: rank 2 in list2 only          => 1/62          = 0.01612903
        var a = MakeChunk("c-a", 0);
        var b = MakeChunk("c-b", 1);
        var c = MakeChunk("c-c", 2);
        var d = MakeChunk("c-d", 3);

        var vectorList = new List<ScoredChunk>
        {
            new(a, 0.95, 1),
            new(b, 0.90, 2),
            new(c, 0.85, 3)
        };

        var bm25List = new List<ScoredChunk>
        {
            new(b, 12.4, 1),
            new(d, 10.1, 2),
            new(a, 8.2, 3)
        };

        var fused = RrfFusion.Fuse([vectorList, bm25List], topK: 3, k: 60);

        Assert.Equal(3, fused.Count);
        Assert.Equal("c-b", fused[0].Chunk.Id);
        Assert.Equal(1, fused[0].Rank);
        Assert.Equal(1.0 / 62 + 1.0 / 61, fused[0].Score, precision: 10);

        Assert.Equal("c-a", fused[1].Chunk.Id);
        Assert.Equal(2, fused[1].Rank);
        Assert.Equal(1.0 / 61 + 1.0 / 63, fused[1].Score, precision: 10);

        Assert.Equal("c-d", fused[2].Chunk.Id);
        Assert.Equal(3, fused[2].Rank);
        Assert.Equal(1.0 / 62, fused[2].Score, precision: 10);
    }

    [Fact]
    public void Fuse_DeduplicatesRepeatedIdWithinSingleList()
    {
        var a = MakeChunk("c-a", 0);
        var b = MakeChunk("c-b", 1);

        var list = new List<ScoredChunk>
        {
            new(a, 0.9, 1),
            new(a, 0.8, 2),
            new(b, 0.7, 3)
        };

        var fused = RrfFusion.Fuse([list], topK: 5, k: 60);

        Assert.Equal(2, fused.Count);
        Assert.Equal(1.0 / 61, fused[0].Score, precision: 10);
        Assert.Equal(1.0 / 63, fused[1].Score, precision: 10);
    }
}
