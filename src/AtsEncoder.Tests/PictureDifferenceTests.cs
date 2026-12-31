using AtsEncoder.Core;

namespace AtsEncoder.Tests;

public class PictureDifferenceTests
{
    [Fact]
    public void IdenticalPicturesAreBlack()
    {
        byte[] a = [10, 20, 30, 0, 200, 100, 50, 0];
        var result = new byte[8];
        var d = PictureDifference.Compute(a, a, result);
        Assert.True(d.Identical);
        Assert.Equal(0, d.ChangedShare);
        Assert.Equal([0, 0, 0, 255, 0, 0, 0, 255], result);
    }

    [Fact]
    public void DifferencesAreStrengthenedAndTheUnusedByteIsIgnored()
    {
        byte[] a = [10, 20, 30, 0, 200, 100, 50, 0];
        byte[] b = [12, 20, 30, 99, 100, 100, 50, 99];
        var result = new byte[8];
        var d = PictureDifference.Compute(a, b, result);
        Assert.Equal(100, d.Biggest);
        Assert.Equal(2 / 6.0, d.ChangedShare, 6);
        Assert.Equal(102 / 6.0, d.Average, 6);
        Assert.Equal([2 * PictureDifference.Gain, 0, 0, 255, 255, 0, 0, 255], result);
    }
}
