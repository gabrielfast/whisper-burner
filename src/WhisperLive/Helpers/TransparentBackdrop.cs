using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.Runtime.InteropServices;

namespace WhisperLive.Helpers;

/// <summary>Per-pixel transparent window background, which WinUI 3 does not offer built in.</summary>
public sealed class TransparentBackdrop : SystemBackdrop
{
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_NCCALCSIZE = 0x0083;
    private const uint WM_NCPAINT = 0x0085;
    private const uint WM_NCACTIVATE = 0x0086;
    private const uint WM_STYLECHANGING = 0x007C;
    private const uint WM_NCUAHDRAWCAPTION = 0x00AE;
    private const uint WM_NCUAHDRAWFRAME = 0x00AF;
    private const int GWL_STYLE = -16;
    private const int WS_CAPTION_AND_SYSMENU = 0x00C00000 | 0x00080000;
    private const uint SWP_FRAMECHANGED_ONLY = 0x0020 | 0x0001 | 0x0002 | 0x0004 | 0x0010; // no size/move/z-order/activate
    private const uint DWM_BB_ENABLE = 1;
    private const uint DWM_BB_BLURREGION = 2;
    private const int BLACK_BRUSH = 4;

    private readonly IntPtr _hwnd;
    private readonly SubclassProc _proc; // held so the native callback is not collected
    private object? _queueController;
    private Windows.UI.Composition.Compositor? _compositor;

    public TransparentBackdrop(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _proc = WindowProc;
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        EnsureSystemDispatcherQueue();
        _compositor ??= new Windows.UI.Composition.Compositor();
        target.SystemBackdrop = _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

        SetWindowSubclass(_hwnd, _proc, 1, IntPtr.Zero);
        // An off-screen blur region makes DWM honour the window's alpha without blurring anything.
        var region = CreateRectRgn(-2, -2, -1, -1);
        var blur = new DwmBlurBehind { Flags = DWM_BB_ENABLE | DWM_BB_BLURREGION, Enable = 1, Region = region };
        DwmEnableBlurBehindWindow(_hwnd, ref blur);
        DeleteObject(region);
        // Without these styles Windows has no title bar to draw, even when focus changes.
        SetWindowLong(_hwnd, GWL_STYLE, GetWindowLong(_hwnd, GWL_STYLE) & ~WS_CAPTION_AND_SYSMENU);
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_FRAMECHANGED_ONLY); // re-evaluate the frame
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        base.OnTargetDisconnected(target);
        RemoveWindowSubclass(_hwnd, _proc, 1);
        target.SystemBackdrop = null;
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, nuint id, IntPtr data)
    {
        // The client area covers the whole window, so Windows has no frame to draw.
        if (msg is WM_NCCALCSIZE or WM_NCPAINT or WM_NCUAHDRAWCAPTION or WM_NCUAHDRAWFRAME) return IntPtr.Zero;
        // The window presenter keeps restoring the title bar style; take it out again each time.
        if (msg == WM_STYLECHANGING && (int)wParam == GWL_STYLE)
        {
            var result = DefSubclassProc(hwnd, msg, wParam, lParam);
            var newStyle = Marshal.ReadInt32(lParam, sizeof(int)); // STYLESTRUCT.styleNew
            Marshal.WriteInt32(lParam, sizeof(int), newStyle & ~WS_CAPTION_AND_SYSMENU);
            return result;
        }
        // lParam -1: accept the focus change but do not repaint the title bar.
        if (msg == WM_NCACTIVATE) return DefSubclassProc(hwnd, msg, wParam, -1);
        if (msg == WM_ERASEBKGND && GetClientRect(hwnd, out var rect))
        {
            FillRect(wParam, ref rect, GetStockObject(BLACK_BRUSH)); // black GDI pixels have alpha 0
            return 1;
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private void EnsureSystemDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null || _queueController is not null) return;
        var options = new QueueOptions { Size = Marshal.SizeOf<QueueOptions>(), ThreadType = 2, ApartmentType = 2 };
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(options, out var controller));
        _queueController = controller;
    }

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, nuint id, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct QueueOptions { public int Size, ThreadType, ApartmentType; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmBlurBehind { public uint Flags; public int Enable; public IntPtr Region; public int TransitionOnMaximized; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(QueueOptions options, out IntPtr controller);
    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, nuint id, IntPtr data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref DwmBlurBehind blur);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);
    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);
    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref Rect rect, IntPtr brush);
}
