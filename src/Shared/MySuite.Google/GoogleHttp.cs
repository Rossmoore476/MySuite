using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Http.Resilience;
using MySuite.Core;
using Polly;
using Polly.Retry;

namespace MySuite.Google;

/// <summary>
/// Builds the HTTP pipeline every Google API call goes through. From the outside in: stop when offline,
/// retry with backoff, add the access token, stay under the quota, time out a stuck attempt.
/// </summary>
public static class GoogleHttp
{
    public const int MaxTries = 5;

    /// <summary>A longer Retry-After than this isn't waited out here; the answer goes back to the caller.</summary>
    private static readonly TimeSpan LongestRetryAfter = TimeSpan.FromMinutes(1);

    /// <param name="quotaUnits">What a request costs in the API's quota units; 1 if not given.</param>
    /// <param name="network">The innermost handler. Tests replace it to watch requests.</param>
    public static HttpClient CreateClient(
        AccessTokens tokens, QuotaBucket bucket, IConnectivity connectivity,
        Func<HttpRequestMessage, int>? quotaUnits = null, TimeProvider? time = null, HttpMessageHandler? network = null)
    {
        HttpMessageHandler handler = network ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        };
        handler = new AttemptTimeoutHandler { InnerHandler = handler };
        handler = new QuotaHandler(bucket, quotaUnits ?? (_ => 1)) { InnerHandler = handler };
        handler = new AuthHandler(tokens) { InnerHandler = handler };
        handler = new ResilienceHandler(RetryPipeline(bucket, time ?? TimeProvider.System)) { InnerHandler = handler };
        handler = new OfflineHandler(connectivity) { InnerHandler = handler };
        // Attempts have their own timeout; the default one would also count time spent waiting for quota.
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>True for 429, and for the 403 that Gmail and Calendar use to say the same thing.</summary>
    public static async Task<bool> IsRateLimitedAsync(HttpResponseMessage response, CancellationToken ct = default)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests) return true;
        if (response.StatusCode != HttpStatusCode.Forbidden) return false;
        try
        {
            await response.Content.LoadIntoBufferAsync(ct);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return body.RootElement.GetProperty("error").GetProperty("errors").EnumerateArray()
                .Any(e => e.GetProperty("reason").GetString() is "rateLimitExceeded" or "userRateLimitExceeded");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    private static ResiliencePipeline<HttpResponseMessage> RetryPipeline(QuotaBucket bucket, TimeProvider time) =>
        new ResiliencePipelineBuilder<HttpResponseMessage> { TimeProvider = time }
            .AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = MaxTries - 1,
                BackoffType = DelayBackoffType.Exponential,
                Delay = TimeSpan.FromSeconds(1),
                UseJitter = true,
                ShouldHandle = ShouldRetryAsync,
                OnRetry = async args =>
                {
                    if (args.Outcome.Result is { } response && await IsRateLimitedAsync(response, args.Context.CancellationToken))
                        bucket.PauseFor(args.RetryDelay);
                },
            })
            .Build();

    private static async ValueTask<bool> ShouldRetryAsync(RetryPredicateArguments<HttpResponseMessage> args)
    {
        if (args.Outcome.Exception is { } exception) return exception is HttpRequestException and not OfflineException;
        var response = args.Outcome.Result!;
        if (response.Headers.RetryAfter?.Delta > LongestRetryAfter) return false;
        return response.StatusCode is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
            || await IsRateLimitedAsync(response, args.Context.CancellationToken);
    }

    private sealed class OfflineHandler(IConnectivity connectivity) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!connectivity.IsOnline) throw new OfflineException();
            // A retry sends the same content again, which only works if it's in memory.
            if (request.Content is not null) await request.Content.LoadIntoBufferAsync(ct);

            // Losing the network also ends a wait between retries.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            void OnChanged()
            {
                if (connectivity.IsOnline) return;
                try { stop.Cancel(); } catch (ObjectDisposedException) { }
            }
            connectivity.Changed += OnChanged;
            try
            {
                OnChanged();
                return await base.SendAsync(request, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new OfflineException();
            }
            finally
            {
                connectivity.Changed -= OnChanged;
            }
        }
    }

    private sealed class AuthHandler(AccessTokens tokens) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var token = await tokens.GetAsync(ct: ct);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await base.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.Unauthorized) return response;

            response.Dispose();
            token = await tokens.GetAsync(rejected: token, ct);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await base.SendAsync(request, ct);
        }
    }

    private sealed class QuotaHandler(QuotaBucket bucket, Func<HttpRequestMessage, int> units) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await bucket.TakeAsync(units(request), ct);
            return await base.SendAsync(request, ct);
        }
    }

    private sealed class AttemptTimeoutHandler : DelegatingHandler
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(100);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Limit);
            try
            {
                var response = await base.SendAsync(request, timeout.Token);
                await response.Content.LoadIntoBufferAsync(timeout.Token);
                return response;
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException("Google took too long to answer.", e);
            }
        }
    }
}
