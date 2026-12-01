using DevOpsAgent.Application.Chat;

namespace DevOpsAgent.Application.Monitoring;

public static class AlertTriagePromptBuilder
{
    public static string BuildPrompt(AlertDto alert)
    {
        ArgumentNullException.ThrowIfNull(alert);

        var rule = Sanitize(alert.Rule, "unknown-rule");
        var target = Sanitize(alert.Target, "unknown-target");
        var title = Sanitize(alert.Title, "Untitled alert");
        var details = Sanitize(alert.Details, "No additional details recorded.");

        return $"Triage this {alert.Severity} alert ({rule}) for {target}.\n"
            + $"Title: {title}\n"
            + $"Details: {details}\n"
            + "Inspect logs, service status, and system metrics using read-only tools first, identify the likely root cause, "
            + "and propose safe remediation steps without executing any mutating actions automatically.";
    }

    public static string BuildChatUrl(AlertDto alert) =>
        $"/agent-chat?prompt={Uri.EscapeDataString(BuildPrompt(alert))}";

    private static string Sanitize(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return ChatContentRedactor.Redact(value.Trim());
    }
}
