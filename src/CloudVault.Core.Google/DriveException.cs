using CloudVault.Core.Domain.Google;
namespace CloudVault.Core.Google;

/// <summary>Non-retryable (or retries exhausted) Drive failure, already classified by <see cref="RetryPolicy"/>.</summary>
public sealed class DriveException(RetryAction action, int status, string? reason, string message, Exception? inner = null)
    : Exception(SecretRedactor.Redact(message), inner)
{
    public RetryAction Action { get; } = action;
    public int Status { get; } = status;
    public string? Reason { get; } = reason;
}
