using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Windows.Desktop;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace Nabu.Recorder.Windows.Automation;

/// <summary>
/// DSK-02 (ADR 0068): UI Automation on a thread of its own in the multithreaded apartment, as Microsoft recommends for
/// clients: calls into a program that does not answer then block only this thread, never the hooks or the interface,
/// and Windows' own time limits (two seconds) end them. Each request has a time limit too; a request that runs out
/// answers nothing, and the step is recorded without the control.
/// </summary>
internal sealed class UiAutomationWorker : IDisposable
{
    /// <summary>How long one request may take before the step goes on without it.</summary>
    public static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(2);

    /// <summary>How long reading the screen for redaction may take; what is not read by then makes the result incomplete.</summary>
    public static readonly TimeSpan ScreenTextLimit = TimeSpan.FromMilliseconds(1500);

    private const int MaxScreenTexts = 2000;

    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _thread;
    private IUIAutomation2? _automation;
    private IUIAutomationCacheRequest? _elementCache;
    private IUIAutomationCacheRequest? _textCache;
    private IUIAutomationCacheRequest? _secretCache;
    private IUIAutomationCondition? _onScreenText;
    private IUIAutomationCondition? _onScreenSecret;

    public UiAutomationWorker()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Nabu UI Automation" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public Task<ElementSnapshot?> ElementAtAsync(PixelPoint point, CancellationToken cancellationToken) =>
        RunAsync(RequestLimit, automation =>
            Snapshot(automation.ElementFromPointBuildCache(new System.Drawing.Point(point.X, point.Y), _elementCache!)), cancellationToken);

    public Task<ElementSnapshot?> FocusedElementAsync(CancellationToken cancellationToken) =>
        RunAsync(RequestLimit, automation => Snapshot(automation.GetFocusedElementBuildCache(_elementCache!)), cancellationToken);

    /// <summary>For the UI tests: the control with <paramref name="automationId"/> in <paramref name="window"/>.</summary>
    internal Task<ElementSnapshot?> FindAsync(nint window, string automationId, CancellationToken cancellationToken) =>
        RunAsync(RequestLimit, automation =>
        {
            var root = automation.ElementFromHandle((HWND)window);
            var condition = automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_AutomationIdPropertyId, automationId);
            return Snapshot(root?.FindFirstBuildCache(TreeScope.TreeScope_Descendants, condition, _elementCache!));
        }, cancellationToken);

    /// <summary>The control's value with ValuePattern; never for a password control, which is checked again here.</summary>
    public Task<string?> ReadValueAsync(ElementSnapshot element, CancellationToken cancellationToken)
    {
        if (element.IsPassword || element.Handle is not IUIAutomationElement native)
        {
            return Task.FromResult<string?>(null);
        }

        return RunAsync(RequestLimit, _ =>
        {
            if (native.CurrentIsPassword)
            {
                return null;
            }

            return native.GetCurrentPattern(UIA_PATTERN_ID.UIA_ValuePatternId) is IUIAutomationValuePattern value ? Text(value.CurrentValue) : null;
        }, cancellationToken);
    }

    public Task<bool?> ReadToggleAsync(ElementSnapshot element, CancellationToken cancellationToken)
    {
        if (element.Handle is not IUIAutomationElement native)
        {
            return Task.FromResult<bool?>(null);
        }

        return RunAsync<bool?>(RequestLimit, _ =>
        {
            if (native.GetCurrentPattern(UIA_PATTERN_ID.UIA_TogglePatternId) is IUIAutomationTogglePattern toggle)
            {
                return toggle.CurrentToggleState == ToggleState.ToggleState_On;
            }

            return native.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern item ? (bool)item.CurrentIsSelected : null;
        }, cancellationToken);
    }

    /// <summary>
    /// PRV-04, PRV-05: the controls in the windows that show in <paramref name="area"/>, front to back, with their names and
    /// values, for redaction. Window titles are added when the policy has window rules. PRV-01: password controls are
    /// found in a search of their own that never asks for a value, so UI Automation is never asked for theirs. DSK-07:
    /// the windows of excluded apps are not looked into (the recorder blacks them out).
    /// </summary>
    public async Task<ScreenTextResult> ScreenTextAsync(CaptureArea area, WindowSnapshot window, RedactionPolicy policy, ExcludedApps excluded, CancellationToken cancellationToken)
    {
        var windows = area.Mode == CaptureMode.Window
            ? [((HWND)window.Handle, window.Title ?? string.Empty, window.Frame)]
            : NativeWindows.TitledWindows()
                .Where(w => !w.Frame.Intersect(area.Bounds).IsEmpty && !excluded.IsExcluded(NativeWindows.ProcessName(w.Window)))
                .ToList();
        var texts = new List<ScreenText>();
        if (policy.WindowNames.Count > 0)
        {
            texts.AddRange(windows.Select(w => new ScreenText(w.Frame, ScreenTextKind.Window, w.Title)));
        }

        if (!policy.StrictMode && policy.ControlNames.Count == 0)
        {
            return new ScreenTextResult(texts, Complete: true);
        }

        var (found, complete) = await RunAsync<(List<ScreenText>? Found, bool Complete)>(ScreenTextLimit + RequestLimit, automation =>
        {
            var found = new List<ScreenText>();
            var clock = Stopwatch.StartNew();
            foreach (var (handle, _, _) in windows)
            {
                if (clock.Elapsed > ScreenTextLimit || found.Count >= MaxScreenTexts)
                {
                    return (found, false);
                }

                var root = automation.ElementFromHandle(handle);
                foreach (var elements in new[]
                {
                    root?.FindAllBuildCache(TreeScope.TreeScope_Subtree, _onScreenText!, _textCache!),
                    root?.FindAllBuildCache(TreeScope.TreeScope_Subtree, _onScreenSecret!, _secretCache!),
                })
                {
                    for (var i = 0; i < (elements?.Length ?? 0) && found.Count < MaxScreenTexts; i++)
                    {
                        if (ScreenTextOf(elements!.GetElement(i)) is { } text && !text.Bounds.Intersect(area.Bounds).IsEmpty)
                        {
                            found.Add(text);
                        }
                    }
                }
            }

            return (found, true);
        }, cancellationToken);

        if (found is null)
        {
            return new ScreenTextResult(texts, Complete: false);
        }

        texts.AddRange(found);
        return new ScreenTextResult(texts, complete);
    }

    public void Dispose()
    {
        _work.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        _automation = (IUIAutomation2)new CUIAutomation8();
        _automation.ConnectionTimeout = (uint)RequestLimit.TotalMilliseconds;
        _automation.TransactionTimeout = (uint)RequestLimit.TotalMilliseconds;

        _elementCache = _automation.CreateCacheRequest();
        foreach (var property in new[]
        {
            UIA_PROPERTY_ID.UIA_NamePropertyId, UIA_PROPERTY_ID.UIA_ControlTypePropertyId, UIA_PROPERTY_ID.UIA_AutomationIdPropertyId,
            UIA_PROPERTY_ID.UIA_ClassNamePropertyId, UIA_PROPERTY_ID.UIA_IsPasswordPropertyId, UIA_PROPERTY_ID.UIA_BoundingRectanglePropertyId,
            UIA_PROPERTY_ID.UIA_ProcessIdPropertyId,
        })
        {
            _elementCache.AddProperty(property);
        }

        // PRV-01: the value is asked for only of controls that are not password controls; those have a cache without it.
        _textCache = _automation.CreateCacheRequest();
        _secretCache = _automation.CreateCacheRequest();
        foreach (var property in new[]
        {
            UIA_PROPERTY_ID.UIA_NamePropertyId, UIA_PROPERTY_ID.UIA_ControlTypePropertyId, UIA_PROPERTY_ID.UIA_AutomationIdPropertyId,
            UIA_PROPERTY_ID.UIA_IsPasswordPropertyId, UIA_PROPERTY_ID.UIA_BoundingRectanglePropertyId,
        })
        {
            _textCache.AddProperty(property);
            _secretCache.AddProperty(property);
        }

        _textCache.AddProperty(UIA_PROPERTY_ID.UIA_ValueValuePropertyId);
        _textCache.AutomationElementMode = AutomationElementMode.AutomationElementMode_None;
        _secretCache.AutomationElementMode = AutomationElementMode.AutomationElementMode_None;
        var onScreen = _automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_IsOffscreenPropertyId, false);
        _onScreenText = _automation.CreateAndCondition(onScreen, _automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_IsPasswordPropertyId, false));
        _onScreenSecret = _automation.CreateAndCondition(onScreen, _automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_IsPasswordPropertyId, true));

        foreach (var work in _work.GetConsumingEnumerable())
        {
            work();
        }
    }

    private async Task<T?> RunAsync<T>(TimeSpan limit, Func<IUIAutomation2, T?> work, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Work()
        {
            try
            {
                answer.TrySetResult(work(_automation!));
            }
            catch (COMException)
            {
                // The element went away, the program did not answer in time, or it refused: no answer.
                answer.TrySetResult(default);
            }
            catch (InvalidCastException)
            {
                answer.TrySetResult(default);
            }
            catch (UnauthorizedAccessException)
            {
                answer.TrySetResult(default);
            }
        }

        try
        {
            _work.Add(Work, cancellationToken);
            return await answer.Task.WaitAsync(limit, cancellationToken);
        }
        catch (TimeoutException)
        {
            return default;
        }
        catch (InvalidOperationException)
        {
            // The worker is shutting down.
            return default;
        }
    }

    private static ElementSnapshot? Snapshot(IUIAutomationElement? element)
    {
        if (element is null)
        {
            return null;
        }

        return new ElementSnapshot(
            Text(element.CachedName),
            ControlTypes.Name((int)element.CachedControlType),
            Text(element.CachedAutomationId),
            Text(element.CachedClassName),
            element.CachedIsPassword,
            NativeWindows.Rect(element.CachedBoundingRectangle))
        {
            Handle = element,
            ProcessId = element.CachedProcessId,
        };
    }

    private static ScreenText? ScreenTextOf(IUIAutomationElement element)
    {
        var bounds = NativeWindows.Rect(element.CachedBoundingRectangle);
        if (bounds.IsEmpty)
        {
            return null;
        }

        var isPassword = (bool)element.CachedIsPassword;
        var value = isPassword ? null : element.GetCachedPropertyValue(UIA_PROPERTY_ID.UIA_ValueValuePropertyId) as string;
        return new ScreenText(bounds, ScreenTextKind.Control, Text(element.CachedName), value, Text(element.CachedAutomationId), isPassword);
    }

    /// <summary>The text of a BSTR UI Automation returned, which the caller frees.</summary>
    private static string? Text(BSTR text)
    {
        try
        {
            var value = text.ToString();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        finally
        {
            Marshal.FreeBSTR(text);
        }
    }
}
