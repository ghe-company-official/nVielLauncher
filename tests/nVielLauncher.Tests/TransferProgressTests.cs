using nVielLauncher.Services;
using Xunit;

namespace nVielLauncher.Tests;

public sealed class TransferProgressTests
{
    [Fact]
    public void TracksBytesAndClampsToTotal()
    {
        var progress = new TransferProgress();
        progress.Begin(1000, 0);

        Assert.Equal(0d, progress.Fraction);
        Assert.False(progress.IsComplete);

        progress.Advance(400);
        Assert.Equal(400, progress.Received);
        Assert.Equal(1000, progress.Total);
        Assert.Equal(0.4d, progress.Fraction, 3);
        Assert.False(progress.IsComplete);

        progress.Advance(700);
        progress.Finish();

        Assert.True(progress.IsComplete);
        Assert.Equal(1d, progress.Fraction);
        Assert.Equal(0d, progress.BytesPerSecond);
        Assert.Null(progress.Eta);
    }

    [Fact]
    public void ResumedTransferReportsAlreadyDownloadedBytes()
    {
        var progress = new TransferProgress();
        progress.Begin(1000, 750);

        Assert.Equal(750, progress.Received);
        Assert.Equal(0.75d, progress.Fraction, 3);
        Assert.False(progress.IsComplete);
    }

    [Fact]
    public void UnknownTotalDoesNotDivideByZero()
    {
        var progress = new TransferProgress();

        progress.Begin(0, 0);
        progress.Advance(128);

        Assert.Equal(0d, progress.Fraction);
        Assert.False(progress.IsComplete);
        Assert.Null(progress.Eta);
    }
}
