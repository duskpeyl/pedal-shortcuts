// Reads raw USB HID reports from foot pedals and (later) turns them into keyboard shortcuts.
// Written for Windows PowerShell 5.1 (Add-Type, C# 5 syntax).
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public class HidDeviceInfo
{
    public string Path;
    public ushort Vid;
    public ushort Pid;
    public string Product;
    public ushort UsagePage;
    public ushort Usage;
    public int InputReportLength;
    public bool CanRead;
    public string Error;

    public string Id { get { return string.Format("{0:X4}:{1:X4}", Vid, Pid); } }

    public override string ToString()
    {
        return string.Format("{0}  {1,-40} usagePage=0x{2:X4} usage=0x{3:X4} reportLen={4} readable={5}{6}",
            Id, Product, UsagePage, Usage, InputReportLength, CanRead,
            Error == null ? "" : " (" + Error + ")");
    }
}

public static class PedalHid
{
    // ---------- Win32 declarations ----------
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll")] static extern bool HidD_GetProductString(SafeFileHandle h, byte[] buf, int len);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, out HIDP_CAPS c);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int index, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int size, out int required, IntPtr devInfo);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort VersionNumber; }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
            NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
            NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    const int DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;
    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

    // ---------- Device discovery ----------
    public static List<HidDeviceInfo> ListDevices()
    {
        var result = new List<HidDeviceInfo>();
        Guid hidGuid;
        HidD_GetHidGuid(out hidGuid);
        IntPtr set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        try
        {
            for (int i = 0; ; i++)
            {
                var data = new SP_DEVICE_INTERFACE_DATA();
                data.cbSize = Marshal.SizeOf(data);
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref data)) break;

                int required;
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out required, IntPtr.Zero);
                IntPtr detail = Marshal.AllocHGlobal(required);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref data, detail, required, out required, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + 4));
                    result.Add(Describe(path));
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return result;
    }

    static HidDeviceInfo Describe(string path)
    {
        var info = new HidDeviceInfo { Path = path, Product = "" };
        // Access 0 = query only; works even for keyboards/mice that Windows locks.
        using (var h = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
        {
            if (h.IsInvalid) { info.Error = "cannot open"; return info; }
            var attr = new HIDD_ATTRIBUTES(); attr.Size = Marshal.SizeOf(attr);
            if (HidD_GetAttributes(h, ref attr)) { info.Vid = attr.VendorID; info.Pid = attr.ProductID; }
            var buf = new byte[256];
            if (HidD_GetProductString(h, buf, buf.Length))
                info.Product = System.Text.Encoding.Unicode.GetString(buf).TrimEnd('\0');
            IntPtr pre;
            if (HidD_GetPreparsedData(h, out pre))
            {
                HIDP_CAPS caps;
                HidP_GetCaps(pre, out caps);
                info.UsagePage = caps.UsagePage; info.Usage = caps.Usage; info.InputReportLength = caps.InputReportByteLength;
                HidD_FreePreparsedData(pre);
            }
        }
        using (var r = OpenForRead(path))
        {
            info.CanRead = !r.IsInvalid;
            if (r.IsInvalid) info.Error = "Windows-owned (keyboard/mouse) or in use, error " + Marshal.GetLastWin32Error();
        }
        return info;
    }

    public static SafeFileHandle OpenForRead(string path)
    {
        return CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
    }

    // ---------- Report reading ----------
    // Calls onReport(device, reportBytes) for every input report until stop is set.
    public static void ReadReports(HidDeviceInfo dev, Action<HidDeviceInfo, byte[]> onReport, ManualResetEvent stop)
    {
        var handle = OpenForRead(dev.Path);
        if (handle.IsInvalid) throw new IOException("Cannot open " + dev.Id + " for reading");
        var len = Math.Max(dev.InputReportLength, 1);
        var stream = new FileStream(handle, FileAccess.Read, len, false);
        var t = new Thread(() =>
        {
            var buf = new byte[len];
            try
            {
                while (!stop.WaitOne(0))
                {
                    int n = stream.Read(buf, 0, len);
                    if (n <= 0) break;
                    var copy = new byte[n];
                    Array.Copy(buf, copy, n);
                    onReport(dev, copy);
                }
            }
            catch (Exception) { /* device unplugged or handle closed */ }
        });
        t.IsBackground = true;
        t.Start();
        // Closing the handle unblocks the pending Read when stop is signalled.
        new Thread(() => { stop.WaitOne(); try { stream.Dispose(); } catch { } }) { IsBackground = true }.Start();
    }

    // Thread-safe queue that PowerShell can poll (PowerShell script blocks cannot run on background threads).
    public static readonly System.Collections.Concurrent.ConcurrentQueue<string> Captured =
        new System.Collections.Concurrent.ConcurrentQueue<string>();

    public static void StartCapture(HidDeviceInfo dev, ManualResetEvent stop)
    {
        ReadReports(dev, (d, bytes) => Captured.Enqueue(d.Id + "|" + d.Product + "|" + Hex(bytes)), stop);
    }

    public static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", " "); }

    // Keys currently held, as seen by Windows (catches pedals that send keystrokes via the keyboard interface).
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    public static string KeysDown()
    {
        var down = new List<string>();
        for (int vk = 1; vk < 256; vk++)
        {
            if (vk == 1 || vk == 2 || vk == 4) continue;           // mouse buttons
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) down.Add("0x" + vk.ToString("X2"));
        }
        return string.Join(" ", down);
    }
}
