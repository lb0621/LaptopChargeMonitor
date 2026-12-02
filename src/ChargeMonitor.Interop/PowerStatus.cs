namespace ChargeMonitor.Interop;

/// <summary>适配器是否接入（AC 在线状态）。</summary>
public static class AcLine
{
    public static (bool Online, int Percent) Read()
    {
        if (!NativeMethods.GetSystemPowerStatus(out NativeMethods.SYSTEM_POWER_STATUS status))
            return (false, -1);

        bool online = status.ACLineStatus == 1;
        int percent = status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : -1;
        return (online, percent);
    }
}
