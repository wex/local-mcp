using System.Net;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>Timeout, cancellation, the per-source rate limit, the concurrency cap and 429 handling.</summary>
public sealed class ApiClientLimitsTests
{
    private static CancellationToken Ct => ApiKit.Ct;

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(5, Ct);
        }

        Assert.True(condition(), "The condition did not become true in time.");
    }

    private static ScriptedHandler Hanging(ApiKit kit)
    {
        kit.Handler.Respond = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Http.Json("{}");
        };
        return kit.Handler;
    }

    [Fact]
    public async Task A_call_that_takes_too_long_times_out()
    {
        using var kit = new ApiKit();
        Hanging(kit);
        var call = kit.GetAsync(ApiKit.Rest(), "slow", ApiKit.Options(seconds: 5));
        await WaitUntil(() => kit.Handler.Seen.Count == 1);

        kit.Time.Advance(TimeSpan.FromSeconds(5));

        var e = await Expect.FailsAsync(() => call, ErrorCode.Timeout);
        Assert.Equal("The API 'shop' did not answer within 5 s.", e.Message);
    }

    [Fact]
    public async Task A_cancelled_call_is_cancelled()
    {
        using var kit = new ApiKit();
        Hanging(kit);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = kit.Client.SendAsync(ApiKit.Rest(), new ApiRequest("GET", "slow"), ApiKit.Options(), cts.Token);
        await WaitUntil(() => kit.Handler.Seen.Count == 1);

        await cts.CancelAsync();

        await Expect.FailsAsync(() => call, ErrorCode.Cancelled);
    }

    [Fact]
    public async Task The_rate_limit_spaces_requests_out()
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest(configure: s => s with { RequestsPerMinute = 60 });

        await kit.GetAsync(source, "a");
        var second = kit.GetAsync(source, "b");
        await Task.Delay(50, Ct);
        Assert.Single(kit.Handler.Seen);

        kit.Time.Advance(TimeSpan.FromSeconds(1));
        await second;
        Assert.Equal(2, kit.Handler.Seen.Count);
    }

    [Fact]
    public async Task The_rate_limit_is_shared_by_every_caller_of_a_source()
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest(configure: s => s with { RequestsPerMinute = 1 });
        var sameSourceElsewhere = source with { Description = "loaded again by another session" };

        await kit.GetAsync(source, "a");
        var e = await Expect.FailsAsync(() => kit.GetAsync(sameSourceElsewhere, "b"), ErrorCode.Timeout);

        Assert.Contains("at most 1 requests per minute", e.Message, StringComparison.Ordinal);
        Assert.Single(kit.Handler.Seen);

        // Another source has its own budget.
        await kit.GetAsync(ApiKit.Rest() with { Id = Guid.NewGuid(), RequestsPerMinute = 1 }, "c");
        Assert.Equal(2, kit.Handler.Seen.Count);

        // A minute later there is room again.
        kit.Time.Advance(TimeSpan.FromMinutes(1));
        await kit.GetAsync(source, "d");
        Assert.Equal(3, kit.Handler.Seen.Count);
    }

    [Fact]
    public async Task At_most_four_requests_per_source_run_at_once()
    {
        using var kit = new ApiKit();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var peak = 0;
        kit.Handler.Respond = async (_, token) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await gate.Task.WaitAsync(token);
            Interlocked.Decrement(ref running);
            return Http.Json("{}");
        };
        var source = ApiKit.Rest();

        var calls = Enumerable.Range(0, 6).Select(i => kit.GetAsync(source, $"x{i}")).ToList();
        await WaitUntil(() => kit.Handler.Seen.Count == 4);
        await Task.Delay(100, Ct);
        Assert.Equal(4, kit.Handler.Seen.Count);

        gate.SetResult();
        await Task.WhenAll(calls);
        Assert.Equal(6, kit.Handler.Seen.Count);
        Assert.Equal(ApiClient.MaxConcurrentPerSource, peak);
    }

    [Fact]
    public async Task A_call_waiting_for_a_slot_still_times_out()
    {
        using var kit = new ApiKit();
        Hanging(kit);
        var source = ApiKit.Rest();
        var busy = Enumerable.Range(0, 4).Select(i => kit.GetAsync(source, $"x{i}", ApiKit.Options(seconds: 600))).ToList();
        await WaitUntil(() => kit.Handler.Seen.Count == 4);

        var waiting = kit.GetAsync(source, "y", ApiKit.Options(seconds: 5));
        kit.Time.Advance(TimeSpan.FromSeconds(5));

        await Expect.FailsAsync(() => waiting, ErrorCode.Timeout);
        Assert.Equal(4, kit.Handler.Seen.Count);
        kit.Time.Advance(TimeSpan.FromSeconds(600));
        foreach (var call in busy)
        {
            await Expect.FailsAsync(() => call, ErrorCode.Timeout);
        }
    }

    [Fact]
    public async Task A_429_with_retry_after_is_waited_out_once()
    {
        var n = 0;
        using var kit = new ApiKit(_ =>
        {
            if (++n == 1)
            {
                var busy = Http.Status(HttpStatusCode.TooManyRequests);
                busy.Headers.TryAddWithoutValidation("Retry-After", "2");
                return busy;
            }

            return Http.Json("{\"ok\":true}");
        });

        var result = await kit.RunAsync(kit.GetAsync(ApiKit.Rest(), "x"), TimeSpan.FromMilliseconds(500));

        Assert.Equal(200, result.Status);
        Assert.Equal(2, kit.Handler.Seen.Count);
    }

    [Fact]
    public async Task A_429_with_an_http_date_is_waited_out_too()
    {
        var n = 0;
        using var kit = new ApiKit();
        kit.Handler.Respond = (_, _) =>
        {
            if (++n == 1)
            {
                var busy = Http.Status(HttpStatusCode.TooManyRequests);
                busy.Headers.TryAddWithoutValidation("Retry-After", kit.Time.GetUtcNow().AddSeconds(3).ToString("R"));
                return Task.FromResult(busy);
            }

            return Task.FromResult(Http.Json("{}"));
        };

        var result = await kit.RunAsync(kit.GetAsync(ApiKit.Rest(), "x"), TimeSpan.FromMilliseconds(500));
        Assert.Equal(200, result.Status);
    }

    [Theory]
    [InlineData("120")]
    [InlineData(null)]
    public async Task A_429_that_cannot_be_waited_out_is_returned(string? retryAfter)
    {
        using var kit = new ApiKit(_ =>
        {
            var busy = Http.Json("{\"error\":\"slow down\"}", HttpStatusCode.TooManyRequests);
            if (retryAfter is not null)
            {
                busy.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            }

            return busy;
        });

        var result = await kit.GetAsync(ApiKit.Rest(), "x", ApiKit.Options(seconds: 30));

        Assert.Equal(429, result.Status);
        Assert.Single(kit.Handler.Seen);
        if (retryAfter is not null)
        {
            Assert.Contains(result.Headers, h => h.Key == "Retry-After" && h.Value == "120");
        }
    }

    [Fact]
    public async Task A_second_429_is_returned()
    {
        using var kit = new ApiKit(_ =>
        {
            var busy = Http.Status(HttpStatusCode.TooManyRequests);
            busy.Headers.TryAddWithoutValidation("Retry-After", "1");
            return busy;
        });

        var result = await kit.RunAsync(kit.GetAsync(ApiKit.Rest(), "x"), TimeSpan.FromMilliseconds(500));
        Assert.Equal(429, result.Status);
        Assert.Equal(2, kit.Handler.Seen.Count);
    }

    [Fact]
    public async Task Limits_must_be_positive()
    {
        using var kit = new ApiKit();
        await Expect.FailsAsync(() => kit.GetAsync(ApiKit.Rest(), "x", new ApiCallOptions(new ApiLimits(0, TimeSpan.FromSeconds(1)))), ErrorCode.Usage);
        await Expect.FailsAsync(() => kit.GetAsync(ApiKit.Rest(), "x", new ApiCallOptions(new ApiLimits(10, TimeSpan.Zero))), ErrorCode.Usage);
    }

    [Fact]
    public void The_rate_limiter_refills_at_the_configured_rate()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var limiter = new ApiRateLimiter(time, 120);

        Assert.Equal(TimeSpan.Zero, limiter.TryReserve(120, TimeSpan.Zero, out _));
        Assert.Equal(TimeSpan.Zero, limiter.TryReserve(120, TimeSpan.Zero, out _));
        Assert.Null(limiter.TryReserve(120, TimeSpan.FromMilliseconds(100), out var wait));
        Assert.Equal(TimeSpan.FromMilliseconds(500), wait);
        Assert.Equal(TimeSpan.FromMilliseconds(500), limiter.TryReserve(120, TimeSpan.FromSeconds(1), out _));
        Assert.Equal(TimeSpan.FromSeconds(1), limiter.TryReserve(120, TimeSpan.FromSeconds(1), out _));

        limiter.Refund();
        limiter.Refund();
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.Zero, limiter.TryReserve(120, TimeSpan.Zero, out _));
        Assert.Equal(TimeSpan.Zero, limiter.TryReserve(120, TimeSpan.Zero, out _));
        Assert.Null(limiter.TryReserve(120, TimeSpan.Zero, out _));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
