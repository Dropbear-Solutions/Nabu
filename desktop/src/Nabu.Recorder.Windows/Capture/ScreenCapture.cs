using System.Runtime.InteropServices;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Recording;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.WinRT.Direct3D11;
using Windows.Win32.System.WinRT.Graphics.Capture;
using WinRT;

namespace Nabu.Recorder.Windows.Capture;

/// <summary>
/// DSK-03 (ADR 0068): one frame of a monitor or a window with Windows.Graphics.Capture, copied from the GPU into BGRA
/// pixels. A window is captured on its own, so what covers it (another program's window, a notification) is not in the
/// step. Windows excluded from capture (CAP-13: the recorder's own windows) are never in a frame. Where
/// Windows.Graphics.Capture is not available (no GPU device, a remote session that refuses it) the screen is copied
/// with GDI, which also leaves excluded windows out.
/// </summary>
internal sealed partial class ScreenCapture : IDisposable
{
    /// <summary>How long to wait for the first frame.</summary>
    public static readonly TimeSpan FrameLimit = TimeSpan.FromSeconds(1);

    private static readonly Guid GraphicsCaptureItemId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid GraphicsCaptureItemInteropId = typeof(IGraphicsCaptureItemInterop).GUID;
    private static readonly Guid DxgiInterfaceAccessId = typeof(IDirect3DDxgiInterfaceAccess).GUID;
    private static readonly Guid Texture2DId = typeof(ID3D11Texture2D).GUID;

    /// <summary>IGraphicsCaptureSession3 (Windows 10 2104 and later), for IsBorderRequired, which the 19041 projection does not have.</summary>
    private static readonly Guid CaptureSession3Id = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _direct3D;
    private bool _graphicsCapture = true;

    public async Task<CapturedFrame?> CaptureMonitorAsync(PixelRect monitorBounds, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var monitor = PInvoke.MonitorFromPoint(new System.Drawing.Point(monitorBounds.Center.X, monitorBounds.Center.Y), MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONULL);
            if (!monitor.IsNull && TryItem(monitor, default) is { } item)
            {
                if (await GraphicsCaptureAsync(item, monitorBounds, cancellationToken) is { } frame)
                {
                    return frame;
                }
            }

            return CopyScreen(monitorBounds);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CapturedFrame?> CaptureWindowAsync(nint window, PixelRect frameBounds, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (TryItem(default, (HWND)window) is { } item && await GraphicsCaptureAsync(item, frameBounds, cancellationToken) is { } frame)
            {
                // DSK-07: the window alone, without what covers it; a copy of the screen below has what is on top too.
                return frame with { WindowOnly = true };
            }

            return CopyScreen(frameBounds);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        (_direct3D as IDisposable)?.Dispose();
        _gate.Dispose();
    }

    private unsafe GraphicsCaptureItem? TryItem(HMONITOR monitor, HWND window)
    {
        if (!_graphicsCapture || !GraphicsCaptureSession.IsSupported() || !EnsureDevice())
        {
            return null;
        }

        nint name = 0, factory = 0;
        try
        {
            const string ClassName = "Windows.Graphics.Capture.GraphicsCaptureItem";
            Marshal.ThrowExceptionForHR(WindowsCreateString(ClassName, (uint)ClassName.Length, out name));
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, GraphicsCaptureItemInteropId, out factory));
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory);
            var id = GraphicsCaptureItemId;
            void* item;
            var result = monitor.IsNull ? interop.CreateForWindow(window, &id, out item) : interop.CreateForMonitor(monitor, &id, out item);
            if (result.Failed || item is null)
            {
                return null;
            }

            try
            {
                return GraphicsCaptureItem.FromAbi((nint)item);
            }
            finally
            {
                Marshal.Release((nint)item);
            }
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (factory != 0)
            {
                Marshal.Release(factory);
            }

            if (name != 0)
            {
                _ = WindowsDeleteString(name);
            }
        }
    }

    private bool EnsureDevice()
    {
        if (_direct3D is not null)
        {
            return true;
        }

        var created = PInvoke.D3D11CreateDevice(
            null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, default, D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            [], PInvoke.D3D11_SDK_VERSION, out var device, out _, out var context);
        if (created.Failed)
        {
            _graphicsCapture = false;
            return false;
        }

        if (PInvoke.CreateDirect3D11DeviceFromDXGIDevice((IDXGIDevice)device, out var inspectable).Failed)
        {
            _graphicsCapture = false;
            return false;
        }

        var pointer = Marshal.GetIUnknownForObject(inspectable);
        try
        {
            _direct3D = MarshalInterface<IDirect3DDevice>.FromAbi(pointer);
        }
        finally
        {
            Marshal.Release(pointer);
        }

        _device = device;
        _context = context;
        return true;
    }

    private async Task<CapturedFrame?> GraphicsCaptureAsync(GraphicsCaptureItem item, PixelRect screenBounds, CancellationToken cancellationToken)
    {
        try
        {
            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_direct3D, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
            using var session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            HideBorder(session);

            var arrived = new TaskCompletionSource<Direct3D11CaptureFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            pool.FrameArrived += (sender, _) =>
            {
                var next = sender.TryGetNextFrame();
                if (next is not null && !arrived.TrySetResult(next))
                {
                    next.Dispose();
                }
            };
            session.StartCapture();
            using var frame = await arrived.Task.WaitAsync(FrameLimit, cancellationToken);
            return Copy(frame, screenBounds);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    /// <summary>Windows draws a yellow border round what is captured; the recorder takes one frame, so it asks for none.</summary>
    private static unsafe void HideBorder(GraphicsCaptureSession session)
    {
        var pointer = ((IWinRTObject)session).NativeObject.ThisPtr;
        if (Marshal.QueryInterface(pointer, CaptureSession3Id, out var session3) != 0)
        {
            return;
        }

        try
        {
            // IInspectable has six methods; put_IsBorderRequired is the eighth entry. Refused without borderless access.
            var table = *(void***)session3;
            _ = ((delegate* unmanaged[Stdcall]<nint, byte, int>)table[7])(session3, 0);
        }
        finally
        {
            Marshal.Release(session3);
        }
    }

    private unsafe CapturedFrame? Copy(Direct3D11CaptureFrame frame, PixelRect screenBounds)
    {
        var surface = ((IWinRTObject)frame.Surface).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surface, DxgiInterfaceAccessId, out var accessPointer));
        ID3D11Texture2D texture;
        try
        {
            var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(accessPointer);
            var id = Texture2DId;
            Marshal.ThrowExceptionForHR(access.GetInterface(&id, out var texturePointer));
            try
            {
                texture = (ID3D11Texture2D)Marshal.GetObjectForIUnknown((nint)texturePointer);
            }
            finally
            {
                Marshal.Release((nint)texturePointer);
            }
        }
        finally
        {
            Marshal.Release(accessPointer);
        }

        D3D11_TEXTURE2D_DESC description;
        texture.GetDesc(&description);
        var width = (int)Math.Min(description.Width, (uint)frame.ContentSize.Width);
        var height = (int)Math.Min(description.Height, (uint)frame.ContentSize.Height);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var staging = description;
        staging.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        staging.BindFlags = 0;
        staging.CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        staging.MiscFlags = 0;
        staging.MipLevels = 1;
        staging.ArraySize = 1;
        staging.SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 };
        _device!.CreateTexture2D(staging, null, out var copy);
        var resource = (ID3D11Resource)copy;
        _context!.CopyResource(resource, (ID3D11Resource)texture);
        _context.Map(resource, 0, D3D11_MAP.D3D11_MAP_READ, 0, out var mapped);
        try
        {
            var rowBytes = width * 4;
            var pixels = new byte[rowBytes * height];
            fixed (byte* target = pixels)
            {
                for (var row = 0; row < height; row++)
                {
                    Buffer.MemoryCopy((byte*)mapped.pData + ((long)row * mapped.RowPitch), target + ((long)row * rowBytes), rowBytes, rowBytes);
                }
            }

            return new CapturedFrame(pixels, width, height, rowBytes, screenBounds with { Width = width, Height = height });
        }
        finally
        {
            _context.Unmap(resource, 0);
        }
    }

    /// <summary>GDI: a copy of part of the screen, for when Windows.Graphics.Capture cannot be used.</summary>
    private static unsafe CapturedFrame? CopyScreen(PixelRect bounds)
    {
        if (bounds.IsEmpty)
        {
            return null;
        }

        var screen = PInvoke.GetDC(default);
        var memory = PInvoke.CreateCompatibleDC(screen);
        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = bounds.Width,
                biHeight = -bounds.Height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            },
        };
        var bitmap = PInvoke.CreateDIBSection(memory, &info, DIB_USAGE.DIB_RGB_COLORS, out var bits, default, 0);
        try
        {
            if (bitmap.IsNull)
            {
                return null;
            }

            var previous = PInvoke.SelectObject(memory, (HGDIOBJ)bitmap.Value);
            var copied = PInvoke.BitBlt(memory, 0, 0, bounds.Width, bounds.Height, screen, bounds.X, bounds.Y, ROP_CODE.SRCCOPY | ROP_CODE.CAPTUREBLT);
            PInvoke.SelectObject(memory, previous);
            if (!copied)
            {
                return null;
            }

            var rowBytes = bounds.Width * 4;
            var pixels = new byte[rowBytes * bounds.Height];
            Marshal.Copy((nint)bits, pixels, 0, pixels.Length);
            return new CapturedFrame(pixels, bounds.Width, bounds.Height, rowBytes, bounds);
        }
        finally
        {
            if (!bitmap.IsNull)
            {
                PInvoke.DeleteObject((HGDIOBJ)bitmap.Value);
            }

            PInvoke.DeleteDC(memory);
            _ = PInvoke.ReleaseDC(default, screen);
        }
    }

    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WindowsCreateString(string sourceString, uint length, out nint text);

    [LibraryImport("combase.dll")]
    private static partial int WindowsDeleteString(nint text);

    [LibraryImport("combase.dll")]
    private static partial int RoGetActivationFactory(nint activatableClassId, in Guid iid, out nint factory);
}
