using System.Windows;
using EagleEyes.Client.ViewModels;

namespace EagleEyes.Client;

public partial class MainWindow : Window
{
    private readonly Func<SecondWindow> _secondWindowFactory;
    private SecondWindow? _second;

    public MainWindow(ShellViewModel viewModel, Func<SecondWindow> secondWindowFactory)
    {
        _secondWindowFactory = secondWindowFactory;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnOpenSecondWindow(object sender, RoutedEventArgs e)
    {
        if (_second is { IsLoaded: true }) { _second.Activate(); return; }
        _second = _secondWindowFactory();
        _second.Closed += (_, _) => _second = null;
        _second.Show();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _second?.Close();
    }
}
