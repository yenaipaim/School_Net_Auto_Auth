using System.Text.Json;

namespace SchoolNetAutoAuth.App.Services;

/// <summary>
/// 窗口尺寸记忆：普通页面与课程表各记一套，互不影响。
/// 课程表不再在进入时自动放大，用户拖多大就记多大。
/// </summary>
public sealed record WindowLayout(int DefaultWidth, int DefaultHeight, int ScheduleWidth, int ScheduleHeight)
{
    public const string DefaultSlot = "default";
    public const string ScheduleSlot = "schedule";

    public static WindowLayout CreateDefault() => new(1180, 760, 0, 0);
}

/// <summary>窗口尺寸的落盘存储，失败一律静默（尺寸记不住不影响主流程）。</summary>
public sealed class WindowLayoutStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;

    public WindowLayoutStore(string rootDirectory)
    {
        _path = Path.Combine(rootDirectory, "window-layout.json");
    }

    public WindowLayout Load()
    {
        try
        {
            if (!File.Exists(_path)) return WindowLayout.CreateDefault();
            var layout = JsonSerializer.Deserialize<WindowLayout>(File.ReadAllText(_path), Options);
            return layout is null || layout.DefaultWidth <= 0 || layout.DefaultHeight <= 0
                ? WindowLayout.CreateDefault()
                : layout;
        }
        catch (Exception)
        {
            return WindowLayout.CreateDefault();
        }
    }

    public void Save(WindowLayout layout)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(layout, Options));
        }
        catch (Exception)
        {
            // 只读目录/无权限时放弃记忆，不打断使用。
        }
    }
}
