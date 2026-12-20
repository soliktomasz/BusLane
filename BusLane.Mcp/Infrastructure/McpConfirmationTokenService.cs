namespace BusLane.Mcp.Infrastructure;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

public sealed record ConfirmationTokenInfo(
    string Token,
    DateTimeOffset ExpiresAt,
    string Operation);

/// <summary>
/// Issues and validates single-use, parameter-bound, short-lived confirmation tokens for two-step MCP operations.
/// </summary>
public interface IMcpConfirmationTokenService
{
    ConfirmationTokenInfo Issue(string operation, string fingerprint, TimeSpan? ttl = null);
    void ConsumeOrThrow(string? token, string operation, string fingerprint);
}

public sealed class McpConfirmationTokenService : IMcpConfirmationTokenService
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(3);

    private sealed record StoredToken(string Operation, string FingerprintHash, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, StoredToken> _tokens = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public McpConfirmationTokenService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ConfirmationTokenInfo Issue(string operation, string fingerprint, TimeSpan? ttl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        PurgeExpired();

        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.Add(ttl ?? DefaultTtl);
        var token = $"blc_{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}";
        var hash = HashFingerprint(fingerprint);

        _tokens[token] = new StoredToken(operation, hash, expiresAt);
        return new ConfirmationTokenInfo(token, expiresAt, operation);
    }

    public void ConsumeOrThrow(string? token, string operation, string fingerprint)
    {
        PurgeExpired();

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new McpToolException(
                "CONFIRMATION_REQUIRED",
                $"Operation '{operation}' requires a confirmationToken from a prior preview/dryRun call.",
                "Run the preview/dryRun step first, review the impact with the user, then pass the returned confirmationToken.");
        }

        if (!_tokens.TryRemove(token.Trim(), out var stored))
        {
            throw new McpToolException(
                "INVALID_CONFIRMATION_TOKEN",
                "The confirmationToken is missing, already used, or expired.",
                "Run the preview/dryRun step again to generate a fresh confirmationToken.");
        }

        if (stored.ExpiresAt < _timeProvider.GetUtcNow())
        {
            throw new McpToolException(
                "EXPIRED_CONFIRMATION_TOKEN",
                "The confirmationToken has expired.",
                "Run the preview/dryRun step again to generate a fresh confirmationToken.");
        }

        var expectedHash = HashFingerprint(fingerprint);
        if (!string.Equals(stored.Operation, operation, StringComparison.Ordinal) ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(stored.FingerprintHash),
                Encoding.UTF8.GetBytes(expectedHash)))
        {
            throw new McpToolException(
                "CONFIRMATION_MISMATCH",
                "The confirmationToken does not match this operation or its parameters.",
                "Do not alter target connection, entity, or parameters between preview and execution.");
        }
    }

    public static string BuildFingerprint(params string?[] parts)
    {
        // A JSON array keeps parts apart (a '|' inside a body cannot shift into the next part) and keeps case.
        return System.Text.Json.JsonSerializer.Serialize(parts.Select(static p => (p ?? string.Empty).Trim()));
    }

    private static string HashFingerprint(string fingerprint)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        return Convert.ToHexString(bytes);
    }

    private void PurgeExpired()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var kvp in _tokens)
        {
            if (kvp.Value.ExpiresAt < now)
            {
                _tokens.TryRemove(kvp.Key, out _);
            }
        }
    }
}
