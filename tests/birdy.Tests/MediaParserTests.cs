using birdy.Core;

namespace birdy.Tests;

public class MediaParserTests
{
    private static readonly byte[] KeyFrame = [0, 0, 1, 0xFC, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 1, 2, 3];
    private static readonly byte[] DeltaFrame = [0, 0, 1, 0xFD, 2, 0, 0, 0, 4, 5];
    private static readonly byte[] Audio = [0, 0, 1, 0xFA, 0, 0, 2, 0, 8, 9];
    private static readonly byte[] Information = [0, 0, 1, 0xF9, 0, 0, 1, 0, 7];

    [Fact]
    public void SeparatesVideoAndAudio()
    {
        var content = MediaParser.ParseVideo([.. Information, .. KeyFrame, .. Audio, .. DeltaFrame, .. Audio]);

        Assert.Equal(
            [BlockKind.KeyFrame, BlockKind.Audio, BlockKind.DeltaFrame, BlockKind.Audio],
            content.Blocks.Select(block => block.Kind));
        Assert.Equal([1, 2, 3, 8, 9, 4, 5, 8, 9], content.Blocks.SelectMany(block => block.Data));
        Assert.Equal(0, content.SkippedBytes);
    }

    [Fact]
    public void ContinuesAfterUnknownBytes()
    {
        var content = MediaParser.ParseVideo([.. KeyFrame, 0xAA, 0, 0, 1, 0x40, .. DeltaFrame]);

        Assert.Equal([1, 2, 3, 4, 5], content.Blocks.SelectMany(block => block.Data));
        Assert.Equal(5, content.SkippedBytes);
    }

    [Fact]
    public void LeavesOutABlockThatIsCutOff()
    {
        var content = MediaParser.ParseVideo([.. KeyFrame, .. DeltaFrame[..^1]]);

        Assert.Equal([1, 2, 3], Assert.Single(content.Blocks).Data);
        Assert.Equal(DeltaFrame.Length - 1, content.SkippedBytes);
    }

    [Fact]
    public void ExtractsThePhotoUpToTheLastEndMarker()
    {
        byte[] photo = [0xFF, 0xD8, 0xFF, 0xE0, 1, 0xFF, 0xD9, 2, 0xFF, 0xD9];

        Assert.Equal(photo, MediaParser.ExtractPhoto([0, 0, 1, 0xFE, .. photo, 0, 0]));
    }

    [Fact]
    public void ReturnsNothingWithoutAPhoto()
    {
        Assert.Null(MediaParser.ExtractPhoto([1, 2, 3]));
    }
}
