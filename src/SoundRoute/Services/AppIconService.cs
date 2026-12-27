using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoundRoute.Services;

/// <summary>
/// Extracts and caches application icons strictly from local executable files.
/// Never performs network requests or sends icon data externally.
/// Returns a frozen generic vector icon when extraction is unavailable.
/// </summary>
public sealed class AppIconService
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly ConcurrentDictionary<string, ImageSource> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ImageSource _genericIcon;
    private readonly ImageSource _systemIcon;

    public AppIconService()
    {
        _genericIcon = CreateGenericAppIcon();
        _systemIcon = CreateSystemSoundIcon();
    }

    /// <summary>
    /// Resolves the local executable path for a process ID without throwing.
    /// Uses QueryFullProcessImageName (works across bitness/integrity better than Process.MainModule).
    /// </summary>
    public static string? TryResolveExecutablePath(uint processId)
    {
        if (processId == 0)
            return null;

        var handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (handle != IntPtr.Zero)
            {
                var buffer = new StringBuilder(1024);
                var capacity = buffer.Capacity;
                if (QueryFullProcessImageName(handle, 0, buffer, ref capacity) && capacity > 0)
                {
                    var path = buffer.ToString(0, capacity);
                    if (File.Exists(path))
                        return path;
                }
            }
        }
        catch
        {
            // Fall through to Process.MainModule fallback.
        }
        finally
        {
            if (handle != IntPtr.Zero)
                CloseHandle(handle);
        }

        try
        {
            using var proc = Process.GetProcessById((int)processId);
            var modulePath = proc.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(modulePath) && File.Exists(modulePath))
                return modulePath;
        }
        catch
        {
            // Protected/exited process.
        }

        return null;
    }

    /// <summary>
    /// Returns a cached frozen ImageSource for the given executable path (or generic fallback).
    /// Safe to call from a background thread.
    /// </summary>
    public ImageSource GetIcon(string? executablePath, bool isSystemSounds = false)
    {
        if (isSystemSounds)
            return _systemIcon;

        if (string.IsNullOrWhiteSpace(executablePath))
            return _genericIcon;

        // Bound the cache: one frozen 32x32 icon per distinct exe
        // ever seen would otherwise accumulate for the whole run.
        // Clearing at 256 (~1 MB of bitmaps) just re-extracts on
        // next sight; icons currently on screen keep their source.
        if (_iconCache.Count >= 256 && !_iconCache.ContainsKey(executablePath))
            _iconCache.Clear();

        return _iconCache.GetOrAdd(executablePath, path =>
        {
            try
            {
                if (!File.Exists(path))
                    return _genericIcon;

                using var icon = Icon.ExtractAssociatedIcon(path);
                if (icon == null)
                    return _genericIcon;

                var source = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(32, 32));
                source.Freeze();
                return source;
            }
            catch
            {
                return _genericIcon;
            }
        });
    }

    /// <summary>
    /// Returns the cached generic fallback icon immediately.
    /// </summary>
    public ImageSource GenericIcon => _genericIcon;

    private static ImageSource CreateGenericAppIcon()
    {
        var group = new DrawingGroup();

        // Soft rounded backing
        var bgBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x28, 0x28, 0x32));
        bgBrush.Freeze();
        group.Children.Add(new GeometryDrawing(bgBrush, null, new RectangleGeometry(new Rect(0, 0, 24, 24), 5, 5)));

        // Minimal audio window glyph
        var fgBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB9, 0xB9, 0xC0));
        fgBrush.Freeze();
        var pen = new System.Windows.Media.Pen(fgBrush, 1.8)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        var speaker = Geometry.Parse("M7,10 H10 L14,6.5 V17.5 L10,14 H7 Z M16.5,9.5 A3.5,3.5 0 0,1 16.5,14.5");
        speaker.Freeze();
        group.Children.Add(new GeometryDrawing(null, pen, speaker));

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    private static ImageSource CreateSystemSoundIcon()
    {
        var group = new DrawingGroup();

        var bgBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x2C, 0x24));
        bgBrush.Freeze();
        group.Children.Add(new GeometryDrawing(bgBrush, null, new RectangleGeometry(new Rect(0, 0, 24, 24), 5, 5)));

        var fgBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80));
        fgBrush.Freeze();
        var pen = new System.Windows.Media.Pen(fgBrush, 1.8)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        var glyph = Geometry.Parse("M12,5 V19 M8,9 V15 M16,9 V15 M4.5,11.5 V12.5 M19.5,11.5 V12.5");
        glyph.Freeze();
        group.Children.Add(new GeometryDrawing(null, pen, glyph));

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(
        IntPtr hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
