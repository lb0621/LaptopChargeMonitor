using System.Runtime.InteropServices;

namespace ChargeMonitor.Interop;

/// <summary>电池驱动（battery.sys / ACPI 控制方法电池）暴露的原始读数。</summary>
public readonly record struct BatteryRaw(
    uint PowerState,
    uint CapacityMwh,
    uint VoltageMv,
    int RateMw,
    uint DesignedMwh,
    uint FullChargedMwh,
    uint CycleCount,
    bool CapacityRelative,
    string DeviceName)
{
    public const uint StateDischarging = 0x02;
    public const uint StateCharging = 0x04;
    public const uint StateOnLine = 0x01;
    public const uint StateCritical = 0x08;

    public const int UnknownRate = int.MinValue;
    public const uint UnknownCapacity = 0xFFFFFFFF;
    public const uint UnknownVoltage = 0xFFFFFFFF;

    public bool IsCharging => (PowerState & StateCharging) != 0;
    public bool IsDischarging => (PowerState & StateDischarging) != 0;
    public bool HasRate => RateMw != UnknownRate && RateMw != 0;
}

/// <summary>
/// 通过 IOCTL 直接与电池类驱动通信，轮询成本约几十微秒，远低于 WMI 查询。
/// </summary>
public sealed class BatteryDevice : IDisposable
{
    private const uint IOCTL_BATTERY_QUERY_TAG = 0x294040;
    private const uint IOCTL_BATTERY_QUERY_INFORMATION = 0x294044;
    private const uint IOCTL_BATTERY_QUERY_STATUS = 0x29404C;

    private const int InfoLevelBatteryInformation = 0;
    private const int InfoLevelDeviceName = 4;

    private static readonly Guid BatteryInterfaceClass = new("72631E54-78A4-11D0-BCF7-00AA00B7B32A");

    private IntPtr _handle;
    private uint _tag;
    private bool _disposed;

    public string DevicePath { get; }

    private BatteryDevice(string path, IntPtr handle, uint tag)
    {
        DevicePath = path;
        _handle = handle;
        _tag = tag;
    }

    public static List<BatteryDevice> OpenAll()
    {
        var result = new List<BatteryDevice>();
        Guid classGuid = BatteryInterfaceClass;
        IntPtr set = NativeMethods.SetupDiGetClassDevsW(
            ref classGuid, null, IntPtr.Zero,
            NativeMethods.DIGCF_PRESENT | NativeMethods.DIGCF_DEVICEINTERFACE);

        if (set == IntPtr.Zero || set == new IntPtr(-1))
            return result;

        try
        {
            var interfaceData = new NativeMethods.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = Marshal.SizeOf<NativeMethods.SP_DEVICE_INTERFACE_DATA>()
            };

            for (uint index = 0;
                 NativeMethods.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref classGuid, index, ref interfaceData);
                 index++)
            {
                // 首次调用只用来探测所需缓冲区大小，必然返回 ERROR_INSUFFICIENT_BUFFER，
                // 不能据此判断失败，只看 required 是否有效。
                NativeMethods.SetupDiGetDeviceInterfaceDetailW(
                    set, ref interfaceData, IntPtr.Zero, 0, out int required, IntPtr.Zero);
                if (required <= 0)
                    continue;

                IntPtr buffer = Marshal.AllocHGlobal(required);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA.cbSize 在 x64 下为 8（含对齐），x86 下为 6
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!NativeMethods.SetupDiGetDeviceInterfaceDetailW(
                            set, ref interfaceData, buffer, required, out _, IntPtr.Zero))
                        continue;

                    string path = Marshal.PtrToStringUni(IntPtr.Add(buffer, 4)) ?? string.Empty;
                    if (path.Length == 0)
                        continue;

                    var device = TryOpen(path);
                    if (device is not null)
                        result.Add(device);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            NativeMethods.SetupDiDestroyDeviceInfoList(set);
        }

        return result;
    }

    private static BatteryDevice? TryOpen(string path)
    {
        IntPtr handle = NativeMethods.CreateFileW(
            path,
            NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle == new IntPtr(-1) || handle == IntPtr.Zero)
            return null;

        if (!TryQueryTag(handle, out uint tag))
        {
            NativeMethods.CloseHandle(handle);
            return null;
        }

        return new BatteryDevice(path, handle, tag);
    }

    private static bool TryQueryTag(IntPtr handle, out uint tag)
    {
        tag = 0;
        IntPtr input = Marshal.AllocHGlobal(4);
        IntPtr output = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(input, 0);
            if (!NativeMethods.DeviceIoControl(handle, IOCTL_BATTERY_QUERY_TAG,
                    input, 4, output, 4, out _, IntPtr.Zero))
                return false;

            tag = unchecked((uint)Marshal.ReadInt32(output));
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }

    /// <summary>读取一次完整快照：状态 + 静态信息。失败返回 null。</summary>
    public BatteryRaw? Read()
    {
        if (_disposed || _handle == IntPtr.Zero || _handle == new IntPtr(-1))
            return null;

        if (!TryReadStatus(_handle, _tag, out uint powerState, out uint capacity, out uint voltage, out int rate))
        {
            // 电池热插拔或驱动重置后 tag 会失效，重取一次
            if (!TryQueryTag(_handle, out uint newTag))
                return null;
            _tag = newTag;
            if (!TryReadStatus(_handle, _tag, out powerState, out capacity, out voltage, out rate))
                return null;
        }

        bool hasInfo = TryReadInformation(_handle, _tag, out uint designed, out uint full, out uint cycles, out bool relative);
        string name = TryReadDeviceName(_handle) ?? "Battery";

        return new BatteryRaw(
            powerState,
            capacity,
            voltage,
            rate,
            hasInfo ? designed : 0,
            hasInfo ? full : 0,
            hasInfo ? cycles : 0,
            relative,
            name);
    }

    private static bool TryReadStatus(IntPtr handle, uint tag,
        out uint powerState, out uint capacity, out uint voltage, out int rate)
    {
        powerState = capacity = voltage = 0;
        rate = BatteryRaw.UnknownRate;

        // BATTERY_WAIT_STATUS: Tag, Timeout, PowerState, LowCapacity, HighCapacity
        IntPtr input = Marshal.AllocHGlobal(20);
        IntPtr output = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.WriteInt32(input, 0, unchecked((int)tag));
            Marshal.WriteInt32(input, 4, 0);
            Marshal.WriteInt32(input, 8, 0);
            Marshal.WriteInt32(input, 12, 0);
            Marshal.WriteInt32(input, 16, 0);

            if (!NativeMethods.DeviceIoControl(handle, IOCTL_BATTERY_QUERY_STATUS,
                    input, 20, output, 16, out _, IntPtr.Zero))
                return false;

            powerState = unchecked((uint)Marshal.ReadInt32(output, 0));
            capacity = unchecked((uint)Marshal.ReadInt32(output, 4));
            voltage = unchecked((uint)Marshal.ReadInt32(output, 8));
            rate = Marshal.ReadInt32(output, 12);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }

    private static bool TryReadInformation(IntPtr handle, uint tag,
        out uint designed, out uint full, out uint cycles, out bool relative)
    {
        designed = full = cycles = 0;
        relative = false;

        IntPtr input = Marshal.AllocHGlobal(12);
        IntPtr output = Marshal.AllocHGlobal(36);
        try
        {
            Marshal.WriteInt32(input, 0, unchecked((int)tag));
            Marshal.WriteInt32(input, 4, InfoLevelBatteryInformation);
            Marshal.WriteInt32(input, 8, 0);

            if (!NativeMethods.DeviceIoControl(handle, IOCTL_BATTERY_QUERY_INFORMATION,
                    input, 12, output, 36, out _, IntPtr.Zero))
                return false;

            uint capabilities = unchecked((uint)Marshal.ReadInt32(output, 0));
            designed = unchecked((uint)Marshal.ReadInt32(output, 12));
            full = unchecked((uint)Marshal.ReadInt32(output, 16));
            cycles = unchecked((uint)Marshal.ReadInt32(output, 28));
            relative = (capabilities & 0x40000000) != 0; // BATTERY_CAPACITY_RELATIVE
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }

    private static string? TryReadDeviceName(IntPtr handle)
    {
        IntPtr input = Marshal.AllocHGlobal(12);
        IntPtr output = Marshal.AllocHGlobal(256);
        try
        {
            Marshal.WriteInt32(input, 0, 0);
            Marshal.WriteInt32(input, 4, InfoLevelDeviceName);
            Marshal.WriteInt32(input, 8, 0);

            if (!NativeMethods.DeviceIoControl(handle, IOCTL_BATTERY_QUERY_INFORMATION,
                    input, 12, output, 256, out int returned, IntPtr.Zero) || returned <= 0)
                return null;

            return Marshal.PtrToStringUni(output)?.Trim('\0', ' ');
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_handle != IntPtr.Zero && _handle != new IntPtr(-1))
        {
            NativeMethods.CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    /// <summary>诊断用：把枚举与读取过程中每一步的结果写成文本，便于定位取数失败原因。</summary>
    public static string Diagnose()
    {
        var report = new System.Text.StringBuilder();
        Guid classGuid = BatteryInterfaceClass;

        IntPtr set = NativeMethods.SetupDiGetClassDevsW(
            ref classGuid, null, IntPtr.Zero,
            NativeMethods.DIGCF_PRESENT | NativeMethods.DIGCF_DEVICEINTERFACE);

        report.AppendLine($"SetupDiGetClassDevs: set={set}, lastError={Marshal.GetLastWin32Error()}");
        if (set == IntPtr.Zero || set == new IntPtr(-1))
            return report.ToString();

        try
        {
            var data = new NativeMethods.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = Marshal.SizeOf<NativeMethods.SP_DEVICE_INTERFACE_DATA>()
            };

            uint index = 0;
            bool any = false;
            while (NativeMethods.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref classGuid, index, ref data))
            {
                any = true;
                NativeMethods.SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out int required, IntPtr.Zero);
                if (required <= 0)
                {
                    report.AppendLine($"[{index}] detail size probe failed, required={required}, err={Marshal.GetLastWin32Error()}");
                    index++;
                    continue;
                }

                IntPtr buffer = Marshal.AllocHGlobal(required);
                string path = "<none>";
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    bool ok = NativeMethods.SetupDiGetDeviceInterfaceDetailW(set, ref data, buffer, required, out _, IntPtr.Zero);
                    if (ok)
                        path = Marshal.PtrToStringUni(IntPtr.Add(buffer, 4)) ?? "<empty>";
                    else
                        report.AppendLine($"[{index}] detail failed, err={Marshal.GetLastWin32Error()}");
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }

                report.AppendLine($"[{index}] path={path}");

                IntPtr handle = NativeMethods.CreateFileW(
                    path,
                    NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
                    NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                    IntPtr.Zero, NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);

                report.AppendLine($"    CreateFile: handle={handle}, err={Marshal.GetLastWin32Error()}");
                if (handle != new IntPtr(-1) && handle != IntPtr.Zero)
                {
                    bool tagOk = TryQueryTag(handle, out uint tag);
                    report.AppendLine($"    QueryTag: ok={tagOk}, tag={tag}, err={Marshal.GetLastWin32Error()}");

                    if (tagOk)
                    {
                        bool statusOk = TryReadStatus(handle, tag, out uint state, out uint capacity, out uint voltage, out int rate);
                        report.AppendLine($"    Status: ok={statusOk}, state=0x{state:X}, cap={capacity}, mv={voltage}, rate={rate}, err={Marshal.GetLastWin32Error()}");

                        bool infoOk = TryReadInformation(handle, tag, out uint designed, out uint full, out uint cycles, out bool relative);
                        report.AppendLine($"    Info: ok={infoOk}, designed={designed}, full={full}, cycles={cycles}, relative={relative}, err={Marshal.GetLastWin32Error()}");
                    }

                    NativeMethods.CloseHandle(handle);
                }

                index++;
            }

            if (!any)
                report.AppendLine("SetupDiEnumDeviceInterfaces: 未枚举到任何电池接口");
        }
        finally
        {
            NativeMethods.SetupDiDestroyDeviceInfoList(set);
        }

        (bool online, int percent) = AcLine.Read();
        report.AppendLine($"AC: online={online}, percent={percent}");
        return report.ToString();
    }
}
