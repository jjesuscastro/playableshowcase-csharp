using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PlayableRecorder;

internal sealed class AudioOutputRouter : IDisposable
{
    private static readonly Guid DownlevelFactoryId = new("2a59116d-6c4f-45e0-a74f-707e3fef9258");
    private static readonly Guid Windows11FactoryId = new("ab3d4648-e242-459f-b02f-541c70306324");
    private const string FactoryRuntimeClass = "Windows.Media.Internal.AudioPolicyConfig";
    private const string RenderDevicePathPrefix = @"\\?\SWD#MMDEVAPI#";
    private const string RenderDeviceInterfaceSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const int SetDefaultEndpointVtableSlot = 25;
    private const uint SnapshotAllProcesses = 0x00000002;
    private const int RoleConsole = 0;
    private const int RoleMultimedia = 1;

    private readonly HashSet<uint> _routedProcessIds = [];
    private string? _deviceId;
    private bool _disposed;

    public static IReadOnlyList<AudioOutputDevice> GetOutputDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        var result = new List<AudioOutputDevice>(devices.Count);
        foreach (var device in devices)
        {
            using (device)
                result.Add(new AudioOutputDevice(device.ID, device.FriendlyName));
        }
        return result.OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public void SetOutputDevice(string? deviceId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _deviceId = deviceId;
        _routedProcessIds.Clear();
        RefreshProcessRoutes();
    }

    public void RefreshProcessRoutes()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var processTree = GetApplicationProcessTree();
        foreach (var processId in GetActiveApplicationAudioProcessIds(processTree))
        {
            if (!_routedProcessIds.Add(processId)) continue;
            try
            {
                SetPersistedDefaultAudioEndpoint(processId, _deviceId);
            }
            catch (Exception ex)
            {
                _routedProcessIds.Remove(processId);
                throw new InvalidOperationException(
                    $"Windows rejected the output route for active audio session process {processId} (HRESULT 0x{ex.HResult:X8}).", ex);
            }
        }
    }

    private static IReadOnlyCollection<uint> GetActiveApplicationAudioProcessIds(IReadOnlyCollection<uint> processTree)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        var processIds = new HashSet<uint>();
        foreach (var device in devices)
        {
            using (device)
            using (var manager = device.AudioSessionManager)
            using (var sessions = manager.Sessions)
            {
                for (var index = 0; index < sessions.Count; index++)
                {
                    using var session = sessions[index];
                    if (session.State != AudioSessionState.AudioSessionStateActive) continue;
                    var processId = session.GetProcessID;
                    if (processId != 0 && processTree.Contains(processId))
                        processIds.Add(processId);
                }
            }
        }
        return processIds;
    }

    private static IReadOnlyCollection<uint> GetApplicationProcessTree()
    {
        using var snapshot = new SafeSnapshotHandle(CreateToolhelp32Snapshot(SnapshotAllProcesses, 0));
        if (snapshot.IsInvalid)
            throw new InvalidOperationException("Windows could not enumerate the application's audio processes.", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));

        var parentByProcess = new Dictionary<uint, uint>();
        var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
        if (!Process32First(snapshot, ref entry))
            throw new InvalidOperationException("Windows could not read the process list.", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
        do { parentByProcess[entry.ProcessId] = entry.ParentProcessId; }
        while (Process32Next(snapshot, ref entry));

        var result = new HashSet<uint> { (uint)Environment.ProcessId };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (processId, parentId) in parentByProcess)
                if (!result.Contains(processId) && result.Contains(parentId))
                    changed |= result.Add(processId);
        }
        return result;
    }

    private static void SetPersistedDefaultAudioEndpoint(uint processId, string? deviceId)
    {
        var factoryId = Environment.OSVersion.Version.Build >= 22000
            ? Windows11FactoryId
            : DownlevelFactoryId;
        var hr = WindowsCreateString(FactoryRuntimeClass, (uint)FactoryRuntimeClass.Length, out var className);
        Marshal.ThrowExceptionForHR(hr);
        IntPtr factory = IntPtr.Zero;
        try
        {
            hr = RoGetActivationFactory(className, ref factoryId, out factory);
            Marshal.ThrowExceptionForHR(hr);
            if (factory == IntPtr.Zero)
                throw new InvalidOperationException("Windows returned an empty audio policy factory.");

            var vtable = Marshal.ReadIntPtr(factory);
            var method = Marshal.ReadIntPtr(vtable, SetDefaultEndpointVtableSlot * IntPtr.Size);
            var setEndpoint = Marshal.GetDelegateForFunctionPointer<SetPersistedDefaultAudioEndpointDelegate>(method);
            var deviceString = IntPtr.Zero;
            var policyDeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : ToPolicyDeviceId(deviceId);
            try
            {
                if (policyDeviceId is not null)
                {
                    hr = WindowsCreateString(policyDeviceId, (uint)policyDeviceId.Length, out deviceString);
                    Marshal.ThrowExceptionForHR(hr);
                }

                var multimediaHr = setEndpoint(factory, processId, (int)DataFlow.Render, RoleMultimedia, deviceString);
                var consoleHr = setEndpoint(factory, processId, (int)DataFlow.Render, RoleConsole, deviceString);
                if (multimediaHr < 0 && consoleHr < 0)
                    throw new COMException(
                        $"Windows rejected endpoint '{policyDeviceId ?? "System default"}' for both multimedia playback (HRESULT 0x{multimediaHr:X8}) and console playback (HRESULT 0x{consoleHr:X8}).",
                        multimediaHr);
            }
            finally
            {
                if (deviceString != IntPtr.Zero) WindowsDeleteString(deviceString);
            }
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            WindowsDeleteString(className);
        }
    }

    private static string ToPolicyDeviceId(string deviceId)
    {
        var endpointId = deviceId;
        if (endpointId.StartsWith(RenderDevicePathPrefix, StringComparison.OrdinalIgnoreCase))
            endpointId = endpointId[RenderDevicePathPrefix.Length..];
        if (endpointId.EndsWith(RenderDeviceInterfaceSuffix, StringComparison.OrdinalIgnoreCase))
            endpointId = endpointId[..^RenderDeviceInterfaceSuffix.Length];
        return RenderDevicePathPrefix + endpointId + RenderDeviceInterfaceSuffix;
    }

    public void Dispose() => _disposed = true;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetPersistedDefaultAudioEndpointDelegate(
        IntPtr self, uint processId, int flow, int role, IntPtr deviceId);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint ThreadCount;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExecutableFile;
    }

    private sealed class SafeSnapshotHandle(IntPtr handle) : SafeHandle(handle, ownsHandle: true)
    {
        public override bool IsInvalid => handle == IntPtr.Zero || handle == new IntPtr(-1);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("combase.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string source, uint length, out IntPtr value);

    [DllImport("combase.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr value);

    [DllImport("combase.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid interfaceId, out IntPtr factory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeSnapshotHandle snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeSnapshotHandle snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

internal sealed record AudioOutputDevice(string? Id, string Name)
{
    public override string ToString() => Name;
}



