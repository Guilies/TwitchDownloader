using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TwitchDownloaderCore.Tools
{
    internal static class TwitchGqlClient
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        // GraphQL failures often arrive with HTTP 200. Validate the envelope before
        // callers use the data, and recreate requests when retrying transient failures.
        internal static async Task<T> SendAsync<T>(HttpClient client,
            Func<HttpRequestMessage> createRequest, string operation,
            Func<T, bool> hasExpectedData, CancellationToken cancellationToken = default)
        {
            const int maxAttempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    using var request = createRequest();
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        throw new IncompleteResponseException("Twitch returned an empty or malformed GraphQL response.");

                    if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                    {
                        var messages = errors.EnumerateArray().Select(error =>
                            error.TryGetProperty("message", out var message) ? message.GetString() : "Unknown GraphQL error").ToArray();
                        var detail = string.Join("; ", messages);
                        if (messages.All(IsTransientError))
                            throw new IncompleteResponseException(detail);

                        throw new InvalidOperationException($"Twitch {operation} failed: {detail}");
                    }

                    var result = root.Deserialize<T>(JsonOptions);
                    if (result == null || !hasExpectedData(result))
                        throw new IncompleteResponseException("Twitch returned incomplete data. The VOD or its chat may be unavailable, or Twitch may be temporarily failing.");
                    return result;
                }
                catch (Exception ex) when (IsRetryable(ex, cancellationToken))
                {
                    if (attempt >= maxAttempts)
                        throw new InvalidOperationException($"Twitch {operation} failed after {maxAttempts} attempts: {ex.Message}", ex);
                }

                await Task.Delay(500 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }

        private static bool IsTransientError(string message) =>
            message != null && (message.Contains("internal", StringComparison.OrdinalIgnoreCase)
                || message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || message.Contains("temporar", StringComparison.OrdinalIgnoreCase)
                || message.Contains("service unavailable", StringComparison.OrdinalIgnoreCase)
                || message.Contains("rate", StringComparison.OrdinalIgnoreCase) && message.Contains("limit", StringComparison.OrdinalIgnoreCase));

        private static bool IsRetryable(Exception exception, CancellationToken token) => exception switch
        {
            IncompleteResponseException => true,
            JsonException => true,
            OperationCanceledException => !token.IsCancellationRequested,
            HttpRequestException http => http.StatusCode == null || http.StatusCode == HttpStatusCode.RequestTimeout
                || http.StatusCode == HttpStatusCode.TooManyRequests || (int)http.StatusCode >= 500,
            _ => false
        };

        private sealed class IncompleteResponseException : Exception
        {
            public IncompleteResponseException(string message) : base(message) { }
        }
    }
}
