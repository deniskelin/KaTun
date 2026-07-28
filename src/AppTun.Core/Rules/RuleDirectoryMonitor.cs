using AppTun.Core.Configuration;

namespace AppTun.Core.Rules;

public sealed class RuleDirectoryMonitor : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Timer _debounce;
    private readonly Timer _reconcile;
    public event EventHandler? Changed;

    public RuleDirectoryMonitor(IEnumerable<RuleDefinition> rules, TimeSpan? reconcileInterval = null)
    {
        _debounce = new(_ => Changed?.Invoke(this, EventArgs.Empty), null, Timeout.Infinite, Timeout.Infinite);
        _reconcile = new(_ => Changed?.Invoke(this, EventArgs.Empty), null, reconcileInterval ?? TimeSpan.FromSeconds(30), reconcileInterval ?? TimeSpan.FromSeconds(30));
        foreach (var rule in RuleMaterializer.Materialize(rules).Where(x => x.Kind == RuleKind.Directory && Directory.Exists(x.Path)))
        {
            var watcher = new FileSystemWatcher(rule.Path, "*.exe") { IncludeSubdirectories = rule.Recursive, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
            FileSystemEventHandler changed = (_, _) => _debounce.Change(300, Timeout.Infinite);
            RenamedEventHandler renamed = (_, _) => _debounce.Change(300, Timeout.Infinite);
            watcher.Created += changed; watcher.Deleted += changed; watcher.Changed += changed; watcher.Renamed += renamed; watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
    }
    public void Dispose() { foreach (var watcher in _watchers) watcher.Dispose(); _debounce.Dispose(); _reconcile.Dispose(); }
}
