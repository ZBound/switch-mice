using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MouseLens.Core.Hid;

public static class NativeHid
{
    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x01;
    private const uint FILE_SHARE_WRITE = 0x02;
    private const uint OPEN_EXISTING = 0x03;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct SP_DEVICE_INTERFACE_DETAIL_DATA
    {
        public int cbSize;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
        public string DevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle handle, ref HIDD_ATTRIBUTES attrs);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS caps);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool HidD_GetProductString(SafeFileHandle handle, StringBuilder buffer, int bufferLength);

    [DllImport("hid.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool HidD_GetManufacturerString(SafeFileHandle handle, StringBuilder buffer, int bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] buffer, int length);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_GetFeature(SafeFileHandle handle, byte[] buffer, int length);

    [DllImport("hid.dll", SetLastError = true)]
    public static extern bool HidD_SetOutputReport(SafeFileHandle handle, byte[] buffer, int length);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr devInfo, IntPtr devInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA devInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(
        IntPtr devInfo, ref SP_DEVICE_INTERFACE_DATA devInterfaceData, ref SP_DEVICE_INTERFACE_DETAIL_DATA detailData,
        int detailDataSize, out int reqSize, IntPtr devInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devInfo);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint access, uint shareMode, IntPtr secAttr, uint creationDisp, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle handle, byte[] buffer, uint numBytesToWrite, out uint numBytesWritten, IntPtr overlapped);

    public static List<HidDeviceInfo> EnumerateAll()
    {
        var list = new List<HidDeviceInfo>();
        HidD_GetHidGuid(out var hidGuid);
        var devInfo = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return list;

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, i, ref ifData); i++)
            {
                var detail = new SP_DEVICE_INTERFACE_DETAIL_DATA { cbSize = IntPtr.Size == 8 ? 8 : 6 };
                if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, ref detail, Marshal.SizeOf<SP_DEVICE_INTERFACE_DETAIL_DATA>(), out _, IntPtr.Zero))
                    continue;

                string path = detail.DevicePath;
                using var h = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) continue;

                var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (!HidD_GetAttributes(h, ref attrs)) continue;

                var caps = new HIDP_CAPS();
                if (HidD_GetPreparsedData(h, out var pp))
                {
                    HidP_GetCaps(pp, out caps);
                    HidD_FreePreparsedData(pp);
                }

                var sbProd = new StringBuilder(256);
                var sbMfg = new StringBuilder(256);
                string prod = HidD_GetProductString(h, sbProd, sbProd.Capacity * 2) ? sbProd.ToString().Trim() : "";
                string mfg = HidD_GetManufacturerString(h, sbMfg, sbMfg.Capacity * 2) ? sbMfg.ToString().Trim() : "";

                list.Add(new HidDeviceInfo
                {
                    DevicePath = path,
                    VendorId = attrs.VendorID,
                    ProductId = attrs.ProductID,
                    VersionNumber = attrs.VersionNumber,
                    UsagePage = caps.UsagePage,
                    Usage = caps.Usage,
                    InputReportLength = caps.InputReportByteLength,
                    OutputReportLength = caps.OutputReportByteLength,
                    FeatureReportLength = caps.FeatureReportByteLength,
                    ProductName = prod,
                    ManufacturerName = mfg
                });
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return list;
    }

    public static SafeFileHandle OpenQuery(string path) =>
        CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

    public static SafeFileHandle OpenReadWrite(string path, bool overlapped = false) =>
        CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
            overlapped ? FILE_FLAG_OVERLAPPED : 0, IntPtr.Zero);

    public static bool WriteOutput(SafeFileHandle handle, byte[] buffer)
    {
        if (WriteFile(handle, buffer, (uint)buffer.Length, out _, IntPtr.Zero))
            return true;
        return HidD_SetOutputReport(handle, buffer, buffer.Length);
    }

    /// <summary>
    /// Output report on a handle opened with FILE_FLAG_OVERLAPPED (WriteFile with a null OVERLAPPED is
    /// undefined there). Falls back to HidD_SetOutputReport when the interrupt pipe refuses the write.
    /// </summary>
    public static bool WriteOutputOverlapped(SafeFileHandle handle, byte[] buffer, int timeoutMs = 250)
    {
        using var io = new OverlappedBuffer(buffer.Length);
        Marshal.Copy(buffer, 0, io.Buffer, buffer.Length);
        if (!WriteFileOv(handle, io.Buffer, (uint)buffer.Length, IntPtr.Zero, io.Overlapped))
        {
            if (Marshal.GetLastWin32Error() != ErrorIoPending)
                return HidD_SetOutputReport(handle, buffer, buffer.Length);
            if (!io.Event.WaitOne(timeoutMs))
            {
                io.Cancel(handle);
                return false;
            }
        }
        return GetOverlappedResultPtr(handle, io.Overlapped, out uint written, false) && written > 0;
    }

    /// <summary>One-shot read: waits up to <paramref name="timeoutMs"/> for the next input report.</summary>
    public static byte[]? ReadInputWithTimeout(SafeFileHandle handle, int length, int timeoutMs)
    {
        using var reader = new HidInputReader(handle, length);
        var r = reader.Begin();
        if (r != null || reader.Failed) return r;
        return reader.Event.WaitOne(timeoutMs) ? reader.End() : null;
    }

    internal const int ErrorIoPending = 997;

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "ReadFile")]
    internal static extern bool ReadFileOv(SafeFileHandle handle, IntPtr buffer, uint numBytesToRead, IntPtr numBytesRead, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "WriteFile")]
    internal static extern bool WriteFileOv(SafeFileHandle handle, IntPtr buffer, uint numBytesToWrite, IntPtr numBytesWritten, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetOverlappedResult")]
    internal static extern bool GetOverlappedResultPtr(SafeFileHandle handle, IntPtr overlapped, out uint bytesTransferred, bool wait);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CancelIoEx")]
    internal static extern bool CancelIoExPtr(SafeFileHandle handle, IntPtr overlapped);
}

/// <summary>
/// Buffer + OVERLAPPED in unmanaged memory, so the kernel never writes into memory the GC can move
/// or a returned stack frame. Dispose only after the I/O has completed or been cancelled.
/// </summary>
internal sealed class OverlappedBuffer : IDisposable
{
    public IntPtr Buffer { get; }
    public IntPtr Overlapped { get; }
    public ManualResetEvent Event { get; } = new(false);
    public int Length { get; }

    public OverlappedBuffer(int length)
    {
        Length = length;
        Buffer = Marshal.AllocHGlobal(length);
        Overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        Reset();
    }

    public void Reset()
    {
        Event.Reset();
        var ov = new NativeOverlapped { EventHandle = Event.SafeWaitHandle.DangerousGetHandle() };
        Marshal.StructureToPtr(ov, Overlapped, false);
    }

    /// <summary>Cancels the pending I/O and blocks until the kernel has let go of the buffers.</summary>
    public void Cancel(SafeFileHandle handle)
    {
        NativeHid.CancelIoExPtr(handle, Overlapped);
        NativeHid.GetOverlappedResultPtr(handle, Overlapped, out _, true);
    }

    public void Dispose()
    {
        Marshal.FreeHGlobal(Buffer);
        Marshal.FreeHGlobal(Overlapped);
        Event.Dispose();
    }
}

/// <summary>
/// Re-armable overlapped input-report reader for one HID collection. Several readers can be waited
/// on together (WaitHandle.WaitAny over <see cref="Event"/>), which HID++ needs on Windows: the
/// short (0x10) and long (0x11) reports arrive on separate collections.
/// </summary>
public sealed class HidInputReader : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly OverlappedBuffer _io;
    private bool _pending;

    public HidInputReader(SafeFileHandle handle, int length)
    {
        _handle = handle;
        _io = new OverlappedBuffer(Math.Max(1, length));
    }

    public WaitHandle Event => _io.Event;
    public bool IsPending => _pending;
    /// <summary>The device stopped answering reads (unplugged / handle broken).</summary>
    public bool Failed { get; private set; }

    /// <summary>Arms a read. Returns the report if it completed synchronously, otherwise null (pending or failed).</summary>
    public byte[]? Begin()
    {
        if (_pending || Failed) return null;
        _io.Reset();
        if (NativeHid.ReadFileOv(_handle, _io.Buffer, (uint)_io.Length, IntPtr.Zero, _io.Overlapped))
            return Collect();
        if (Marshal.GetLastWin32Error() != NativeHid.ErrorIoPending)
        {
            Failed = true;
            return null;
        }
        _pending = true;
        return null;
    }

    /// <summary>Collects a read whose <see cref="Event"/> is signalled.</summary>
    public byte[]? End()
    {
        if (!_pending) return null;
        _pending = false;
        return Collect();
    }

    private byte[]? Collect()
    {
        if (!NativeHid.GetOverlappedResultPtr(_handle, _io.Overlapped, out uint read, false))
        {
            Failed = true;
            return null;
        }
        if (read == 0) return null;
        var data = new byte[read];
        Marshal.Copy(_io.Buffer, data, 0, (int)read);
        return data;
    }

    public void Dispose()
    {
        if (_pending)
        {
            _io.Cancel(_handle);
            _pending = false;
        }
        _io.Dispose();
    }
}
