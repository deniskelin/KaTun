using System.Text;
using System.Text.RegularExpressions;
using AppTun.Core.Configuration;

namespace AppTun.Core.Rules;

public sealed record RegexScanProgress(string CurrentPath, int Files, int Directories, int Skipped);
public sealed record RegexScanResult(
    RegexScanStatus Status,
    IReadOnlyList<ResolvedRuleTarget> Targets,
    int FileCount,
    int DirectoryCount,
    int SkippedCount,
    DateTimeOffset? ScannedUtc,
    string? Error = null);

/// <summary>Searches fixed local disks without following reparse points.</summary>
public sealed class RegexRuleScanner
{
    public const int MaximumPatternLength = 512;
    public const int MaximumMatches = 5_000;
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
    private readonly IReadOnlyList<string>? _searchRoots;

    public RegexRuleScanner(IEnumerable<string>? searchRoots = null) =>
        _searchRoots = searchRoots?.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public Task<RegexScanResult> SearchAsync(
        string pattern,
        bool recursive,
        IProgress<RegexScanProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Search(pattern, recursive, progress, cancellationToken), CancellationToken.None);

    private RegexScanResult Search(string pattern, bool recursive, IProgress<RegexScanProgress>? progress, CancellationToken cancellationToken)
    {
        Regex regex;
        try { regex = CreateRegex(pattern); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or RegexMatchTimeoutException)
        {
            return new(RegexScanStatus.Failed, [], 0, 0, 0, null, ex.Message);
        }

        var targets = new List<ResolvedRuleTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        try
        {
            foreach (var root in ResolveRoots(pattern))
            {
                if (!Directory.Exists(root)) { skipped++; continue; }
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var directory = pending.Pop();
                    progress?.Report(new(directory,
                        targets.Count(target => target.Kind == RuleKind.Executable),
                        targets.Count(target => target.Kind == RuleKind.Directory), skipped));

                    if (Matches(regex, directory) && seen.Add("D|" + directory))
                        targets.Add(new() { Kind = RuleKind.Directory, Path = RuleMatcher.Normalize(directory), Recursive = recursive });

                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly).ToArray(); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                    { skipped++; files = []; }
                    foreach (var file in files)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var normalized = RuleMatcher.Normalize(file);
                        if (Matches(regex, normalized) && seen.Add("F|" + normalized))
                            targets.Add(new() { Kind = RuleKind.Executable, Path = normalized });
                        if (targets.Count > MaximumMatches)
                            return Finish(RegexScanStatus.TooBroad, targets.Take(MaximumMatches).ToArray(), skipped,
                                "Pattern is too broad (5,000+ matches).");
                    }

                    IEnumerable<string> children;
                    try { children = Directory.EnumerateDirectories(directory).ToArray(); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                    { skipped++; children = []; }
                    foreach (var child in children)
                    {
                        try
                        {
                            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                            pending.Push(child);
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { skipped++; }
                    }
                }
            }
            return Finish(RegexScanStatus.Complete, targets, skipped, null);
        }
        catch (OperationCanceledException)
        {
            return new(RegexScanStatus.Canceled, [], 0, 0, skipped, null, "Search canceled.");
        }
        catch (RegexMatchTimeoutException ex)
        {
            return new(RegexScanStatus.Failed, [], 0, 0, skipped, null, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(RegexScanStatus.Failed, [], 0, 0, skipped, null, ex.Message);
        }
    }

    public static Regex CreateRegex(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) throw new ArgumentException("Pattern is required.", nameof(pattern));
        if (pattern.Length > MaximumPatternLength) throw new ArgumentException("Pattern cannot exceed 512 characters.", nameof(pattern));
        return new(
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
            MatchTimeout);
    }

    internal IReadOnlyList<string> ResolveRoots(string pattern)
    {
        if (_searchRoots is not null) return _searchRoots;
        var prefix = TryExtractFixedPathPrefix(pattern);
        if (!string.IsNullOrEmpty(prefix))
        {
            var existing = prefix;
            while (!string.IsNullOrEmpty(existing) && !Directory.Exists(existing)) existing = Path.GetDirectoryName(existing);
            if (!string.IsNullOrEmpty(existing)) return [existing];
        }
        return DriveInfo.GetDrives()
            .Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady)
            .Select(drive => drive.RootDirectory.FullName).ToArray();
    }

    public static string? TryExtractFixedPathPrefix(string pattern)
    {
        // Accept a literal drive/UNC prefix and stop at the first active regex token.
        var value = pattern.StartsWith('^') ? pattern[1..] : pattern;
        var builder = new StringBuilder();
        for (var index = 0; index < value.Length; index++)
        {
            var ch = value[index];
            if (ch == '\\' && index + 1 < value.Length)
            {
                var next = value[index + 1];
                if (next is '\\' or '.' or '-' or ' ' or '(' or ')' or '[' or ']' or '{' or '}' or '+')
                { builder.Append(next); index++; continue; }
                break;
            }
            if (ch is '.' or '*' or '+' or '?' or '[' or '(' or '{' or '$' or '|') break;
            builder.Append(ch);
        }
        var candidate = builder.ToString();
        return Path.IsPathFullyQualified(candidate) ? candidate : null;
    }

    private static bool Matches(Regex regex, string path) => regex.IsMatch(RuleMatcher.Normalize(path));

    private static RegexScanResult Finish(RegexScanStatus status, IReadOnlyList<ResolvedRuleTarget> targets, int skipped, string? error) =>
        new(status, targets,
            targets.Count(target => target.Kind == RuleKind.Executable),
            targets.Count(target => target.Kind == RuleKind.Directory),
            skipped, status == RegexScanStatus.Complete ? DateTimeOffset.UtcNow : null, error);
}
