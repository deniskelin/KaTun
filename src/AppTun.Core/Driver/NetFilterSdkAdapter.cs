using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Diagnostics;
using AppTun.Core.Configuration;
using AppTun.Core.Rules;

namespace AppTun.Core.Driver;

public sealed unsafe class NetFilterSdkAdapter : INetFilterAdapter
{
    private const string DriverName = "app_tun_nf";
    private const uint NfBlock = 1;
    private const uint NfFilter = 2;
    private const uint NfIndicateConnectRequests = 16;
    private const byte DirectionOut = 2;
    private IntPtr _library;
    private NativeApi? _api;
    private INetFilterEvents? _events;
    private NativeCallbackTable<NfEventHandler>? _callbacks;
    private readonly object _gate = new();
    private bool _transitioning;
    private int _disposeState, _driverRemoved;
    private bool _firstStart = true;
    public bool IsRunning { get; private set; }
    public string DistributionDirectory { get; }

    public NetFilterSdkAdapter(string distributionDirectory)
    {
        DistributionDirectory = Path.GetFullPath(distributionDirectory);
    }

    public IReadOnlyList<string> ValidateDistribution()
    {
        var errors = new List<string>();
        if (Marshal.SizeOf<NfEventHandler>() != 16 * IntPtr.Size || Marshal.SizeOf<NfTcpConnInfo>() != 67 || Marshal.SizeOf<NfUdpConnInfo>() != 34 || Marshal.SizeOf<NfRuleEx>() != 643) errors.Add("NetFilter ABI layout self-check failed; refusing unsafe driver interop.");
        if (!Environment.Is64BitProcess) errors.Add("AppTun must run as an x64 process.");
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) errors.Add("Windows 10 or newer is required.");
        if (!IsAdministrator()) errors.Add("Administrator privileges are required to start packet filtering.");
        foreach (var file in new[] { "nfapi.dll", "app_tun_nf.sys" }) if (!File.Exists(Path.Combine(DistributionDirectory, file))) errors.Add($"Missing authorized NetFilter SDK file: {Path.Combine(DistributionDirectory, file)}");
        return errors;
    }

    public Task StartAsync(IEnumerable<RuleDefinition> rules, bool filterUdp, INetFilterEvents events, CancellationToken cancellationToken)
    {
        var ruleSnapshot = rules.Where(x => x.Enabled).ToArray();
        return Task.Run(() => StartCore(ruleSnapshot, filterUdp, events, cancellationToken), CancellationToken.None);
    }

    public Task UpdateRulesAsync(IEnumerable<RuleDefinition> rules, bool filterUdp, CancellationToken cancellationToken)
    {
        var ruleSnapshot = rules.Where(x => x.Enabled).ToArray();
        return Task.Run(() => UpdateRulesCore(ruleSnapshot, filterUdp, cancellationToken), CancellationToken.None);
    }

    private void UpdateRulesCore(IReadOnlyList<RuleDefinition> rules, bool filterUdp, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposeState) != 0) throw new ObjectDisposedException(nameof(NetFilterSdkAdapter));
        lock (_gate)
        {
            if (!IsRunning || _api is null || _transitioning)
                throw new InvalidOperationException("NetFilter is not running or is changing state.");
            _transitioning = true;
        }
        try
        {
            var status = _api!.DeleteRules();
            if (status != 0) ThrowStatus("clear filtering rules", status);
            foreach (var rule in rules) AddRules(rule, filterUdp);
        }
        finally
        {
            lock (_gate) _transitioning = false;
        }
    }

    private void StartCore(IReadOnlyList<RuleDefinition> rules, bool filterUdp, INetFilterEvents events, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposeState) != 0) throw new ObjectDisposedException(nameof(NetFilterSdkAdapter));
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (IsRunning || _transitioning) throw new InvalidOperationException("NetFilter is already running or changing state."); _transitioning = true; _events = events;
        }
        try
        {
            var errors = ValidateDistribution(); if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            if (_firstStart && WindowsDriverService.IsRegistered(DriverName) && cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) cancellationToken.ThrowIfCancellationRequested();
            _firstStart = false;
            lock (_gate) { _library = NativeLibrary.Load(Path.Combine(DistributionDirectory, "nfapi.dll")); _api = new NativeApi(_library); CreateHandler(); }
            var api = _api!; var driverPath = DistributionDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var status = api.RegisterDriver(DriverName, driverPath); if (status == -5) throw new InvalidOperationException("NetFilter driver registration requires a Windows reboot before AppTun can start."); if (status != 0) ThrowStatus("register driver", status);
            Volatile.Write(ref _driverRemoved, 0);
            api.SetOptions((uint)Math.Clamp(Environment.ProcessorCount, 2, 8), 0);
            status = api.Init(DriverName, _callbacks!.Pointer); if (status != 0) ThrowStatus("initialize filtering", status);
            lock (_gate) IsRunning = true;
            status = api.DeleteRules(); if (status != 0) ThrowStatus("clear stale rules", status);
            foreach (var rule in rules) AddRules(rule, filterUdp);
            lock (_gate) _transitioning = false;
        }
        catch
        {
            NativeApi? api; lock (_gate) { IsRunning = false; api = _api; }
            try { try { api?.DeleteRules(); } catch { } try { api?.Free(); } catch { } }
            finally { lock (_gate) { ReleaseNative(); _transitioning = false; } }
            throw;
        }
    }

    private void AddRules(RuleDefinition rule, bool filterUdp)
    {
        if (rule.Kind == RuleKind.Regex) throw new InvalidOperationException("Regex generator rules must be materialized before driver startup.");
        var path = rule.Path == RuleMaterializer.AllProcessesWildcard
            ? RuleMaterializer.AllProcessesWildcard
            : Path.GetFullPath(rule.Path);
        if (rule.Kind == RuleKind.Directory) path = path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar + "*";
        if (path.Length >= 260) throw new InvalidOperationException($"NetFilter process path exceeds 259 characters: {path}");
        AddRule(path, 6, NfIndicateConnectRequests);
        if (filterUdp) AddRule(path, 17, NfFilter);
    }

    private void AddRule(string processName, int protocol, uint flags)
    {
        var rule = new NfRuleEx { Protocol = protocol, Direction = DirectionOut, FilteringFlag = flags };
        for (var i = 0; i < processName.Length; i++) rule.ProcessName[i] = processName[i];
        var status = _api!.AddRuleEx(ref rule, 0); if (status != 0) ThrowStatus($"add {processName} rule", status);
    }

    public Task<DriverDeactivationResult> DeactivateAsync(CancellationToken cancellationToken)
        => Task.Run(() => DeactivateCore(cancellationToken), CancellationToken.None);

    private DriverDeactivationResult DeactivateCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); NativeApi? api;
        lock (_gate)
        {
            if (_transitioning) throw new InvalidOperationException("NetFilter is already changing state."); _transitioning = true; IsRunning = false; api = _api;
        }
        var deleteStatus = 0; var deleteWatch = Stopwatch.StartNew(); long deleteMilliseconds, freeMilliseconds;
        try
        {
            if (api is not null) deleteStatus = api.DeleteRules();
            deleteMilliseconds = deleteWatch.ElapsedMilliseconds;
        }
        finally
        {
            var freeWatch = Stopwatch.StartNew();
            try { api?.Free(); }
            finally { freeMilliseconds = freeWatch.ElapsedMilliseconds; lock (_gate) { ReleaseNative(); _transitioning = false; } }
        }
        if (deleteStatus != 0) ThrowStatus("delete filtering rules", deleteStatus);
        return new(deleteMilliseconds, freeMilliseconds);
    }

    public Task<DriverRemovalResult> RemoveDriverAsync(CancellationToken cancellationToken)
        => Task.Run(() => RemoveDriverCore(cancellationToken), CancellationToken.None);

    private DriverRemovalResult RemoveDriverCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _driverRemoved) != 0) return new("Already removed", 0, 0, 0);
        var stopWatch = Stopwatch.StartNew(); WindowsDriverService.StopAsync(DriverName, TimeSpan.FromSeconds(15), CancellationToken.None).GetAwaiter().GetResult(); var stopMilliseconds = stopWatch.ElapsedMilliseconds;
        var unregisterWatch = Stopwatch.StartNew(); var sdkStatus = int.MinValue;
        try
        {
            var path = Path.Combine(DistributionDirectory, "nfapi.dll");
            if (File.Exists(path))
            {
                var library = NativeLibrary.Load(path);
                try { sdkStatus = Marshal.GetDelegateForFunctionPointer<UnregisterDelegate>(NativeLibrary.GetExport(library, "nf_unRegisterDriver"))(DriverName); }
                finally { NativeLibrary.Free(library); }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
        var unregisterMilliseconds = unregisterWatch.ElapsedMilliseconds;
        if (sdkStatus != 0)
        {
            var fallbackWatch = Stopwatch.StartNew();
            WindowsDriverService.StopAndDeleteAsync(DriverName, TimeSpan.FromSeconds(15), CancellationToken.None).GetAwaiter().GetResult();
            Volatile.Write(ref _driverRemoved, 1);
            return new("SCM fallback", stopMilliseconds, unregisterMilliseconds, fallbackWatch.ElapsedMilliseconds);
        }
        var disappearanceWatch = Stopwatch.StartNew();
        WindowsDriverService.WaitUntilDeletedAsync(DriverName, TimeSpan.FromSeconds(15), CancellationToken.None).GetAwaiter().GetResult();
        Volatile.Write(ref _driverRemoved, 1);
        return new("NetFilter SDK", stopMilliseconds, unregisterMilliseconds, disappearanceWatch.ElapsedMilliseconds);
    }

    public void PostUdpSend(ulong endpointId, IPEndPoint destination, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options = default) => PostUdp(endpointId, destination, payload, options, true);
    public void PostUdpReceive(ulong endpointId, IPEndPoint source, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options = default) => PostUdp(endpointId, source, payload, options, false);
    private void PostUdp(ulong endpointId, IPEndPoint endpoint, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> options, bool send)
    {
        lock (_gate)
        {
            if (!IsRunning || _api is null) return;
            byte* address = stackalloc byte[28];
            WriteSockAddr(address, endpoint);
            fixed (byte* data = payload) fixed (byte* optionData = options)
            {
                var optionPointer = options.IsEmpty ? IntPtr.Zero : (IntPtr)optionData;
                var status = send ? _api.UdpPostSend(endpointId, address, data, payload.Length, optionPointer) : _api.UdpPostReceive(endpointId, address, data, payload.Length, optionPointer);
                if (status != 0 && status != -2) throw new InvalidOperationException($"NetFilter UDP reinjection failed with status {status}.");
            }
        }
    }

    private void CreateHandler()
    {
        ThreadCallback threadStart = () => { }; ThreadCallback threadEnd = () => { };
        TcpInfoCallback tcpConnect = OnTcpConnect; TcpInfoCallback tcpInfo = (_, _) => { };
        TcpDataCallback tcpData = (_, _, _) => { }; EndpointCallback endpoint = _ => { };
        UdpInfoCallback udpCreated = OnUdpCreated; UdpInfoCallback udpClosed = OnUdpClosed; UdpRequestCallback udpRequest = (_, _) => { };
        UdpDataCallback udpReceive = (id, address, data, length, options) => OnUdpData(id, address, data, length, options, false);
        UdpDataCallback udpSend = (id, address, data, length, options) => OnUdpData(id, address, data, length, options, true);
        var roots = new Delegate[] { threadStart, threadEnd, tcpConnect, tcpInfo, tcpData, endpoint, udpCreated, udpClosed, udpRequest, udpReceive, udpSend };
        var handler = new NfEventHandler
        {
            ThreadStart = Marshal.GetFunctionPointerForDelegate(threadStart), ThreadEnd = Marshal.GetFunctionPointerForDelegate(threadEnd),
            TcpConnectRequest = Marshal.GetFunctionPointerForDelegate(tcpConnect), TcpConnected = Marshal.GetFunctionPointerForDelegate(tcpInfo), TcpClosed = Marshal.GetFunctionPointerForDelegate(tcpInfo),
            TcpReceive = Marshal.GetFunctionPointerForDelegate(tcpData), TcpSend = Marshal.GetFunctionPointerForDelegate(tcpData), TcpCanReceive = Marshal.GetFunctionPointerForDelegate(endpoint), TcpCanSend = Marshal.GetFunctionPointerForDelegate(endpoint),
            UdpCreated = Marshal.GetFunctionPointerForDelegate(udpCreated), UdpConnectRequest = Marshal.GetFunctionPointerForDelegate(udpRequest), UdpClosed = Marshal.GetFunctionPointerForDelegate(udpClosed),
            UdpReceive = Marshal.GetFunctionPointerForDelegate(udpReceive), UdpSend = Marshal.GetFunctionPointerForDelegate(udpSend), UdpCanReceive = Marshal.GetFunctionPointerForDelegate(endpoint), UdpCanSend = Marshal.GetFunctionPointerForDelegate(endpoint)
        };
        // nf_init retains NF_EventHandler* for its worker-thread lifetime. A managed field
        // is only pinned for the duration of the interop call, so the table must live in
        // explicitly allocated native memory until nf_free has stopped those threads.
        _callbacks = new NativeCallbackTable<NfEventHandler>(handler, roots);
    }

    private void OnTcpConnect(ulong id, NfTcpConnInfo* info)
    {
        if (info is null) return;
        try
        {
            var local = ReadSockAddr(info->LocalAddress, info->IpFamily); var remote = ReadSockAddr(info->RemoteAddress, info->IpFamily);
            var request = new TcpConnectRequest(id, info->ProcessId, GetProcessPath(info->ProcessId), local, remote);
            var decision = _events!.OnTcpConnect(request);
            if (decision.Action == TcpConnectAction.Redirect && decision.Destination is not null)
                WriteSockAddr(info->RemoteAddress, decision.Destination);
            else if (decision.Action == TcpConnectAction.Block)
                info->FilteringFlag = NfBlock;
            else
                info->FilteringFlag = 0;
        }
        catch { info->FilteringFlag = NfBlock; }
    }
    private void OnUdpCreated(ulong id, NfUdpConnInfo* info)
    {
        if (info is null) return;
        try { _events!.OnUdpCreated(new(id, info->ProcessId, GetProcessPath(info->ProcessId), ReadSockAddr(info->LocalAddress, info->IpFamily))); } catch { }
    }
    private void OnUdpClosed(ulong id, NfUdpConnInfo* _) { try { _events!.OnUdpClosed(id); } catch { } }
    private void OnUdpData(ulong id, byte* address, byte* data, int length, IntPtr options, bool outbound)
    {
        if (address is null || length is < 0 or > 65535 || length > 0 && data is null) return;
        var optionBytes = CopyUdpOptions(options);
        try { _events!.OnUdpPacket(new(id, ReadSockAddr(address, *(ushort*)address), new ReadOnlySpan<byte>(data, length).ToArray(), outbound, optionBytes)); }
        catch { /* An uncertain filtered packet must remain blocked. */ }
    }

    private static byte[] CopyUdpOptions(IntPtr options)
    {
        if (options == IntPtr.Zero) return [];
        var optionLength = Marshal.ReadInt32(options, 4); if (optionLength is < 0 or > 65536) return [];
        var result = new byte[8 + Math.Max(optionLength, 1)]; Marshal.Copy(options, result, 0, result.Length); return result;
    }

    private string GetProcessPath(uint processId)
    {
        const int capacity = 32_768;
        var buffer = ArrayPool<char>.Shared.Rent(capacity);
        try
        {
            if (!_api!.GetProcessName(processId, buffer, (uint)capacity)) return "";
            var end = Array.IndexOf(buffer, '\0', 0, capacity);
            return new string(buffer, 0, end >= 0 ? end : capacity);
        }
        finally { ArrayPool<char>.Shared.Return(buffer); }
    }
    private static IPEndPoint ReadSockAddr(byte* bytes, ushort family)
    {
        var port = (bytes[2] << 8) | bytes[3];
        return family == 2 ? new(new IPAddress(new ReadOnlySpan<byte>(bytes + 4, 4)), port) : new(new IPAddress(new ReadOnlySpan<byte>(bytes + 8, 16), *(uint*)(bytes + 24)), port);
    }
    private static void WriteSockAddr(byte* bytes, IPEndPoint endpoint)
    {
        new Span<byte>(bytes, 28).Clear(); var family = endpoint.AddressFamily == AddressFamily.InterNetwork ? (ushort)2 : (ushort)23; *(ushort*)bytes = family; bytes[2] = (byte)(endpoint.Port >> 8); bytes[3] = (byte)endpoint.Port;
        var addressLength = family == 2 ? 4 : 16;
        if (!endpoint.Address.TryWriteBytes(new Span<byte>(bytes + (family == 2 ? 4 : 8), addressLength), out var written) || written != addressLength)
            throw new InvalidOperationException("Could not encode the UDP endpoint address.");
        if (family == 23) *(uint*)(bytes + 24) = (uint)endpoint.Address.ScopeId;
    }
    private static bool IsAdministrator() { using var identity = System.Security.Principal.WindowsIdentity.GetCurrent(); return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator); }
    private static void ThrowStatus(string operation, int status) => throw new InvalidOperationException($"NetFilter could not {operation}; status {status}.");
    private void ReleaseNative()
    {
        _events = null; _api = null; var callbacks = _callbacks; _callbacks = null;
        try { if (_library != IntPtr.Zero) NativeLibrary.Free(_library); }
        finally { _library = IntPtr.Zero; callbacks?.Dispose(); }
    }
    public ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposeState, 1, 0) != 0) return ValueTask.CompletedTask;
        var cleanup = Task.Run(() =>
        {
            Exception? nativeError = null; Exception? serviceError = null;
            try { DeactivateCore(CancellationToken.None); } catch (Exception ex) { nativeError = ex; }
            try { RemoveDriverCore(CancellationToken.None); } catch (Exception ex) { serviceError = ex; }
            if (nativeError is not null && serviceError is not null) throw new AggregateException("NetFilter native and service cleanup both failed.", nativeError, serviceError);
            if (nativeError is not null) throw nativeError;
            if (serviceError is not null) throw serviceError;
        });
        var completion = cleanup.ContinueWith(task =>
        {
            try { task.GetAwaiter().GetResult(); Volatile.Write(ref _disposeState, 2); }
            catch { Volatile.Write(ref _disposeState, 0); throw; }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new ValueTask(completion);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ThreadCallback();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void EndpointCallback(ulong id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void TcpInfoCallback(ulong id, NfTcpConnInfo* info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void TcpDataCallback(ulong id, byte* data, int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void UdpInfoCallback(ulong id, NfUdpConnInfo* info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void UdpRequestCallback(ulong id, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void UdpDataCallback(ulong id, byte* address, byte* data, int length, IntPtr options);
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct NfEventHandler { public IntPtr ThreadStart, ThreadEnd, TcpConnectRequest, TcpConnected, TcpClosed, TcpReceive, TcpSend, TcpCanReceive, TcpCanSend, UdpCreated, UdpConnectRequest, UdpClosed, UdpReceive, UdpSend, UdpCanReceive, UdpCanSend; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct NfTcpConnInfo { public uint FilteringFlag, ProcessId; public byte Direction; public ushort IpFamily; public fixed byte LocalAddress[28]; public fixed byte RemoteAddress[28]; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct NfUdpConnInfo { public uint ProcessId; public ushort IpFamily; public fixed byte LocalAddress[28]; }
    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)] private struct NfRuleEx
    {
        public int Protocol; public uint ProcessId; public byte Direction; public ushort LocalPort, RemotePort, IpFamily;
        public fixed byte LocalAddress[16], LocalMask[16], RemoteAddress[16], RemoteMask[16]; public uint FilteringFlag; public fixed char ProcessName[260];
        public ushort LocalLow, LocalHigh, RemoteLow, RemoteHigh; public fixed byte RedirectTo[28]; public uint LocalProxyProcessId;
    }
    private sealed class NativeApi
    {
        public readonly InitDelegate Init; public readonly FreeDelegate Free; public readonly RegisterDelegate RegisterDriver; public readonly SetOptionsDelegate SetOptions; public readonly DeleteRulesDelegate DeleteRules; public readonly AddRuleDelegate AddRuleEx; public readonly GetProcessNameDelegate GetProcessName; public readonly UdpPostDelegate UdpPostSend, UdpPostReceive;
        public NativeApi(IntPtr library) { Init = Load<InitDelegate>(library, "nf_init"); Free = Load<FreeDelegate>(library, "nf_free"); RegisterDriver = Load<RegisterDelegate>(library, "nf_registerDriverEx"); SetOptions = Load<SetOptionsDelegate>(library, "nf_setOptions"); DeleteRules = Load<DeleteRulesDelegate>(library, "nf_deleteRules"); AddRuleEx = Load<AddRuleDelegate>(library, "nf_addRuleEx"); GetProcessName = Load<GetProcessNameDelegate>(library, "nf_getProcessNameW"); UdpPostSend = Load<UdpPostDelegate>(library, "nf_udpPostSend"); UdpPostReceive = Load<UdpPostDelegate>(library, "nf_udpPostReceive"); }
        private static T Load<T>(IntPtr library, string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] private delegate int InitDelegate(string name, IntPtr handler);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] private delegate int RegisterDelegate(string name, string path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] private delegate int UnregisterDelegate(string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetOptionsDelegate(uint threads, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DeleteRulesDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AddRuleDelegate(ref NfRuleEx rule, int toHead);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private delegate bool GetProcessNameDelegate(uint processId, [Out] char[] buffer, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int UdpPostDelegate(ulong id, byte* address, byte* data, int length, IntPtr options);
}
