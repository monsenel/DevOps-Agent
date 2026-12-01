using System.Text.Json;
using DevOpsAgent.Application.Abstractions;
using DevOpsAgent.Application.Agent;
using DevOpsAgent.Application.Chat;
using DevOpsAgent.Application.Discovery;
using DevOpsAgent.Application.Updates;
using DevOpsAgent.Domain.Servers;
using Microsoft.Extensions.Options;

namespace DevOpsAgent.Infrastructure.Collectors;

public sealed class UpdatesCollectorService(
    ISshRunner sshRunner,
    IOptions<UpdateCollectorOptions> options) : IUpdatesCollector
{
    public async Task<CollectedUpdateResult> CollectAsync(Server server, bool cacheOnly, CancellationToken cancellationToken)
    {
        var collector = new UpdatesCollector(options.Value, cacheOnly);
        var context = new ServerContext(server, sshRunner);
        if (!await collector.IsApplicableAsync(context, cancellationToken))
            throw new InvalidOperationException("This server has no supported package manager installed (apt-get, dnf, or apk).");
        var raw = await collector.CollectAsync(context, cancellationToken);
        if (raw.ExitCode is not null and not 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(raw.StandardError) ? "Update scan failed." : raw.StandardError);
        var parsed = collector.Parse(raw);
        if (!parsed.IsSuccess || parsed.Data is null)
            throw new InvalidOperationException(parsed.Error ?? "Could not parse the update scan.");
        var output = JsonSerializer.Deserialize<UpdateCollectionOutput>(raw.StandardOutput)
            ?? throw new InvalidOperationException("Update scan output is invalid.");
        var manager = output.PackageManager ?? (output.ApkOutput.Length > 0
            ? PackageManagerKind.Apk
            : output.AptOutput.Length > 0
                ? PackageManagerKind.Apt
                : PackageManagerKind.Dnf);
        return new(manager, JsonSerializer.Serialize(parsed.Data.Value.Deserialize<UpdatePackageDto[]>() ?? []),
            output.PackageListsRefreshedAtUtc, output.CacheOnly, JsonSerializer.Serialize(UpdatesCollector.ParseSources(output)));
    }

    public async Task<UpdateSimulationResult> SimulateAsync(Server server, IReadOnlyList<string> packages, CancellationToken cancellationToken)
    {
        if (packages.Count == 0)
        {
            return new UpdateSimulationResult(false, string.Empty, "Select at least one package to simulate.");
        }

        var command = ToolCommandBuilder.BuildSimulateUpdates(packages);
        var result = await sshRunner.RunAsync(server.Id, command, new SshRunOptions(TimeSpan.FromSeconds(60)), cancellationToken);
        var combined = string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardOutput
            : string.IsNullOrWhiteSpace(result.StandardOutput)
                ? result.StandardError
                : $"{result.StandardOutput.TrimEnd()}\n{result.StandardError}";
        var redacted = ChatContentRedactor.Redact(combined.Trim());
        return result.ExitCode == 0
            ? new UpdateSimulationResult(true, redacted.Length == 0 ? "Dry-run simulation completed with no output." : redacted)
            : new UpdateSimulationResult(false, redacted, $"Dry-run exited with code {result.ExitCode}.");
    }
}
