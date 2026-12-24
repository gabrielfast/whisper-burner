using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using WhisperLive.Infrastructure;
using Windows.Graphics;

namespace WhisperLive.Helpers;

/// <summary>A connected screen. <paramref name="Id"/> stays the same across reconnections.</summary>
public sealed record MonitorInfo(string Id, string Name, RectInt32 Bounds, RectInt32 WorkArea, bool IsPrimary)
{
    public string Label => Bounds.Width == 0 ? Name : $"{Name} · {Bounds.Width}×{Bounds.Height}{(IsPrimary ? " (principal)" : "")}";
}

/// <summary>Lists screens with the model name they report (e.g. SAMSUNG), so a TV is recognisable.</summary>
public static class MonitorList
{
    public static IReadOnlyList<MonitorInfo> Get()
    {
        var found = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, IntPtr _, IntPtr _) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (!GetMonitorInfo(handle, ref info)) return true;

            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            var id = EnumDisplayDevices(info.Device, 0, ref device, EDD_GET_DEVICE_INTERFACE_NAME)
                ? device.DeviceId : info.Device;
            found.Add(new MonitorInfo(id, ReadModelName(id) ?? info.Device.Replace(@"\\.\", ""),
                ToRect(info.Monitor), ToRect(info.Work), (info.Flags & MONITORINFOF_PRIMARY) != 0));
            return true;
        }, IntPtr.Zero);
        return found.OrderBy(m => m.Bounds.X).ToList();
    }

    /// <summary>Reads the model name from the screen's EDID, or its hardware code when it has none.</summary>
    private static string? ReadModelName(string id)
    {
        // \\?\DISPLAY#SAM0B61#3&1d8240b6&0&UID256#{guid}
        var parts = id.Split('#');
        if (parts.Length < 3) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters");
            if (key?.GetValue("EDID") is byte[] { Length: >= 128 } edid)
                for (var i = 54; i <= 108; i += 18) // four 18-byte descriptors; type 0xFC is the name
                    if (edid[i] == 0 && edid[i + 1] == 0 && edid[i + 3] == 0xFC)
                        return Encoding.ASCII.GetString(edid, i + 5, 13).Split('\n')[0].Trim();
        }
        catch (Exception ex) { AppLogger.Warning(ex, "Failed to read monitor name"); }
        return parts[1];
    }

    private static RectInt32 ToRect(Rect r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    private const uint MONITORINFOF_PRIMARY = 1;
    private const uint EDD_GET_DEVICE_INTERFACE_NAME = 1;

    private delegate bool MonitorProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
    private static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice display, uint flags);
}
