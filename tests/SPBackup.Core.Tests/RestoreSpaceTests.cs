using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public sealed class RestoreSpaceTests
{
    [Fact]
    public void WindowsRecognizesTwoDirectoriesOnTheSameVolume()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory();
        try { Assert.True(RestoreSpace.SameVolume(directory.FullName, Path.GetTempPath())); }
        finally { directory.Delete(); }
    }

    [Fact]
    public void SharedVolumeMustHoldBothFilesAndArchive()
    {
        var result = RestoreSpace.Estimate([(5, 6)]);
        Assert.Equal(11, result.SharedPeak);
        Assert.Equal(5, result.TemporaryPeak);
        Assert.Equal(6, result.OutputPeak);
    }

    [Fact]
    public void PreviousFilesStillExistWhenNextZipArrives()
    {
        var result = RestoreSpace.Estimate([(2, 12), (5, 1), (11, 2)]);
        Assert.Equal(17, result.SharedPeak);
        Assert.Equal(12, result.OutputPeak);
        Assert.Equal(11, result.TemporaryPeak);
    }
}
