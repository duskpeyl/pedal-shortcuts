// Raw Input keyboard capture: reports every key press/release together with the device it came from.
// Windows PowerShell 5.1 compiles this with the C# 5 compiler, so keep to C# 5 syntax.
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class RawKeys
{
    const int WM_INPUT = 0x00FF, WM_TIMER = 0x0113, WM_QUIT = 0x0012;
    const int RIDEV_INPUTSINK = 0x00000100;
    const uint RID_INPUT = 0x10000003, RIDI_DEVICENAME = 0x20000007;
    const int RIM_TYPEKEYBOARD = 1;
    static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public int Flags; public IntPtr Target; }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTHEADER { public int Type, Size; public IntPtr Device, WParam; }

    [StructLayout(LayoutKind.Sequential)]
    struct RAWKEYBOARD { public ushort MakeCode, Flags, Reserved, VKey; public uint Message, ExtraInformation; }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    delegate IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASS
    {
        public uint style; public WndProc lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassW(ref WNDCLASS c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] static extern int GetMessageW(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] static extern bool DispatchMessageW(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr fn);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] d, int n, int size);
    [DllImport("user32.dll")] static extern int GetRawInputData(IntPtr h, uint cmd, IntPtr data, ref int size, int headerSize);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetRawInputDeviceInfoW(IntPtr dev, uint cmd, StringBuilder data, ref int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);

    // "time|device|vkey|down/up" lines for PowerShell to read.
    public static readonly ConcurrentQueue<string> Events = new ConcurrentQueue<string>();
    static WndProc _proc;            // keep the delegate alive for the lifetime of the window
    static int _remainingTicks;

    public static string DeviceName(IntPtr dev)
    {
        if (dev == IntPtr.Zero) return "(injected/no device)";
        int size = 0;
        GetRawInputDeviceInfoW(dev, RIDI_DEVICENAME, null, ref size);
        var sb = new StringBuilder(size + 1);
        GetRawInputDeviceInfoW(dev, RIDI_DEVICENAME, sb, ref size);
        return sb.ToString();
    }

    static IntPtr Proc(IntPtr h, uint m, IntPtr w, IntPtr l)
    {
        if (m == WM_INPUT)
        {
            int headerSize = Marshal.SizeOf(typeof(RAWINPUTHEADER)), size = 0;
            GetRawInputData(l, RID_INPUT, IntPtr.Zero, ref size, headerSize);
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetRawInputData(l, RID_INPUT, buf, ref size, headerSize) == size)
                {
                    var hdr = (RAWINPUTHEADER)Marshal.PtrToStructure(buf, typeof(RAWINPUTHEADER));
                    if (hdr.Type == RIM_TYPEKEYBOARD)
                    {
                        var kb = (RAWKEYBOARD)Marshal.PtrToStructure(new IntPtr(buf.ToInt64() + headerSize), typeof(RAWKEYBOARD));
                        bool up = (kb.Flags & 1) != 0;
                        Events.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff") + "|" + DeviceName(hdr.Device) + "|" +
                                       kb.VKey + "|" + (up ? "up" : "down"));
                    }
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        else if (m == WM_TIMER)
        {
            if (--_remainingTicks <= 0) PostQuitMessage(0);
        }
        return DefWindowProcW(h, m, w, l);
    }

    // Runs a message loop on a background thread for `seconds`, queueing keyboard events from all devices.
    public static Thread Start(int seconds)
    {
        var t = new Thread(() =>
        {
            _proc = Proc;
            var wc = new WNDCLASS { lpfnWndProc = _proc, hInstance = GetModuleHandleW(null), lpszClassName = "PedalRawKeys" + Guid.NewGuid().ToString("N") };
            if (RegisterClassW(ref wc) == 0) throw new InvalidOperationException("RegisterClass failed " + Marshal.GetLastWin32Error());
            IntPtr hwnd = CreateWindowExW(0, wc.lpszClassName, "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            var rid = new[] { new RAWINPUTDEVICE { UsagePage = 1, Usage = 6, Flags = RIDEV_INPUTSINK, Target = hwnd } };
            if (!RegisterRawInputDevices(rid, 1, Marshal.SizeOf(typeof(RAWINPUTDEVICE))))
                throw new InvalidOperationException("RegisterRawInputDevices failed " + Marshal.GetLastWin32Error());
            _remainingTicks = seconds * 10;
            SetTimer(hwnd, new IntPtr(1), 100, IntPtr.Zero);
            MSG msg;
            while (GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(ref msg);
            DestroyWindow(hwnd);
        });
        t.IsBackground = true;
        t.Start();
        return t;
    }
}
