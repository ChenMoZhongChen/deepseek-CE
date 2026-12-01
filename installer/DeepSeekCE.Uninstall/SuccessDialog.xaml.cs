using System.Windows;

namespace DeepSeekCE.Uninstall;

public partial class SuccessDialog : Window
{
    public SuccessDialog()
    {
        InitializeComponent();
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Close();
}
