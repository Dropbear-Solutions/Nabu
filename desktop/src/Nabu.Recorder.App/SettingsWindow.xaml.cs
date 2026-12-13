using System.Windows.Interop;
using DevExpress.Xpf.Core;
using Nabu.Recorder.Windows.Desktop;

namespace Nabu.Recorder.App;

public partial class SettingsWindow : ThemedWindow
{
    public SettingsWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DisplaySettings.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
    }
}
