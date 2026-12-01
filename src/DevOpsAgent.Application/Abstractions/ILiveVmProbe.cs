using DevOpsAgent.Application.Discovery;
using DevOpsAgent.Application.Monitoring;
using DevOpsAgent.Domain.Servers;

namespace DevOpsAgent.Application.Abstractions;

public sealed record LiveVmProbeResult(
    ParsedMetrics? Metrics,
    ProcessDiscoveryResult? ProcessSnapshot,
    IReadOnlyList<ListenerInfo> Listeners,
    DateTimeOffset CapturedAtUtc,
    string? Warning = null);

public sealed record ServiceLogTailResult(
    bool Succeeded,
    string Target,
    string Kind,
    string Content,
    DateTimeOffset CapturedAtUtc,
    string? Error = null);

public sealed record DiskBreakdownResult(
    bool Succeeded,
    string Content,
    DateTimeOffset CapturedAtUtc,
    string? Error = null);

public interface ILiveVmProbe
{
    Task<LiveVmProbeResult> ProbeAsync(Server server, CancellationToken cancellationToken);

    Task<ServiceLogTailResult> TailLogsAsync(Server server, string kind, string target, int lines, CancellationToken cancellationToken) =>
        Task.FromResult(new ServiceLogTailResult(false, target, kind, string.Empty, DateTimeOffset.UtcNow, "Live log tailing is not implemented."));

    Task<DiskBreakdownResult> FetchDiskBreakdownAsync(Server server, CancellationToken cancellationToken) =>
        Task.FromResult(new DiskBreakdownResult(false, string.Empty, DateTimeOffset.UtcNow, "Disk breakdown is not implemented."));
}
