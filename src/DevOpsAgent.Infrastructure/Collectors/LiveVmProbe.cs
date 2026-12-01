using System.Globalization;
using DevOpsAgent.Application.Abstractions;
using DevOpsAgent.Application.Chat;
using DevOpsAgent.Application.Discovery;
using DevOpsAgent.Application.Monitoring;
using DevOpsAgent.Domain.Servers;

namespace DevOpsAgent.Infrastructure.Collectors;

public sealed class LiveVmProbe(
    ISshRunner sshRunner,
    TimeProvider timeProvider) : ILiveVmProbe
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    public const string DiskBreakdownCommand =
        "printf '=== Filesystems (df -hP) ===\\n'; df -hP 2>&1; df_rc=$?; "
        + "if command -v docker >/dev/null 2>&1; then "
        + "printf '\\n=== Docker disk usage (docker system df) ===\\n'; docker system df 2>&1 || true; "
        + "printf '\\n=== Container sizes (docker ps -s) ===\\n'; docker ps -s --format '{{.Names}}\\t{{.Size}}' 2>&1 || true; "
        + "fi; exit $df_rc";

    public async Task<LiveVmProbeResult> ProbeAsync(Server server, CancellationToken cancellationToken)
    {
        var context = new ServerContext(server, sshRunner);
        var processCollector = new ProcessCollector();
        var listenerCollector = new ListenerCollector();

        ParsedMetrics? metrics = null;
        ProcessDiscoveryResult? processSnapshot = null;
        IReadOnlyList<ListenerInfo> listeners = [];
        var warnings = new List<string>();

        // Sample metrics twice cleanly if needed, or take current counters + Mem/Disk/Load/Cores immediately.
        var metricFirst = await sshRunner.RunAsync(server.Id, MetricsParser.CollectionCommand,
            new SshRunOptions(CommandTimeout), cancellationToken);
        if (metricFirst.ExitCode == 0)
        {
            var firstParsed = MetricsParser.Parse(metricFirst.StandardOutput);
            await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
            var metricSecond = await sshRunner.RunAsync(server.Id, MetricsParser.CollectionCommand,
                new SshRunOptions(CommandTimeout), cancellationToken);
            metrics = metricSecond.ExitCode == 0
                ? MetricsParser.Parse(metricSecond.StandardOutput, firstParsed, TimeSpan.FromMilliseconds(350))
                : firstParsed;
        }
        else if (!string.IsNullOrWhiteSpace(metricFirst.StandardError))
        {
            warnings.Add($"Metrics: {metricFirst.StandardError.Trim()}");
        }

        if (await processCollector.IsApplicableAsync(context, cancellationToken))
        {
            var procOutput = await processCollector.CollectAsync(context, cancellationToken);
            var procParsed = processCollector.Parse(procOutput);
            if (procParsed.IsSuccess && procParsed.Data is { } element)
            {
                processSnapshot = System.Text.Json.JsonSerializer.Deserialize<ProcessDiscoveryResult>(element.GetRawText());
            }
            if (!string.IsNullOrWhiteSpace(procOutput.StandardError))
            {
                warnings.Add(procOutput.StandardError.Trim());
            }
        }

        if (await listenerCollector.IsApplicableAsync(context, cancellationToken))
        {
            var listenerOutput = await listenerCollector.CollectAsync(context, cancellationToken);
            var listenerParsed = listenerCollector.Parse(listenerOutput);
            if (listenerParsed.IsSuccess && listenerParsed.Data is { } element)
            {
                var result = System.Text.Json.JsonSerializer.Deserialize<ListenerDiscoveryResult>(element.GetRawText());
                if (result is not null)
                {
                    listeners = result.Listeners;
                }
            }
        }

        return new LiveVmProbeResult(
            metrics,
            processSnapshot,
            listeners,
            timeProvider.GetUtcNow(),
            warnings.Count > 0 ? string.Join(" · ", warnings) : null);
    }

    public async Task<ServiceLogTailResult> TailLogsAsync(Server server, string kind, string target, int lines, CancellationToken cancellationToken)
    {
        var trimmed = target?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return new ServiceLogTailResult(false, trimmed, kind, string.Empty, timeProvider.GetUtcNow(), "Target service or container name is required.");
        }

        var clampedLines = Math.Clamp(lines, 10, 200);
        var quoted = RemoteCommand.ShellQuote(trimmed);
        var command = kind.ToLowerInvariant() switch
        {
            "docker" => $"docker logs --tail {clampedLines} --timestamps -- {quoted} 2>&1",
            "systemd" => $"journalctl -u {quoted} -n {clampedLines} --no-pager 2>&1",
            _ => throw new ArgumentException($"Unsupported log target kind '{kind}'.", nameof(kind))
        };

        var result = await sshRunner.RunAsync(server.Id, command, new SshRunOptions(CommandTimeout), cancellationToken);
        var redacted = RedactCombinedOutput(result);
        return result.ExitCode == 0
            ? new ServiceLogTailResult(true, trimmed, kind, redacted.Length == 0 ? "(no log lines returned)" : redacted, timeProvider.GetUtcNow())
            : new ServiceLogTailResult(false, trimmed, kind, redacted, timeProvider.GetUtcNow(), $"Log command exited with code {result.ExitCode}.");
    }

    public async Task<DiskBreakdownResult> FetchDiskBreakdownAsync(Server server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        var result = await sshRunner.RunAsync(server.Id, DiskBreakdownCommand, new SshRunOptions(CommandTimeout), cancellationToken);
        var redacted = RedactCombinedOutput(result);
        return result.ExitCode == 0
            ? new DiskBreakdownResult(true, redacted.Length == 0 ? "(no disk output returned)" : redacted, timeProvider.GetUtcNow())
            : new DiskBreakdownResult(false, redacted, timeProvider.GetUtcNow(),
                $"Disk breakdown command exited with code {result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.");
    }

    private static string RedactCombinedOutput(RemoteCommandResult result)
    {
        var combined = string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : string.IsNullOrWhiteSpace(result.StandardOutput)
                ? result.StandardError
                : $"{result.StandardOutput.TrimEnd()}\n{result.StandardError}";
        return ChatContentRedactor.Redact(combined.TrimEnd());
    }
}
