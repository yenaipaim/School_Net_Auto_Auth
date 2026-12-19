using Microsoft.UI.Xaml.Controls;
using SchoolNetAutoAuth.App.ViewModels;
using SchoolNetAutoAuth.Core.Contracts;

namespace SchoolNetAutoAuth.App.Views;

public sealed partial class NetworkSettingsPage : Page
{
    public NetworkSettingsPage()
    {
        InitializeComponent();
        DataContext = App.GetService<NetworkSettingsViewModel>();
    }

    public NetworkSettingsViewModel ViewModel => (NetworkSettingsViewModel)DataContext;

    /// <summary>刚进页面就点「选择附近网络」时现场扫一次，省得先去点重新扫描。</summary>
    private void WifiFlyout_Opening(object? sender, object e)
    {
        if (ViewModel.NearbyNetworks.Count == 0 && !ViewModel.IsScanning) ViewModel.ScanCommand.Execute(null);
    }

    private void WifiList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is WifiNetwork network)
        {
            ViewModel.PickNetwork(network.Ssid);
            (PickWifiButton.Flyout as Flyout)?.Hide();
        }
    }
}
