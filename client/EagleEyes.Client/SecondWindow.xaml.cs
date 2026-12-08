using System.Windows;
using EagleEyes.Client.ViewModels;

namespace EagleEyes.Client;

/// <summary>
/// Second operator window. It can be dragged to any screen. On open it is placed at the right edge of the
/// primary screen when the virtual desktop is wider than the primary screen (assumes the second monitor is
/// to the right; this heuristic is unverified on real multi-monitor hardware and is not DPI-aware).
/// </summary>
public partial class SecondWindow : Window
{
    public SecondWindow(SecondWindowViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();

        if (SystemParameters.VirtualScreenWidth > SystemParameters.PrimaryScreenWidth)
        {
            Left = SystemParameters.PrimaryScreenWidth;
            Top = SystemParameters.VirtualScreenTop;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }
}
