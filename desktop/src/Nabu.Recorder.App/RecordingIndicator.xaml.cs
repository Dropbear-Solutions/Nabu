using System.Windows;
using System.Windows.Interop;
using Nabu.Recorder.Windows.Desktop;

namespace Nabu.Recorder.App;

/// <summary>The small "recording" sign at the top of the primary screen, which no screenshot ever shows (CAP-13).</summary>
public partial class RecordingIndicator : Window
{
    public RecordingIndicator()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DisplaySettings.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) =>
        {
            Left = SystemParameters.WorkArea.Left + ((SystemParameters.WorkArea.Width - ActualWidth) / 2);
            Top = SystemParameters.WorkArea.Top + 8;
        };
    }
}
