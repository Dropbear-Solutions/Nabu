using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using DevExpress.Xpf.Core;
using Nabu.Recorder.Windows.Desktop;

namespace Nabu.Recorder.App;

/// <summary>The recorder's window. Closing it hides it; the recorder keeps running in the notification area.</summary>
public partial class MainWindow : ThemedWindow
{
    public MainWindow()
    {
        InitializeComponent();

        // CAP-13: the recorder's windows are never in a step's screenshot.
        SourceInitialized += (_, _) => DisplaySettings.ExcludeFromCapture(new WindowInteropHelper(this).Handle);

        // CAP-13 (ADR 0085): nor is the tray icon's menu, a window of its own each time it opens. The app's watch on its
        // windows also catches it; this does so the moment it opens.
        TrayMenu.Opened += (_, _) =>
        {
            if (TrayMenu.Child is { } child && PresentationSource.FromVisual(child) is HwndSource source)
            {
                DisplaySettings.ExcludeFromCapture(source.Handle);
            }
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
        base.OnClosing(e);
    }
}
