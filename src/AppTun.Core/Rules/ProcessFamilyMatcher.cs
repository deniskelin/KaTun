using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AppTun.Core.Rules;

/// <summary>
/// Extends application matching to descendants of a matched process. This is
/// needed by packaged desktop applications whose network work is delegated to
/// a helper executable installed outside the application's package directory.
/// </summary>
public sealed class ProcessFamilyMatcher(ApplicationMatcherService matcher)
{
    private const int MaximumAncestorDepth = 16;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(2);
    private readonly ConcurrentDictionary<uint, CachedResult> _cache = new();

    public bool TryMatch(uint processId, out RuleMatch match)
    {
        match = default!;
        if (processId == 0) return false;
        if (_cache.TryGetValue(processId, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            match = cached.Match!;
            return cached.Match is not null;
        }

        var visited = new HashSet<uint> { processId };
        var current = processId;
        for (var depth = 0; depth < MaximumAncestorDepth; depth++)
        {
            if (!WindowsProcessTree.TryGetParentProcessId(current, out var parentId) ||
                parentId == 0 || !visited.Add(parentId)) break;
            current = parentId;

            if (!WindowsProcessTree.TryGetImagePath(current, out var parentPath)) continue;
            try
            {
                if (matcher.TryMatch(parentPath, out match))
                {
                    // The nearest matching ancestor owns the process family. If it
                    // does not opt in, do not cross that application's boundary to
                    // inherit a more distant ancestor's rule.
                    var result = match.ProxyChildProcesses ? match : null;
                    _cache[processId] = new(result, DateTimeOffset.UtcNow + CacheDuration);
                    return result is not null;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // The ordinary matcher already reports regex failures for the
                // connecting process. A helper-process ancestry check should
                // remain best-effort and never break the connection callback.
            }
        }

        _cache[processId] = new(null, DateTimeOffset.UtcNow + CacheDuration);
        return false;
    }

    private sealed record CachedResult(RuleMatch? Match, DateTimeOffset ExpiresAt);
}

internal static class WindowsProcessTree
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static bool TryGetParentProcessId(uint processId, out uint parentProcessId)
    {
        parentProcessId = 0;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return false;
        try
        {
            var status = NtQueryInformationProcess(
                handle,
                0,
                out var information,
                Marshal.SizeOf<ProcessBasicInformation>(),
                IntPtr.Zero);
            if (status != 0) return false;
            parentProcessId = unchecked((uint)information.InheritedFromUniqueProcessId.ToInt64());
            return true;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static bool TryGetImagePath(uint processId, out string path)
    {
        path = "";
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return false;
        try
        {
            var capacity = 32_768u;
            var buffer = new StringBuilder((int)capacity);
            if (!QueryFullProcessImageName(handle, 0, buffer, ref capacity)) return false;
            path = buffer.ToString();
            return !string.IsNullOrWhiteSpace(path);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        IntPtr processHandle,
        int flags,
        StringBuilder exeName,
        ref uint size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        out ProcessBasicInformation processInformation,
        int processInformationLength,
        IntPtr returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }
}
