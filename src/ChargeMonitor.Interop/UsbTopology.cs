using System.Runtime.InteropServices;

namespace ChargeMonitor.Interop;

/// <summary>一个 USB 设备节点（含集线器），数据全部来自 SetupAPI 注册表属性，不需要管理员权限。</summary>
public readonly record struct UsbDeviceNode(
    string Name,
    string ClassName,
    string Service,
    string Location,
    string InstanceId,
    string Vid,
    string Pid)
{
    public bool IsHub =>
        Service.StartsWith("USBHUB", StringComparison.OrdinalIgnoreCase)
        || Service.StartsWith("usbhub", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("Hub", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("集线器", StringComparison.Ordinal);

    /// <summary>把 "Port_#0003.Hub_#0002" 拆成「Hub 2 · 端口 3」。</summary>
    public string PortText
    {
        get
        {
            if (string.IsNullOrEmpty(Location))
                return string.Empty;

            int portIndex = Location.IndexOf("Port_#", StringComparison.OrdinalIgnoreCase);
            int hubIndex = Location.IndexOf("Hub_#", StringComparison.OrdinalIgnoreCase);
            if (portIndex < 0 || hubIndex < 0)
                return Location;

            string port = Location.Substring(portIndex + 6, 4).TrimStart('0');
            string hub = Location.Substring(hubIndex + 5, 4).TrimStart('0');
            if (port.Length == 0) port = "0";
            if (hub.Length == 0) hub = "0";
            return $"Hub {hub} · 端口 {port}";
        }
    }
}

/// <summary>
/// 枚举 USB 设备树。只读取设备节点属性，不打开设备句柄，
/// 因此不会与驱动抢访问权，也不触发任何 UAC 提权。
/// </summary>
public static class UsbTopology
{
    public static List<UsbDeviceNode> Enumerate(bool includeHubs = true)
    {
        var result = new List<UsbDeviceNode>(16);

        IntPtr set = NativeMethods.SetupDiGetClassDevsW(
            IntPtr.Zero, "USB", IntPtr.Zero,
            NativeMethods.DIGCF_PRESENT | NativeMethods.DIGCF_ALLCLASSES);

        if (set == IntPtr.Zero || set == new IntPtr(-1))
            return result;

        try
        {
            var data = new NativeMethods.SP_DEVINFO_DATA
            {
                cbSize = Marshal.SizeOf<NativeMethods.SP_DEVINFO_DATA>()
            };

            for (uint index = 0; NativeMethods.SetupDiEnumDeviceInfo(set, index, ref data); index++)
            {
                string instanceId = ReadInstanceId(set, ref data);
                string name = ReadString(set, ref data, NativeMethods.SPDRP_FRIENDLYNAME);

                if (string.IsNullOrWhiteSpace(name))
                    name = ReadString(set, ref data, NativeMethods.SPDRP_DEVICEDESC);

                if (string.IsNullOrWhiteSpace(name))
                    name = "USB 设备";

                string service = ReadString(set, ref data, NativeMethods.SPDRP_SERVICE);
                string location = ReadString(set, ref data, NativeMethods.SPDRP_LOCATION_INFORMATION);
                string className = ReadString(set, ref data, NativeMethods.SPDRP_CLASS);
                string hardwareId = ReadFirstString(set, ref data, NativeMethods.SPDRP_HARDWAREID);

                (string vid, string pid) = ParseVidPid(hardwareId.Length > 0 ? hardwareId : instanceId);

                var node = new UsbDeviceNode(name, className, service, location, instanceId, vid, pid);

                if (!includeHubs && node.IsHub)
                    continue;

                result.Add(node);
            }
        }
        finally
        {
            NativeMethods.SetupDiDestroyDeviceInfoList(set);
        }

        return result;
    }

    /// <summary>
    /// 只返回「物理设备」：去掉 &amp;MI_xx 功能接口子节点与集线器本身，
    /// 并对泛化名称（如「USB 复合设备」）借子设备的真实名称替换。
    /// </summary>
    public static List<UsbDeviceNode> EnumerateDevices()
    {
        List<UsbDeviceNode> all = Enumerate();
        var result = new List<UsbDeviceNode>(8);

        foreach (UsbDeviceNode node in all)
        {
            if (node.IsHub)
                continue;

            if (node.InstanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase))
                continue;

            if (node.Location.Length == 0 || !node.Location.Contains("Port_#", StringComparison.OrdinalIgnoreCase))
                continue;

            string name = node.Name;
            if (IsGenericName(name))
                name = ResolveChildName(node, all) ?? node.Name;

            result.Add(node with { Name = name });
        }

        result.Sort((a, b) => string.Compare(a.PortText, b.PortText, StringComparison.Ordinal));
        return result;
    }

    /// <summary>
    /// 复合设备的主节点名称往往只是「USB Composite Device」，
    /// 这里借功能接口子节点里最像设备名的那个（优先 MI_00，排除 DFU 之类）。
    /// </summary>
    private static string? ResolveChildName(UsbDeviceNode node, List<UsbDeviceNode> all)
    {
        string? best = null;
        int bestScore = int.MinValue;

        foreach (UsbDeviceNode child in all)
        {
            if (!child.InstanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (child.Vid != node.Vid || child.Pid != node.Pid)
                continue;
            if (IsGenericName(child.Name))
                continue;
            if (child.Name.Contains("DFU", StringComparison.OrdinalIgnoreCase))
                continue;

            int score = 10;
            if (child.InstanceId.Contains("&MI_00", StringComparison.OrdinalIgnoreCase))
                score += 5;

            if (score > bestScore)
            {
                bestScore = score;
                best = child.Name;
            }
        }

        return best;
    }

    private static bool IsGenericName(string name)
    {
        string trimmed = name.Trim();

        return trimmed.Equals("USB 输入设备", StringComparison.Ordinal)
            || trimmed.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("USB 设备", StringComparison.Ordinal)
            || name.Contains("Composite", StringComparison.OrdinalIgnoreCase)
            || name.Contains("复合", StringComparison.Ordinal);
    }

    public static string Diagnose()
    {
        var report = new System.Text.StringBuilder();
        List<UsbDeviceNode> nodes = Enumerate();

        report.AppendLine($"USB 节点总数: {nodes.Count}");

        foreach (UsbDeviceNode node in nodes)
        {
            report.AppendLine(
                $"{(node.IsHub ? "HUB " : "DEV ")}| {node.Name} | class={node.ClassName} | svc={node.Service} | " +
                $"{node.PortText} | loc={node.Location} | {node.Vid}:{node.Pid}");
            report.AppendLine($"      id={node.InstanceId}");
        }

        List<UsbDeviceNode> devices = EnumerateDevices();
        report.AppendLine();
        report.AppendLine($"=== 物理设备 {devices.Count} 个（界面展示这一份）===");
        foreach (UsbDeviceNode device in devices)
        {
            report.AppendLine($"{device.Name} | {device.PortText} | {device.Vid}:{device.Pid} | {device.ClassName}");
        }

        // 枚举一次的真实耗时，决定界面多久刷新一次比较划算
        EnumerateDevices();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++)
            Enumerate();
        stopwatch.Stop();
        report.AppendLine($"枚举耗时: {stopwatch.Elapsed.TotalMilliseconds / 10:0.00} ms/次");

        return report.ToString();
    }

    private static string ReadInstanceId(IntPtr set, ref NativeMethods.SP_DEVINFO_DATA data)
    {
        const int size = 512;
        IntPtr buffer = Marshal.AllocHGlobal(size * sizeof(char));
        try
        {
            if (!NativeMethods.SetupDiGetDeviceInstanceIdW(set, ref data, buffer, size, out _))
                return string.Empty;

            return Marshal.PtrToStringUni(buffer)?.Trim() ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string ReadString(IntPtr set, ref NativeMethods.SP_DEVINFO_DATA data, uint property)
    {
        const int size = 512;
        IntPtr buffer = Marshal.AllocHGlobal(size);

        try
        {
            if (!NativeMethods.SetupDiGetDeviceRegistryPropertyW(
                    set, ref data, property, out _, buffer, size, out int required) || required <= 2)
                return string.Empty;

            return Marshal.PtrToStringUni(buffer)?.Trim() ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>SPDRP_HARDWAREID 是 REG_MULTI_SZ，取第一条即可。</summary>
    private static string ReadFirstString(IntPtr set, ref NativeMethods.SP_DEVINFO_DATA data, uint property)
    {
        const int size = 1024;
        IntPtr buffer = Marshal.AllocHGlobal(size);

        try
        {
            if (!NativeMethods.SetupDiGetDeviceRegistryPropertyW(
                    set, ref data, property, out _, buffer, size, out int required) || required <= 2)
                return string.Empty;

            return Marshal.PtrToStringUni(buffer)?.Trim('\0', ' ') ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (string Vid, string Pid) ParseVidPid(string source)
    {
        int vidIndex = source.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
        int pidIndex = source.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);

        string vid = vidIndex >= 0 && source.Length >= vidIndex + 8
            ? source.Substring(vidIndex + 4, 4).ToUpperInvariant()
            : string.Empty;

        string pid = pidIndex >= 0 && source.Length >= pidIndex + 8
            ? source.Substring(pidIndex + 4, 4).ToUpperInvariant()
            : string.Empty;

        return (vid, pid);
    }
}
