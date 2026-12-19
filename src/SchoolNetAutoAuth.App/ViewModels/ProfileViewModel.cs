using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SchoolNetAutoAuth.App.Services;

namespace SchoolNetAutoAuth.App.ViewModels;

/// <summary>「我的」：校园网账号密码、Edge 诊断目录、运行日志，以及版本信息。</summary>
public partial class ProfileViewModel : ViewModelBase
{
    private readonly AppController _controller;
    private readonly DialogService _dialogs;
    private readonly SystemActionService _systemActions;

    [ObservableProperty] public partial string Username { get; set; } = string.Empty;
    [ObservableProperty] public partial string Password { get; set; } = string.Empty;
    [ObservableProperty] public partial string CredentialHint { get; set; } = string.Empty;

    public ProfileViewModel(AppController controller, DialogService dialogs, SystemActionService systemActions)
    {
        _controller = controller;
        _dialogs = dialogs;
        _systemActions = systemActions;
        CurrentVersion = "v" + (typeof(App).Assembly.GetName().Version ?? new Version(1, 0)).ToString(3);
        _ = LoadUsernameAsync();
    }

    public string CurrentVersion { get; }
    public string LogPath => _systemActions.LogPath;
    public string EdgeProfilePath => _systemActions.EdgeProfilePath;

    private async Task LoadUsernameAsync()
    {
        var stored = await _controller.GetStoredUsernameAsync();
        Dispatch(() =>
        {
            if (stored is null) return;
            Username = stored;
            CredentialHint = stored.Length == 0 ? "已保存密码（账号留空）" : $"已保存账号 {stored}";
        });
    }

    [RelayCommand]
    private async Task SaveCredentialAsync()
    {
        try
        {
            await _controller.SaveCredentialAsync(Username, Password);
            Password = string.Empty;
            CredentialHint = "已写入 Windows 凭据管理器";
            await _dialogs.ShowInfoAsync("账号与密码", "已保存到 Windows 凭据管理器。");
        }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("无法保存凭据", ex.Message); }
    }

    [RelayCommand]
    private async Task DeleteCredentialAsync()
    {
        if (!await _dialogs.ConfirmAsync("删除凭据", "确认删除已保存的校园网凭据？", "删除")) return;
        await _controller.DeleteCredentialAsync();
        Username = string.Empty;
        CredentialHint = "凭据已删除";
    }

    [RelayCommand] private void OpenLogDirectory() => _systemActions.OpenDataDirectory();
    [RelayCommand] private void OpenEdgeProfileDirectory() => _systemActions.OpenEdgeProfileDirectory();
}
