using System.Windows;
using EmbedDesk.Core.Models;

namespace EmbedDesk.App;

public partial class RemoteCredentialPromptWindow : Window
{
    public RemoteCredentialPromptWindow(RemoteConnectionProfile profile, string credentialKind)
    {
        InitializeComponent();
        WindowTheme.ApplyDarkTitleBar(this);
        CredentialKind = credentialKind;
        Title = credentialKind == "s3" ? "输入 S3 凭据" : "输入远程连接凭据";
        TargetText.Text = profile.Protocol == RemoteProtocol.S3
            ? $"S3 配置：{profile.Name} · {profile.EndpointSummary}"
            : $"{profile.Name} · {profile.Protocol.ToString().ToUpperInvariant()} · {profile.EndpointSummary}";
        SecretLabel.Text = credentialKind switch
        {
            "private_key_passphrase" => "私钥口令",
            "s3" => "Secret Access Key",
            _ => "密码"
        };
        AccessKeyPanel.Visibility = credentialKind == "s3" ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => (credentialKind == "s3" ? (UIElement)AccessKeyIdBox : SecretBox).Focus();
    }

    public string CredentialKind { get; }
    public string AccessKeyId => AccessKeyIdBox.Text.Trim();
    public string Secret => SecretBox.Password;

    private void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (Secret.Length == 0 || (CredentialKind == "s3" && AccessKeyId.Length == 0))
        {
            MessageBox.Show(this, "请填写完整凭据。", "凭据不完整", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
