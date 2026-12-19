using SchoolNetAutoAuth.App.Services;

namespace SchoolNetAutoAuth.App.Tests;

/// <summary>2.4.0：课程表不再自动放大，普通页面与课程表各记一套窗口尺寸。</summary>
public sealed class WindowLayoutStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "snaa-layout-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Load_WithoutFile_ReturnsDefaultLayout()
    {
        var layout = new WindowLayoutStore(_directory).Load();

        Assert.Equal(WindowLayout.CreateDefault(), layout);
    }

    [Fact]
    public void Save_ThenLoad_KeepsBothSlotsSeparately()
    {
        var store = new WindowLayoutStore(_directory);
        store.Save(new WindowLayout(1100, 720, 860, 640));

        var layout = store.Load();

        Assert.Equal(1100, layout.DefaultWidth);
        Assert.Equal(720, layout.DefaultHeight);
        Assert.Equal(860, layout.ScheduleWidth);
        Assert.Equal(640, layout.ScheduleHeight);
    }

    [Fact]
    public void Save_WithScheduleSlotZero_MeansNotYetRemembered()
    {
        var store = new WindowLayoutStore(_directory);
        store.Save(new WindowLayout(1180, 760, 0, 0));

        Assert.Equal(0, store.Load().ScheduleWidth);
    }

    [Fact]
    public void Save_WhenDirectoryIsMissing_CreatesIt()
    {
        var nested = Path.Combine(_directory, "a", "b");
        new WindowLayoutStore(nested).Save(new WindowLayout(1024, 700, 900, 600));

        Assert.True(File.Exists(Path.Combine(nested, "window-layout.json")));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
        catch (Exception) { }
    }
}
