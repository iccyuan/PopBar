using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using static PopBar.Native.NativeMethods;

namespace PopBar.Core;

/// <summary>Full clipboard snapshot (every HGLOBAL format) so we can borrow the clipboard and give it back intact.</summary>
internal sealed class ClipboardSnapshot
{
    public readonly List<(uint Format, byte[] Data)> Items = new();
    public bool IsEmpty => Items.Count == 0;
}

internal static class ClipboardBackup
{
    private const long MaxTotalBytes = 64L * 1024 * 1024;

    /// <summary>Serializes every clipboard operation in the process (capture vs. paste-back).</summary>
    public static readonly object Gate = new();

    internal static readonly uint ExcludeMonitorFormat = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    internal static readonly uint HistoryFormat = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    internal static readonly uint CloudFormat = RegisterClipboardFormat("CanUploadToCloudClipboard");

    private static readonly object OwnerSync = new();
    private static HwndSource? _owner;

    /// <summary>Dedicated message-only window so EmptyClipboard / SetClipboardData always have a valid owner HWND.</summary>
    private static IntPtr OwnerHandle()
    {
        lock (OwnerSync)
        {
            if (_owner != null) return _owner.Handle;
            using var ready = new ManualResetEventSlim(false);
            var t = new Thread(() =>
            {
                try
                {
                    _owner = new HwndSource(new HwndSourceParameters("PopBar.ClipboardBackup")
                    {
                        WindowStyle = 0, Width = 0, Height = 0, ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */,
                    });
                }
                catch (Exception ex) { Log.Warn("clipboard backup owner window failed: " + ex.Message); }
                finally { ready.Set(); }
                if (_owner != null) Dispatcher.Run();
            }) { IsBackground = true, Name = "PopBar clipboard backup owner" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.Wait(1500);
            return _owner?.Handle ?? IntPtr.Zero;
        }
    }

    public static bool Open(bool forWrite = false)
    {
        IntPtr owner = forWrite ? OwnerHandle() : IntPtr.Zero;
        for (int i = 0; i < 25; i++)
        {
            if (OpenClipboard(owner)) return true;
            Thread.Sleep(8);
        }
        Log.Warn("OpenClipboard failed after retries");
        return false;
    }

    /// <summary>Keep temporary / restored clipboard writes out of Win+V history, cloud sync and clipboard monitors.</summary>
    internal static void MarkExcluded(HashSet<uint>? existingFormats = null)
    {
        Mark(ExcludeMonitorFormat, [], existingFormats);
        Mark(HistoryFormat, BitConverter.GetBytes(0), existingFormats);
        Mark(CloudFormat, BitConverter.GetBytes(0), existingFormats);
    }

    private static void Mark(uint format, byte[] data, HashSet<uint>? existing)
    {
        if (format == 0 || (existing != null && existing.Contains(format))) return;
        IntPtr h = AllocBytes(data);
        if (h != IntPtr.Zero && SetClipboardData(format, h) == IntPtr.Zero) GlobalFree(h);
    }

    private static bool IsSkippedFormat(uint f)
    {
        if (f is CF_BITMAP or CF_METAFILEPICT or CF_ENHMETAFILE or CF_LOCALE or CF_OWNERDISPLAY
            or CF_DSPBITMAP or CF_DSPMETAFILEPICT or CF_DSPENHMETAFILE) return true;
        if (f >= CF_PRIVATEFIRST && f <= CF_GDIOBJLAST) return true;
        return false;
    }

    public static ClipboardSnapshot? Snapshot()
    {
        if (!Open()) return null;
        var snap = new ClipboardSnapshot();
        try
        {
            var formats = new List<uint>();
            uint f = 0;
            while ((f = EnumClipboardFormats(f)) != 0) formats.Add(f);
            bool hasUnicode = formats.Contains(CF_UNICODETEXT);
            long total = 0;
            foreach (var fmt in formats)
            {
                if (IsSkippedFormat(fmt)) continue;
                if (hasUnicode && (fmt == CF_TEXT || fmt == CF_OEMTEXT)) continue; // synthesized
                IntPtr h = GetClipboardData(fmt);
                if (h == IntPtr.Zero) continue;
                ulong size = GlobalSize(h).ToUInt64();
                if (size == 0 || size > int.MaxValue) continue;
                IntPtr p = GlobalLock(h);
                if (p == IntPtr.Zero) continue;
                try
                {
                    total += (long)size;
                    if (total > MaxTotalBytes) break;
                    var data = new byte[size];
                    Marshal.Copy(p, data, 0, (int)size);
                    snap.Items.Add((fmt, data));
                }
                finally { GlobalUnlock(h); }
            }
        }
        catch (Exception ex)
        {
            Log.Error("clipboard snapshot failed", ex);
            return null; // never restore a half-captured snapshot over the user's clipboard
        }
        finally { CloseClipboard(); }
        return snap;
    }

    public static void Restore(ClipboardSnapshot? snap)
    {
        if (snap == null) return;
        if (!Open(forWrite: true)) return;
        try
        {
            EmptyClipboard();
            var written = new HashSet<uint>();
            foreach (var (fmt, data) in snap.Items)
            {
                IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(ulong)data.Length);
                if (h == IntPtr.Zero) continue;
                IntPtr p = GlobalLock(h);
                if (p == IntPtr.Zero) { GlobalFree(h); continue; }
                Marshal.Copy(data, 0, p, data.Length);
                GlobalUnlock(h);
                if (SetClipboardData(fmt, h) == IntPtr.Zero) GlobalFree(h);
                else written.Add(fmt);
            }
            // Restoring the user's previous clipboard should not create a duplicate entry in Win+V or clipboard managers.
            MarkExcluded(written);
        }
        catch (Exception ex) { Log.Error("clipboard restore failed", ex); }
        finally { CloseClipboard(); }
    }

    /// <summary>Read CF_UNICODETEXT; null when absent.</summary>
    public static string? GetText()
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return null;
        if (!Open()) return null;
        try
        {
            IntPtr h = GetClipboardData(CF_UNICODETEXT);
            if (h == IntPtr.Zero) return null;
            IntPtr p = GlobalLock(h);
            if (p == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(p); }
            finally { GlobalUnlock(h); }
        }
        finally { CloseClipboard(); }
    }

    public static bool SetText(string text)
    {
        if (!Open(forWrite: true)) return false;
        try
        {
            EmptyClipboard();
            IntPtr h = AllocText(text);
            if (h == IntPtr.Zero) return false;
            if (SetClipboardData(CF_UNICODETEXT, h) == IntPtr.Zero) { GlobalFree(h); return false; }
            return true;
        }
        finally { CloseClipboard(); }
    }

    /// <summary>A movable HGLOBAL holding <paramref name="text"/> as CF_UNICODETEXT; IntPtr.Zero on failure.</summary>
    public static IntPtr AllocText(string text) => AllocBytes(System.Text.Encoding.Unicode.GetBytes(text + "\0"));

    public static IntPtr AllocBytes(byte[] data)
    {
        IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(ulong)Math.Max(data.Length, 1));
        if (h == IntPtr.Zero) return IntPtr.Zero;
        IntPtr p = GlobalLock(h);
        if (p == IntPtr.Zero) { GlobalFree(h); return IntPtr.Zero; }
        Marshal.Copy(data, 0, p, data.Length);
        GlobalUnlock(h);
        return h;
    }
}
