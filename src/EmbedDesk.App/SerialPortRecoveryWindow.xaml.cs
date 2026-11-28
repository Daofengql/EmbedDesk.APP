using System.Windows;
using EmbedDesk.Core.Abstractions;

namespace EmbedDesk.App;

public partial class SerialPortRecoveryWindow : Window
{
    public SerialPortRecoveryWindow(string portName, IReadOnlyList<SerialPortLockOwner> owners)
    {
        InitializeComponent();
        WindowTheme.ApplyDarkTitleBar(this);
        TargetText.Text = $"强制获取 {portName} 的访问权限";
        OwnersList.ItemsSource = owners.Select(owner => $"{owner.ProcessName}  ·  PID {owner.ProcessId}  ·  {owner.HandleCount} 个句柄");
    }

    private void Release_Click(object sender, RoutedEventArgs e)
    {
        if (RiskAcknowledged.IsChecked == true) DialogResult = true;
    }
}
