using System.Net;
using System.Text;
using MySuite.Core;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace MySuite.Google.Tests;

public sealed class PipelineTests : IDisposable
{
    private readonly FakeSignIn _google = new();
    private readonly ManualConnectivity _network = new();
    private readonly QuotaBucket _bucket;
    private readonly Recorder _recorder;
    private readonly HttpClient _api;

    public PipelineTests()
    {
        _google.AnswerNumberedTokens();
        _bucket = new(time: _google.Time);
        _recorder = new(_google.Time);
        _api = GoogleHttp.CreateClient(
            new(FakeSignIn.Account, _google.Store, _google.OAuth, _google.Time), _bucket, _network,
            request => request.Options.TryGetValue(Units, out var units) ? units : 1, _google.Time, _recorder);
    }

    private static readonly HttpRequestOptionsKey<int> Units = new("units");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_401_refreshes_the_token_once_and_tries_again()
    {
        Answer(Response.Create().WithStatusCode(401), Response.Create().WithStatusCode(200));

        using var response = await PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["Bearer access-1", "Bearer access-2"], _recorder.Requests.Select(r => r.Authorization));
        Assert.All(_recorder.Requests, r => Assert.Equal("hello", r.Body));
        Assert.Equal(2, _google.Calls("/token"));
    }

    [Fact]
    public async Task A_second_401_is_returned_instead_of_looping()
    {
        Answer(Response.Create().WithStatusCode(401));
        using var response = await PostAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(2, _recorder.Requests.Count);
    }

    [Fact]
    public async Task A_429_waits_as_long_as_Google_asks()
    {
        Answer(Response.Create().WithStatusCode(429).WithHeader("Retry-After", "7"), Response.Create().WithStatusCode(200));

        using var response = await PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _recorder.Requests.Count);
        Assert.Equal(7, (_recorder.Requests[1].At - _recorder.Requests[0].At).TotalSeconds, tolerance: 0.01);
    }

    [Fact]
    public async Task A_long_Retry_After_goes_back_to_the_caller()
    {
        Answer(Response.Create().WithStatusCode(429).WithHeader("Retry-After", "3600"));
        using var response = await PostAsync();
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Single(_recorder.Requests);
    }

    [Fact]
    public async Task Five_503s_give_up_with_growing_waits()
    {
        Answer(Response.Create().WithStatusCode(503));

        using var response = await PostAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(GoogleHttp.MaxTries, _recorder.Requests.Count);
        Assert.InRange(_google.Time.Elapsed.TotalSeconds, 3, 60);
    }

    [Theory]
    [InlineData("userRateLimitExceeded", 2)]
    [InlineData("insufficientPermissions", 1)]
    public async Task A_403_is_retried_only_when_it_means_too_many_requests(string reason, int tries)
    {
        Answer(
            Response.Create().WithStatusCode(403).WithBodyAsJson(new { error = new { errors = new[] { new { reason } } } }),
            Response.Create().WithStatusCode(200));
        using var response = await PostAsync();
        Assert.Equal(tries, _recorder.Requests.Count);
    }

    [Fact]
    public async Task Nothing_is_sent_while_offline()
    {
        _network.IsOnline = false;
        await Assert.ThrowsAsync<OfflineException>(PostAsync);
        Assert.Empty(_recorder.Requests);

        _network.IsOnline = true;
        Answer(Response.Create().WithStatusCode(200));
        using var response = await PostAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Losing_the_network_stops_the_retries()
    {
        Answer(Response.Create().WithStatusCode(503));
        _recorder.AfterEach = () => _network.IsOnline = false;
        await Assert.ThrowsAsync<OfflineException>(PostAsync);
        Assert.Single(_recorder.Requests);
    }

    [Fact]
    public async Task No_minute_ever_spends_more_than_4800_units()
    {
        Answer(Response.Create().WithStatusCode(200));
        var random = new Random(1);
        for (var i = 0; i < 300; i++)
        {
            // Mostly single calls, sometimes a 50-thread view (2,000 units), at uneven moments.
            using var response = await PostAsync(random.Next(8) == 0 ? 2000 : random.Next(2, 200));
            _google.Time.Advance(TimeSpan.FromMilliseconds(random.Next(0, 800)));
        }

        var busiest = _recorder.Requests.Max(first => _recorder.Requests
            .Where(r => r.At >= first.At && r.At < first.At + TimeSpan.FromMinutes(1)).Sum(r => r.Units));
        Assert.InRange(busiest, 4000, QuotaBucket.DefaultUnitsPerMinute);
    }

    [Fact]
    public async Task Requests_at_the_same_time_share_the_quota()
    {
        Answer(Response.Create().WithStatusCode(200));
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PostAsync(1600)));
        Assert.Equal(3, _recorder.Requests.Count(r => r.At < TimeSpan.FromMinutes(1)));
        Assert.Equal(6, _recorder.Requests.Count);
    }

    // Answers each request with the next response, repeating the last one.
    private void Answer(params IResponseBuilder[] responses)
    {
        for (var i = 0; i < responses.Length; i++)
        {
            var mapping = _google.Server.Given(Request.Create().WithPath("/api")).InScenario("api");
            if (i > 0) mapping = mapping.WhenStateIs($"{i}");
            if (i < responses.Length - 1) mapping = mapping.WillSetStateTo($"{i + 1}");
            mapping.RespondWith(responses[i]);
        }
    }

    private Task<HttpResponseMessage> PostAsync() => PostAsync(1);

    private Task<HttpResponseMessage> PostAsync(int units)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _google.Server.Url + "/api") { Content = new StringContent("hello", Encoding.UTF8) };
        request.Options.Set(Units, units);
        return _api.SendAsync(request, Ct);
    }

    public void Dispose()
    {
        _api.Dispose();
        _google.Dispose();
    }

    private sealed record Sent(TimeSpan At, int Units, string? Authorization, string Body);

    private sealed class Recorder(JumpingTime time) : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly List<Sent> _requests = [];

        public Action? AfterEach { get; set; }

        public IReadOnlyList<Sent> Requests { get { lock (_requests) return [.. _requests]; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Options.TryGetValue(PipelineTests.Units, out var units);
            var sent = new Sent(time.Elapsed, units, request.Headers.Authorization?.ToString(), await request.Content!.ReadAsStringAsync(ct));
            lock (_requests) _requests.Add(sent);
            var response = await base.SendAsync(request, ct);
            AfterEach?.Invoke();
            return response;
        }
    }
}
