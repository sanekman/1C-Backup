using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public sealed class DesktopEditLockTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("spbackup-edit-").FullName;

    [Fact]
    public void LockSurvivesRestartAndRequiresCurrentPasswordForChanges()
    {
        var first = Guid.NewGuid().ToString();
        var second = Guid.NewGuid().ToString();
        var access = new DesktopEditLock(root);
        access.Load();
        Assert.False(access.Locked);
        Assert.False(access.Configured);
        Assert.Throws<ArgumentException>(() => access.Configure("", "short"));
        Assert.True(access.Configure("", first));
        Assert.True(access.Locked);
        Assert.DoesNotContain(first, File.ReadAllText(Assert.Single(Directory.GetFiles(root))));
        Assert.False(access.Configure(first, null));
        Assert.False(access.Unlock(second));
        Assert.True(access.Locked);
        Assert.True(access.Unlock(first));
        Assert.False(access.Locked);
        access.Lock();
        Assert.True(access.Locked);
        Assert.True(access.Unlock(first));
        Assert.False(access.Configure(second, null));
        Assert.False(access.Configure(second, second));
        Assert.True(access.Configure(first, second));
        var restart = new DesktopEditLock(root);
        restart.Load();
        Assert.True(restart.Locked);
        Assert.False(restart.Unlock(first));
        Assert.True(restart.Unlock(second));
        Assert.True(restart.Configure(second, null));
        restart.Load();
        Assert.False(restart.Locked);
        Assert.False(restart.Configured);
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public void RepeatedFailuresDelayFurtherAttempts()
    {
        var clock = new Clock();
        var access = new DesktopEditLock(root, clock);
        access.Load();
        var password = Guid.NewGuid().ToString();
        Assert.True(access.Configure("", password));
        for (var i = 0; i < 5; i++) Assert.False(access.Unlock("wrong"));
        Assert.True(access.Waiting);
        Assert.False(access.Unlock(password));
        clock.Seconds += 30;
        Assert.True(access.Unlock(password));
    }

    [Fact]
    public void DamagedProfileRemainsReadOnly()
    {
        var access = new DesktopEditLock(root);
        access.Load();
        var password = Guid.NewGuid().ToString();
        Assert.True(access.Configure("", password));
        File.WriteAllBytes(Assert.Single(Directory.GetFiles(root)), [1, 2]);
        Assert.Throws<EndOfStreamException>(() => access.Load());
        Assert.False(access.Available);
        Assert.True(access.Locked);
        Assert.False(access.Unlock(password));
        Assert.False(access.Configure("", password));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
