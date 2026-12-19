using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace SchoolNetAutoAuth.App.Controls;

/// <summary>密码输入框：右侧自绘小眼睛，切换明文/密文，位置不受系统模板影响。</summary>
public sealed partial class PasswordEntryBox : UserControl
{
    public static readonly DependencyProperty PasswordProperty = DependencyProperty.Register(
        nameof(Password),
        typeof(string),
        typeof(PasswordEntryBox),
        new PropertyMetadata(string.Empty, OnPasswordPropertyChanged));

    private bool _syncing;

    public PasswordEntryBox()
    {
        InitializeComponent();
    }

    /// <summary>密码明文；与 PasswordBox / TextBox 双向同步。</summary>
    public string Password
    {
        get => (string)GetValue(PasswordProperty);
        set => SetValue(PasswordProperty, value);
    }

    private static void OnPasswordPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not PasswordEntryBox box || box._syncing) return;
        var value = args.NewValue as string ?? string.Empty;
        box._syncing = true;
        try
        {
            if (box.InnerPassword.Password != value) box.InnerPassword.Password = value;
            if (box.InnerPlain.Text != value) box.InnerPlain.Text = value;
        }
        finally
        {
            box._syncing = false;
        }
    }

    private void InnerPassword_PasswordChanged(object sender, RoutedEventArgs e) => Push(InnerPassword.Password);

    private void InnerPlain_TextChanged(object sender, TextChangedEventArgs e) => Push(InnerPlain.Text);

    private void Push(string value)
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            Password = value;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        var reveal = InnerPlain.Visibility != Visibility.Visible;
        InnerPlain.Text = InnerPassword.Password;
        InnerPlain.Visibility = reveal ? Visibility.Visible : Visibility.Collapsed;
        InnerPassword.Visibility = reveal ? Visibility.Collapsed : Visibility.Visible;
        RevealGlyph.Glyph = reveal ? "\uE8F4" : "\uE7B3";
        var tooltip = reveal ? "隐藏密码" : "显示密码";
        ToolTipService.SetToolTip(RevealButton, tooltip);
        AutomationProperties.SetName(RevealButton, tooltip);
        if (reveal)
        {
            InnerPlain.Focus(FocusState.Programmatic);
            InnerPlain.SelectionStart = InnerPlain.Text.Length;
        }
        else
        {
            InnerPassword.Focus(FocusState.Programmatic);
        }
    }
}
