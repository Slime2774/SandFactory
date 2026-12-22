using System.ComponentModel;
using System.Windows;

namespace SandFactory.Client;

public partial class ClientWindow : Window
{
    public ClientWindow()
    {
        InitializeComponent();
        DataContext = new ClientViewModel();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (DataContext is ClientViewModel vm)
            vm.Dispose();

        base.OnClosing(e);
    }
}