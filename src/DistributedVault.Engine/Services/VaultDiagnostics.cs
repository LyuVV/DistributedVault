using DistributedVault.Core;

namespace DistributedVault.Engine.Services;

internal interface IVaultDiagnostics
{
    void ReportIssue(VaultIssue issue);
}

internal sealed class VaultDiagnostics : IVaultDiagnostics
{
    private readonly List<VaultIssue> _issues = [];
    private readonly object _sync = new();

    public event EventHandler<VaultIssueEventArgs>? IssueDetected;

    public IReadOnlyList<VaultIssue> RecentIssues
    {
        get { lock (_sync) return [.. _issues]; }
    }

    public void ReportIssue(VaultIssue issue)
    {
        lock (_sync)
        {
            _issues.Add(issue);
            if (_issues.Count > 100)
                _issues.RemoveAt(0);
        }
        IssueDetected?.Invoke(this, new VaultIssueEventArgs(issue));
    }
}
