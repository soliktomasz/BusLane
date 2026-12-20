namespace BusLane.Services.Infrastructure;

using System.Text.RegularExpressions;

/// <summary>
/// Redacts secrets such as Azure Service Bus shared access keys, bearer tokens, and webhook URLs from text output.
/// </summary>
public interface ISecretRedactor
{
    /// <summary>
    /// Redacts credentials and secret tokens while optionally preserving Service Bus hostnames for operational visibility.
    /// </summary>
    string? RedactSecrets(string? value, bool redactHostnames = false);
}

/// <summary>
/// Default regex-based secret redactor shared by diagnostics and MCP responses.
/// </summary>
public sealed partial class SecretRedactor : ISecretRedactor
{
    public static SecretRedactor Instance { get; } = new();

    public string? RedactSecrets(string? value, bool redactHostnames = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var redacted = SharedAccessKeyPattern().Replace(value, "SharedAccessKey=<redacted>");
        redacted = SharedAccessSignaturePattern().Replace(redacted, "SharedAccessSignature <redacted>");
        redacted = BearerTokenPattern().Replace(redacted, "Bearer <redacted>");
        redacted = SigQueryParamPattern().Replace(redacted, "$1<redacted>");

        if (redactHostnames)
        {
            redacted = EndpointPattern().Replace(redacted, "Endpoint=sb://<redacted>/");
            redacted = ServiceBusHostPattern().Replace(redacted, "<redacted>");
        }

        return redacted;
    }

    [GeneratedRegex(@"SharedAccessKey=[^;\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex SharedAccessKeyPattern();

    [GeneratedRegex(@"SharedAccessSignature\s+[^\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex SharedAccessSignaturePattern();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenPattern();

    [GeneratedRegex(@"([?&](?:sig|code|token|api-key|apikey|secret)=)[^&\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex SigQueryParamPattern();

    [GeneratedRegex(@"Endpoint=sb://[^;/\s]+/?", RegexOptions.IgnoreCase)]
    private static partial Regex EndpointPattern();

    [GeneratedRegex(@"[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.servicebus\.windows\.net", RegexOptions.IgnoreCase)]
    private static partial Regex ServiceBusHostPattern();
}
