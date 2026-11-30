using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MxcProcessContainerFeasibility;

/// <summary>Reads and writes host clipboard text without a window, so probes can test the container's clipboard policy.</summary>
internal static class HostClipboard
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    internal static string? GetText()
    {
        Open();
        try
        {
            nint handle = GetClipboardData(CfUnicodeText);
            if (handle == 0)
                return null;
            nint pointer = GlobalLock(handle);
            try
            {
                return Marshal.PtrToStringUni(pointer);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    internal static void SetText(string? text)
    {
        Open();
        try
        {
            if (!EmptyClipboard())
                throw new InvalidOperationException($"Host clipboard failed: {new Win32Exception().Message}");
            if (text is null)
                return;
            int bytes = (text.Length + 1) * 2;
            nint handle = GlobalAlloc(GmemMoveable, (nuint)bytes);
            if (handle == 0)
                throw new InvalidOperationException($"Host clipboard failed: {new Win32Exception().Message}");
            nint pointer = GlobalLock(handle);
            Marshal.Copy((text + "\0").ToCharArray(), 0, pointer, text.Length + 1);
            GlobalUnlock(handle);
            if (SetClipboardData(CfUnicodeText, handle) == 0)
            {
                GlobalFree(handle);
                throw new InvalidOperationException($"Host clipboard failed: {new Win32Exception().Message}");
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static void Open()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (OpenClipboard(0))
                return;
            Thread.Sleep(50);
        }
        throw new InvalidOperationException($"Cannot open the host clipboard: {new Win32Exception().Message}");
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);
}
