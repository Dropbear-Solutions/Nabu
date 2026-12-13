using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Nabu.Recorder.Windows.Desktop;

namespace Nabu.Recorder.TestApp;

public partial class MainWindow : Window
{
    /// <summary>Started with this argument, the window is magenta and excluded from capture as the recorder's own windows are (CAP-13).</summary>
    public const string ExcludeFromCapture = "--exclude-from-capture";

    public MainWindow()
    {
        InitializeComponent();
        if (Environment.GetCommandLineArgs().Contains(ExcludeFromCapture))
        {
            Title = "Nabu test app (excluded)";
            Background = Brushes.Magenta;
            SourceInitialized += (_, _) => DisplaySettings.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
        }
    }

    private void OnSignIn(object sender, RoutedEventArgs e) => Status.Text = "Signed in as " + FileName.Text;
}
