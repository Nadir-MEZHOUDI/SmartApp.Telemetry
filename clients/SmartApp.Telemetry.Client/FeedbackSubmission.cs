namespace SmartApp.Telemetry.Client;

/// <summary>A report the user chose to send. <paramref name="ClientReference"/> must stay the same across retries.</summary>
public sealed record FeedbackSubmission(
    Guid ClientReference,
    string Kind,
    string Description,
    DateTimeOffset WrittenAt,
    string? Page = null,
    string? ReporterName = null,
    string? Contact = null,
    string? Organization = null);

public enum FeedbackSendOutcome
{
    Sent,
    /// <summary>The server refused the report (validation); sending it again will not help.</summary>
    Rejected,
    /// <summary>Offline, timeout, rate limit, server error, or a Debug build pointed at a remote endpoint.</summary>
    RetryLater
}

public sealed record FeedbackSendResult(FeedbackSendOutcome Outcome, Guid? ServerId = null, string? Error = null);
