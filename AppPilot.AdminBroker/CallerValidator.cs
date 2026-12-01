using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AppPilot.AdminBroker;

/// <summary>
/// Decides whether the process that actually connected to the elevated pipe is
/// allowed to issue privileged requests. Caller identity supplied on the command
/// line is deliberately not used for this decision: the launcher of an elevated
/// broker can set it to anything.
/// </summary>
internal interface IBrokerCallerValidator
{
    bool IsAllowed(int connectedPid);
}

internal sealed class AppPilotCallerValidator : IBrokerCallerValidator
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int MaxImagePathLength = 32768;

    private readonly string _expectedImagePath;

    /// <param name="expectedImagePath">
    /// Full path of the only executable allowed to drive the broker. In production
    /// this is AppPilot.exe in the same directory as AppPilot.AdminBroker.exe.
    /// </param>
    public AppPilotCallerValidator(string expectedImagePath)
    {
        _expectedImagePath = Path.GetFullPath(expectedImagePath);
    }

    public bool IsAllowed(int connectedPid)
    {
        if (connectedPid <= 0)
            return false;

        var handle = NativeMethods.OpenProcess(ProcessQueryLimitedInformation, false, connectedPid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            var buffer = new StringBuilder(MaxImagePathLength);
            var size = buffer.Capacity;
            if (!NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size))
                return false;

            var actualImagePath = Path.GetFullPath(buffer.ToString());
            return string.Equals(actualImagePath, _expectedImagePath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // Any failure to identify the caller is a failure to authorize it.
            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }
}
