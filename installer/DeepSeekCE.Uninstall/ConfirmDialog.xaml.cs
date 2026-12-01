using System.Windows;

namespace DeepSeekCE.Uninstall;

public partial class ConfirmDialog : Window
{
    private const string ConfirmPhrase = "我确定删除对话记录";

    public ConfirmDialog()
    {
        InitializeComponent();
    }

    public string ConfirmationText => Input.Text;

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!string.Equals(Input.Text.Trim(), ConfirmPhrase, StringComparison.Ordinal))
        {
            ErrorText.Text = "输入不匹配，请完整输入上面的短语。";
            return;
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
