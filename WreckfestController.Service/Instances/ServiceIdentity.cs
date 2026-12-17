using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WreckfestController.Service.Instances;

/// <summary>What Windows knows about the service this process runs as.</summary>
internal static partial class ServiceIdentity
{
    /// <summary>
    /// The service the SCM lists with this process id, or null. Only useful once the service
    /// has connected to the SCM: a starting service is listed with process id 0, so this is
    /// not how the service learns its name (that is --service, see InstanceLocation.Resolve);
    /// the start trace uses it to show what the SCM sees.
    /// </summary>
    internal static string? ServiceNameForProcess(int processId) =>
        ActiveServices().FirstOrDefault(service => service.ProcessId == processId)?.Name;

    internal sealed record ServiceEntry(string Name, uint State, int ProcessId);

    /// <summary>The services the SCM lists for this account, running or starting (or all, with includeStopped).</summary>
    internal static List<ServiceEntry> ActiveServices(bool includeStopped = false)
    {
        var state = includeStopped ? ServiceStateAll : ServiceActive;
        using var manager = OpenSCManagerW(null, null, ScManagerEnumerateService);
        if (manager.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not open the Service Control Manager");
        }

        uint resume = 0;
        EnumServicesStatusExW(manager, ScEnumProcessInfo, ServiceWin32, state, IntPtr.Zero, 0, out var needed, out _, ref resume, null);
        var error = Marshal.GetLastPInvokeError();
        if (error != ErrorMoreData)
        {
            throw new Win32Exception(error, "Could not list the services");
        }

        // A service may start between the two calls: ask again with room to spare, a few times.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = needed + 4096;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                resume = 0;
                if (!EnumServicesStatusExW(manager, ScEnumProcessInfo, ServiceWin32, state, buffer, size, out needed, out var count, ref resume, null))
                {
                    error = Marshal.GetLastPInvokeError();
                    if (error == ErrorMoreData)
                    {
                        continue;
                    }

                    throw new Win32Exception(error, "Could not list the services");
                }

                var entrySize = Marshal.SizeOf<EnumServiceStatusProcess>();
                var services = new List<ServiceEntry>((int)count);
                for (var i = 0; i < count; i++)
                {
                    var entry = Marshal.PtrToStructure<EnumServiceStatusProcess>(buffer + (i * entrySize));
                    services.Add(new ServiceEntry(Marshal.PtrToStringUni(entry.ServiceName) ?? string.Empty, entry.CurrentState, (int)entry.ProcessId));
                }

                return services;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new Win32Exception(ErrorMoreData, "The list of services kept growing");
    }
    /// <summary>
    /// The root the admin app stored for a service, in
    /// <c>HKLM\SYSTEM\CurrentControlSet\Services\&lt;name&gt;\Parameters\Root</c>, or null.
    /// Next to the service's own key, so it goes when the service is deleted.
    /// </summary>
    public static string? StoredRoot(string serviceName)
    {
        using var parameters = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}\Parameters");
        return parameters?.GetValue("Root") as string;
    }

    private const uint ScManagerEnumerateService = 0x0004;
    private const int ScEnumProcessInfo = 0;
    private const uint ServiceWin32 = 0x30;
    private const uint ServiceActive = 0x1;
    private const uint ServiceStateAll = 0x3;
    private const int ErrorMoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumServiceStatusProcess
    {
        public IntPtr ServiceName;
        public IntPtr DisplayName;
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    private sealed class ServiceManagerHandle() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial ServiceManagerHandle OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [LibraryImport("advapi32.dll", EntryPoint = "EnumServicesStatusExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumServicesStatusExW(
        ServiceManagerHandle manager,
        int infoLevel,
        uint serviceType,
        uint serviceState,
        IntPtr services,
        uint bufferSize,
        out uint bytesNeeded,
        out uint servicesReturned,
        ref uint resumeHandle,
        string? groupName);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);
}
