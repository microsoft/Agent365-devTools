// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using Azure.Core;
using FluentAssertions;
using Microsoft.Agents.A365.DevTools.Cli.Commands.SetupSubcommands;
using Microsoft.Agents.A365.DevTools.Cli.Exceptions;
using Microsoft.Agents.A365.DevTools.Cli.Services;
using Microsoft.Agents.A365.DevTools.Cli.Services.Helpers;
using Microsoft.Agents.A365.DevTools.Cli.Services.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Kiota.Http.HttpClientLibrary.Middleware;
using NSubstitute;
using Xunit;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.Services.Internal;

/// <summary>
/// Unit tests for <see cref="ClientHttpRateLimiter"/> and <see cref="RateLimitingHttpHandler"/>
/// covering client-side rate limiting, write serialization, Retry-After handling, and disposal.
/// </summary>
public class RateLimitingHttpHandlerTests
{
    private sealed class MutableTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class TrackingDisposableContent(string body) : StringContent(body, Encoding.UTF8, "application/json")
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class NonSeekableMemoryStream(byte[] buffer) : MemoryStream(buffer, writable: false)
    {
        public override bool CanSeek => false;
    }

    private sealed class StallingStreamContent : HttpContent
    {
        public bool IsDisposed { get; private set; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.Delay(TimeSpan.FromSeconds(30));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task SendAsync_On429WithDeltaSecondsRetryAfter_HonorsDelayAndRetries()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempt = 0;
        using var throttledContent = new TrackingDisposableContent("""{"error":"throttled"}""");
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = throttledContent };
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json")
            });
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            timeProvider: clock,
            delayAsync: FakeDelay,
            jitterProvider: () => 0.0);
        using var client = new HttpClient(handler, disposeHandler: false);

        using var response = await client.GetAsync("https://graph.microsoft.com/v1.0/applications");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "a 429 response must be retried after honoring Retry-After until a non-throttle status is returned");
        attempt.Should().Be(2,
            because: "the initial 429 must trigger exactly one retry when the second attempt succeeds");
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(5),
            because: "Retry-After delta-seconds header (5s) must dictate the retry wait duration");
        throttledContent.IsDisposed.Should().BeTrue(
            because: "superseded 429 HttpResponseMessage instances must be disposed before retrying to avoid socket leaks");
    }

    [Fact]
    public async Task SendAsync_On503WithHttpDateRetryAfter_HonorsDateDeltaAndRetries()
    {
        var now = new DateTimeOffset(2026, 10, 21, 7, 27, 48, TimeSpan.Zero);
        var retryAt = new DateTimeOffset(2026, 10, 21, 7, 28, 0, TimeSpan.Zero); // 12 seconds later
        var clock = new MutableTimeProvider(now);
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempt = 0;
        using var unavailableContent = new TrackingDisposableContent("unavailable");
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = unavailableContent };
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(retryAt);
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            timeProvider: clock,
            delayAsync: FakeDelay,
            jitterProvider: () => 0.0);
        using var client = new HttpClient(handler, disposeHandler: false);

        using var response = await client.GetAsync("https://graph.microsoft.com/v1.0/servicePrincipals");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "HTTP 503 with an HTTP-date Retry-After header must be retried");
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(12),
            because: "HTTP-date Retry-After must compute wait duration relative to current UTC time");
        unavailableContent.IsDisposed.Should().BeTrue(
            because: "superseded 503 HttpResponseMessage instances must be disposed before retrying");
    }

    [Theory]
    [InlineData("999999")]
    [InlineData("Tue, 21 Oct 2036 07:28:00 GMT")]
    public async Task SendAsync_WithRetryAfterExceedingMaxBound_ReturnsThrottleResponseWithoutRetryingEarly(string retryAfterValue)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var logger = Substitute.For<ILogger>();
        var maxBound = TimeSpan.FromSeconds(30);
        var attempt = 0;

        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempt++;
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            resp.Headers.TryAddWithoutValidation("Retry-After", retryAfterValue);
            return Task.FromResult(resp);
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MaxServerCooldown = maxBound },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetryAfterDelay = maxBound },
            timeProvider: clock,
            delayAsync: FakeDelay,
            logger: logger);
        using var client = new HttpClient(handler, disposeHandler: false);

        using var response = await client.GetAsync("https://graph.microsoft.com/v1.0/me");

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            because: "when server Retry-After exceeds MaxRetryAfterDelay the client must return the throttle response instead of retrying early and violating server backoff guidance");
        attempt.Should().Be(1,
            because: "the handler must never retry earlier than the server's requested Retry-After window");
        recordedDelays.Should().BeEmpty(
            because: "returning immediately on an excessive Retry-After prevents hanging indefinitely");
        logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("without retrying early", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("-999999999999999999999")]
    [InlineData("-1e308")]
    public async Task SendAsync_WithNegativeOrExtremeNegativeRetryAfter_DoesNotOverflowAndFallsBackToBackoff(string rawHeader)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempt = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.TryAddWithoutValidation("Retry-After", rawHeader);
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 2,
                BaseBackoffDelay = TimeSpan.FromSeconds(1),
                MaxJitter = TimeSpan.Zero
            },
            timeProvider: clock,
            delayAsync: FakeDelay,
            jitterProvider: () => 0.0);
        using var client = new HttpClient(handler, disposeHandler: false);

        using var response = await client.GetAsync("https://graph.microsoft.com/v1.0/me");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "negative numeric Retry-After headers must be treated as malformed without throwing OverflowException");
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(1),
            because: "malformed negative Retry-After values must fall back to bounded exponential backoff");
    }

    [Fact]
    public async Task SendAsync_WhenProcessingThrowsAfterReceivingResponse_DisposesResponseBeforePropagating()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        using var throttledContent = new TrackingDisposableContent("throttled");
        var throwingLogger = Substitute.For<ILogger>();
        throwingLogger
            .When(l => l.Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(_ => throw new InvalidOperationException("logger boom"));

        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = throttledContent };
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(500));
            return Task.FromResult(resp);
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: (_, _) => Task.CompletedTask);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetryAfterDelay = TimeSpan.FromSeconds(30) },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask,
            logger: throwingLogger);
        using var client = new HttpClient(handler, disposeHandler: false);

        var act = () => client.GetAsync("https://graph.microsoft.com/v1.0/me");

        await act.Should().ThrowAsync<InvalidOperationException>();
        throttledContent.IsDisposed.Should().BeTrue(
            because: "any exception thrown before returning the response to the caller must dispose the HttpResponseMessage");
    }

    [Fact]
    public async Task SendAsync_LongRetryAfterWaitExceedingPerAttemptTimeout_SucceedsWithoutSpuriousTimeout()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempt = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                PerAttemptTimeout = TimeSpan.FromSeconds(2),
                MaxRetryAfterDelay = TimeSpan.FromSeconds(30)
            },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        using var response = await client.GetAsync("https://graph.microsoft.com/v1.0/applications");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "Retry-After waits longer than PerAttemptTimeout must not exhaust HttpClient.Timeout or trigger spurious cancellation");
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task SendAsync_StalledAttemptExceedingPerAttemptTimeout_ThrowsTaskCanceledWithTimeoutException()
    {
        using var inner = new DelegateHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var limiter = new ClientHttpRateLimiter();
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 0,
                PerAttemptTimeout = TimeSpan.FromMilliseconds(50)
            });
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var act = () => client.GetAsync("https://graph.microsoft.com/v1.0/applications");

        var ex = (await act.Should().ThrowAsync<TaskCanceledException>(
            because: "each individual HTTP attempt must still be bounded by PerAttemptTimeout when HttpClient.Timeout is infinite")).Which;
        ex.InnerException.Should().BeOfType<TimeoutException>(
            because: "per-attempt timeouts must surface TimeoutException like HttpClient so callers distinguish timeouts from Ctrl+C");
    }

    [Fact]
    public async Task SendAsync_HeadersImmediateButBodyStalls_TimesOutWithinPerAttemptTimeoutAndDisposesResponse()
    {
        using var stallingContent = new StallingStreamContent();
        using var inner = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = stallingContent }));

        using var limiter = new ClientHttpRateLimiter();
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 0,
                PerAttemptTimeout = TimeSpan.FromMilliseconds(80)
            });
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var act = () => client.GetAsync("https://mcp.contoso.com/sse");

        var ex = (await act.Should().ThrowAsync<TaskCanceledException>(
            because: "per-attempt timeout must remain active through response-body buffering so stalled SSE streams cannot hang forever")).Which;
        ex.InnerException.Should().BeOfType<TimeoutException>();
        stallingContent.IsDisposed.Should().BeTrue(
            because: "responses aborted during body buffering must be disposed before throwing");
    }

    [Fact]
    public async Task SendAsync_ResponseBodyExceedingMaxResponseContentBufferSize_ThrowsAndDisposesResponse()
    {
        using var largeContent = new TrackingDisposableContent(new string('x', 4096));
        using var inner = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = largeContent }));

        using var limiter = new ClientHttpRateLimiter();
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 0,
                PerAttemptTimeout = TimeSpan.FromSeconds(5),
                MaxResponseContentBufferSize = 1024
            });
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var act = () => client.GetAsync("https://mcp.contoso.com/tools");

        await act.Should().ThrowAsync<HttpRequestException>(
            because: "buffering inside RateLimitingHttpHandler must preserve configured MaxResponseContentBufferSize ceilings such as SchemaDiscoveryService's 10 MB limit");
        largeContent.IsDisposed.Should().BeTrue(
            because: "oversized responses must be disposed when buffer-size enforcement rejects them");
    }

    [Fact]
    public async Task SendAsync_WhenRetryAfterExceedsMaxRetryAfterDelay_FailsFastDuringLongCooldownThenLogsAndWaitsWhenWithinBound()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var client2Delays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            client2Delays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var client2Logger = Substitute.For<ILogger>();

        using var sharedLimiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MaxServerCooldown = TimeSpan.FromMinutes(15) },
            timeProvider: clock,
            delayAsync: FakeDelay);

        using var inner1 = new DelegateHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return Task.FromResult(resp);
        });
        using var inner2 = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        using var handler1 = new RateLimitingHttpHandler(
            inner1, sharedLimiter, ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetryAfterDelay = TimeSpan.FromSeconds(30) },
            timeProvider: clock, delayAsync: FakeDelay);
        using var handler2 = new RateLimitingHttpHandler(
            inner2, sharedLimiter, ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetryAfterDelay = TimeSpan.FromSeconds(30) },
            timeProvider: clock, delayAsync: FakeDelay, logger: client2Logger);

        using var client1 = new HttpClient(handler1, disposeHandler: false);
        using var client2 = new HttpClient(handler2, disposeHandler: false);

        using var resp1 = await client1.GetAsync("https://graph.microsoft.com/v1.0/applications");
        resp1.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            because: "Retry-After (120s) exceeds MaxRetryAfterDelay (30s) so client1 must return immediately without retrying early");
        client2Delays.Should().BeEmpty();

        // At t=0 (120s remaining > 30s MaxRetryAfterDelay), client2 must fail fast instead of silently hanging for 2 minutes.
        var failFastAct = () => client2.GetAsync("https://graph.microsoft.com/v1.0/servicePrincipals");
        var ex = (await failFastAct.Should().ThrowAsync<RateLimitExceededException>(
            because: "remaining host cooldown (120s) exceeding MaxRetryAfterDelay (30s) must fail fast with an actionable error instead of hanging silently")).Which;
        ex.Host.Should().Be("graph.microsoft.com",
            because: "the fail-fast exception must identify the rate-limited host");
        ex.RetryAfter.Should().Be(TimeSpan.FromSeconds(120),
            because: "the full 120s server Retry-After cooldown must be preserved rather than clamped to 30s");
        ex.IssueDescription.Should().Contain("graph.microsoft.com").And.Contain("120s",
            because: "the user-facing message must name the host and remaining cooldown seconds");
        client2Delays.Should().BeEmpty(
            because: "failing fast must not sleep before throwing");

        // Advance clock to t=100s (20s remaining <= 30s MaxRetryAfterDelay): client2 must log the wait, sleep 20s, and succeed at t=120s.
        clock.Advance(TimeSpan.FromSeconds(100));
        using var resp2 = await client2.GetAsync("https://graph.microsoft.com/v1.0/servicePrincipals");
        resp2.StatusCode.Should().Be(HttpStatusCode.OK);
        client2Delays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(20),
            because: "once remaining cooldown drops within MaxRetryAfterDelay, subsequent requests must wait the exact remaining window");
        client2Logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o =>
                o.ToString()!.Contains("graph.microsoft.com", StringComparison.OrdinalIgnoreCase)
                && o.ToString()!.Contains("20.0s", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task ClientHttpRateLimiter_ShortCooldownWithinBound_LogsHostAndWaitDurationBeforeSleeping()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var delays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            delays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var logger = Substitute.For<ILogger>();
        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MaxCooldownWait = TimeSpan.FromSeconds(60) },
            timeProvider: clock,
            delayAsync: FakeDelay,
            logger: logger);

        limiter.RecordServerCooldown("api.contoso.com", TimeSpan.FromSeconds(12));

        using var lease = await limiter.AcquireAsync("api.contoso.com", isWriteRequest: false);

        delays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(12),
            because: "a server cooldown within MaxCooldownWait must pause for the remaining cooldown duration");
        logger.Received().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Is<object>(o =>
                o.ToString()!.Contains("api.contoso.com", StringComparison.OrdinalIgnoreCase)
                && o.ToString()!.Contains("12.0s", StringComparison.OrdinalIgnoreCase)),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task SendAsync_When429BodyStalls_StillRecordsRetryAfterCooldownFromHeaders()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var secondDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            secondDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        using var stallingContent = new StallingStreamContent();
        using var inner1 = new DelegateHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = stallingContent };
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(resp);
        });
        using var inner2 = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        using var sharedLimiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler1 = new RateLimitingHttpHandler(
            inner1, sharedLimiter, ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 0,
                PerAttemptTimeout = TimeSpan.FromMilliseconds(80),
                MaxRetryAfterDelay = TimeSpan.FromSeconds(60)
            },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var handler2 = new RateLimitingHttpHandler(
            inner2, sharedLimiter, ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 0,
                MaxRetryAfterDelay = TimeSpan.FromSeconds(60)
            },
            timeProvider: clock,
            delayAsync: FakeDelay);

        using var client1 = new HttpClient(handler1, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var client2 = new HttpClient(handler2, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        var firstAct = () => client1.GetAsync("https://graph.microsoft.com/v1.0/applications");
        var timeoutEx = (await firstAct.Should().ThrowAsync<TaskCanceledException>(
            because: "the stalling 429 response body must still time out within PerAttemptTimeout")).Which;
        timeoutEx.InnerException.Should().BeOfType<TimeoutException>();
        stallingContent.IsDisposed.Should().BeTrue(
            because: "timed-out 429 responses must still be disposed");

        using var resp2 = await client2.GetAsync("https://graph.microsoft.com/v1.0/me");
        resp2.StatusCode.Should().Be(HttpStatusCode.OK);
        secondDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(30),
            because: "Retry-After headers on 429/503 responses must be recorded before body buffering so a stalled body cannot drop the host cooldown");
    }

    [Fact]
    public async Task SendAsync_StalledRequestBodyStream_TimesOutWithinPerAttemptTimeout()
    {
        var innerCalled = false;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            innerCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var limiter = new ClientHttpRateLimiter();
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 2,
                PerAttemptTimeout = TimeSpan.FromMilliseconds(80)
            });
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        using var stallingBody = new StallingStreamContent();
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://graph.microsoft.com/v1.0/applications")
        {
            Content = stallingBody
        };

        var act = () => client.SendAsync(request);
        var ex = (await act.Should().ThrowAsync<TaskCanceledException>(
            because: "initial request-body buffering must be bounded by PerAttemptTimeout when HttpClient.Timeout is infinite")).Which;
        ex.InnerException.Should().BeOfType<TimeoutException>(
            because: "request-body buffering timeouts must surface TimeoutException rather than hanging indefinitely");
        innerCalled.Should().BeFalse(
            because: "a request whose body stalls during buffering must abort before dispatching downstream");
    }

    [Fact]
    public async Task SendAsync_WithInfinitePerAttemptTimeout_StillEnforcesMaxResponseContentBufferSize()
    {
        using var largeContent = new TrackingDisposableContent(new string('x', 4096));
        using var inner = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = largeContent }));

        using var limiter = new ClientHttpRateLimiter();
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 0,
                PerAttemptTimeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = 1024
            });
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://mcp.contoso.com/tools");
        var act = () => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        await act.Should().ThrowAsync<HttpRequestException>(
            because: "disabling PerAttemptTimeout with InfiniteTimeSpan must still enforce MaxResponseContentBufferSize even under ResponseHeadersRead");
        largeContent.IsDisposed.Should().BeTrue(
            because: "oversized responses rejected under infinite timeout must be disposed before throwing");
    }

    [Fact]
    public async Task InteractiveGraphAuthService_SwitchingTenants_RetainsBothClientsUsableUntilServiceDispose()
    {
        var tokenCalls = 0;
        var credential = Substitute.For<TokenCredential>();
        credential.GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref tokenCalls);
                return new ValueTask<AccessToken>(new AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1)));
            });

        const string tenantA = "22222222-2222-2222-2222-222222222222";
        const string tenantB = "33333333-3333-3333-3333-333333333333";

        var httpClientField = typeof(Microsoft.Kiota.Http.HttpClientLibrary.HttpClientRequestAdapter)
            .GetField("client", BindingFlags.Instance | BindingFlags.NonPublic);
        httpClientField.Should().NotBeNull();

        HttpClient underlyingA;
        HttpClient underlyingB;
        using (var authService = new InteractiveGraphAuthService(
            NullLogger.Instance,
            "11111111-1111-1111-1111-111111111111",
            credentialFactory: (_, _) => credential,
            loginHintResolver: () => Task.FromResult<string?>(null)))
        {
            var clientA = await authService.GetAuthenticatedGraphClientAsync(tenantA);
            var clientB = await authService.GetAuthenticatedGraphClientAsync(tenantB);

            clientA.Should().NotBeSameAs(clientB);
            tokenCalls.Should().Be(2);

            underlyingA = (HttpClient)httpClientField!.GetValue(clientA.RequestAdapter)!;
            underlyingB = (HttpClient)httpClientField.GetValue(clientB.RequestAdapter)!;

            // Accessing Timeout after requesting tenant B verifies tenant A's HttpClient was NOT disposed.
            underlyingA.Timeout.Should().Be(Timeout.InfiniteTimeSpan,
                because: "switching to tenant B must never dispose tenant A's GraphServiceClient while another caller may still hold it");
            underlyingB.Timeout.Should().Be(Timeout.InfiniteTimeSpan);

            // Re-requesting tenant A reuses the retained cached client without re-authenticating.
            var clientA2 = await authService.GetAuthenticatedGraphClientAsync(tenantA);
            clientA2.Should().BeSameAs(clientA,
                because: "per-tenant cached GraphServiceClients must remain cached until InteractiveGraphAuthService is disposed");
            tokenCalls.Should().Be(2);
        }

        // Disposing InteractiveGraphAuthService must dispose both retained per-tenant HttpClients.
        var sendA = () => underlyingA.GetAsync("https://graph.microsoft.com/v1.0/me");
        var sendB = () => underlyingB.GetAsync("https://graph.microsoft.com/v1.0/me");
        await sendA.Should().ThrowAsync<ObjectDisposedException>(
            because: "disposing InteractiveGraphAuthService must dispose tenant A's owned HttpClient");
        await sendB.Should().ThrowAsync<ObjectDisposedException>(
            because: "disposing InteractiveGraphAuthService must dispose tenant B's owned HttpClient");
    }

    [Fact]
    public async Task InteractiveGraphAuthService_ConcurrentSameTenantCalls_SerializesInitWithoutDisposingActiveClient()
    {
        var tokenCalls = 0;
        var credential = Substitute.For<TokenCredential>();
        credential.GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<AccessToken>(Task.Run(async () =>
            {
                Interlocked.Increment(ref tokenCalls);
                await Task.Delay(30);
                return new AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1));
            })));

        using var authService = new InteractiveGraphAuthService(
            NullLogger.Instance,
            "11111111-1111-1111-1111-111111111111",
            credentialFactory: (_, _) => credential,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var clients = await Task.WhenAll(
            Enumerable.Range(0, 5)
                .Select(_ => authService.GetAuthenticatedGraphClientAsync("22222222-2222-2222-2222-222222222222")));

        tokenCalls.Should().Be(1,
            because: "concurrent cache-miss calls for the same tenant must be serialized so only one GraphServiceClient is initialized");
        clients.Distinct().Should().HaveCount(1,
            because: "all concurrent callers for the same tenant must share the initialized GraphServiceClient");

        var httpClientField = typeof(Microsoft.Kiota.Http.HttpClientLibrary.HttpClientRequestAdapter)
            .GetField("client", BindingFlags.Instance | BindingFlags.NonPublic);
        var underlyingClient = (HttpClient)httpClientField!.GetValue(clients[0].RequestAdapter)!;
        // Touching Timeout proves the shared HttpClient was not prematurely disposed by a racing caller.
        underlyingClient.Timeout.Should().Be(Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public async Task ClientHttpRateLimiter_UnderSustainedLoad_NeverBypassesTokenBucketAfter32Iterations()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions
            {
                TokenBucketCapacity = 1,
                TokensPerSecond = 2.0, // 500ms per token
                MinWriteInterval = TimeSpan.Zero
            },
            timeProvider: clock,
            delayAsync: FakeDelay);

        for (int i = 0; i < 40; i++)
        {
            using var lease = await limiter.AcquireAsync("graph.microsoft.com", isWriteRequest: false);
        }

        recordedDelays.Should().HaveCount(39,
            because: "every request beyond the 1-token burst must wait for token refill with no iteration-cap bypass");
        recordedDelays.Should().AllSatisfy(d => d.Should().Be(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task RateLimitingHttpHandler_PublishesRetryAfterCooldownBeforeReleasingWriteLease()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondObservedDelays = new ConcurrentQueue<TimeSpan>();
        var sendTimestamps = new ConcurrentQueue<(string Path, DateTimeOffset At)>();

        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            secondObservedDelays.Enqueue(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        using var inner = new DelegateHttpMessageHandler(async (req, _) =>
        {
            sendTimestamps.Enqueue((req.RequestUri!.AbsolutePath, clock.GetUtcNow()));
            if (req.RequestUri.AbsolutePath.EndsWith("/write1", StringComparison.Ordinal))
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task;
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(6));
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions
            {
                SerializeWriteRequests = true,
                TokenBucketCapacity = 10,
                MinWriteInterval = TimeSpan.Zero
            },
            timeProvider: clock,
            delayAsync: FakeDelay);

        // MaxRetries = 0 on write1 so it finishes immediately after recording cooldown while holding the write lease.
        using var handler1 = new RateLimitingHttpHandler(
            inner, limiter, ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetries = 0 },
            timeProvider: clock, delayAsync: FakeDelay);
        using var handler2 = new RateLimitingHttpHandler(
            inner, limiter, ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetries = 0 },
            timeProvider: clock, delayAsync: FakeDelay);
        using var client1 = new HttpClient(handler1, disposeHandler: false);
        using var client2 = new HttpClient(handler2, disposeHandler: false);

        using var body1 = new StringContent("{}", Encoding.UTF8, "application/json");
        using var body2 = new StringContent("{}", Encoding.UTF8, "application/json");

        var write1Task = client1.PostAsync("https://graph.microsoft.com/v1.0/write1", body1);
        await firstEntered.Task;

        // Queue write2 behind write1 on the serialized write gate before write1 returns 429.
        var write2Task = client2.PostAsync("https://graph.microsoft.com/v1.0/write2", body2);
        await Task.Delay(25);

        releaseFirst.SetResult();
        using var r1 = await write1Task;
        using var r2 = await write2Task;

        r1.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        r2.StatusCode.Should().Be(HttpStatusCode.OK);
        secondObservedDelays.Should().Contain(TimeSpan.FromSeconds(6),
            because: "server Retry-After cooldown must be published before releasing the write lease so queued writers wait immediately");
        var timestamps = sendTimestamps.ToArray();
        var t1 = timestamps.Single(t => t.Path.EndsWith("/write1", StringComparison.Ordinal)).At;
        var t2 = timestamps.Single(t => t.Path.EndsWith("/write2", StringComparison.Ordinal)).At;
        (t2 - t1).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(6),
            because: "the queued write must not be dispatched before the server Retry-After window elapses");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":"temporarily_unavailable"}""")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Service Unavailable")]
    [InlineData(HttpStatusCode.InternalServerError, "Server Error")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_scope"}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_client","error_description":"AADSTS700025: Client is public so neither 'client_assertion' nor 'client_secret' should be presented."}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_client"}""")]
    public async Task ValidateClientSecretAsync_OnThrottlingOrNonCredentialError_ReturnsInconclusive(
        HttpStatusCode statusCode,
        string responseBody)
    {
        using var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            }));
        var graphService = new GraphApiService();

        var result = await BlueprintSubcommand.ValidateClientSecretAsync(
            "11111111-1111-1111-1111-111111111111",
            "existing-valid-secret",
            isProtected: false,
            "22222222-2222-2222-2222-222222222222",
            graphService,
            NullLogger.Instance,
            handler: handler);

        result.Should().Be(BlueprintSubcommand.ClientSecretValidationResult.Inconclusive,
            because: "throttling, server errors, generic invalid_client, and public-client configuration errors like AADSTS700025 must never trigger unnecessary secret rotation");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided."}""")]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"AADSTS7000222: The provided client secret keys are expired."}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_client","error_codes":[7000215]}""")]
    public async Task ValidateClientSecretAsync_OnDefinitiveEntraInvalidClient_ReturnsInvalid(
        HttpStatusCode statusCode,
        string responseBody)
    {
        using var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            }));
        var graphService = new GraphApiService();

        var result = await BlueprintSubcommand.ValidateClientSecretAsync(
            "11111111-1111-1111-1111-111111111111",
            "expired-secret",
            isProtected: false,
            "22222222-2222-2222-2222-222222222222",
            graphService,
            NullLogger.Instance,
            handler: handler);

        result.Should().Be(BlueprintSubcommand.ClientSecretValidationResult.Invalid,
            because: "only explicit Entra invalid/expired secret codes (AADSTS7000215 / AADSTS7000222) definitively indicate the secret must be replaced");
    }

    [Fact]
    public async Task GraphApiService_RegisterAgentInstanceAsyncV2_DoesNotOuterRetry503_StillRetries502And504()
    {
        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("fake-token"));
        var tokenProvider = Substitute.For<IMicrosoftGraphTokenProvider>();
        tokenProvider.GetMgGraphAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<IEnumerable<string>>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult<string?>("fake-token"));
        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);

        var attempts503 = 0;
        using var handler503 = new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"user-1"}""", Encoding.UTF8, "application/json")
                });
            }

            attempts503++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"error":"unavailable"}""", Encoding.UTF8, "application/json")
            });
        });

        var graph503 = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler: handler503,
            tokenProvider: tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 3, baseDelaySeconds: 0));

        await graph503.RegisterAgentInstanceAsyncV2(
            "11111111-1111-1111-1111-111111111111",
            "MyAgent",
            description: "Test agent",
            blueprintId: "22222222-2222-2222-2222-222222222222",
            agentIdentityId: null,
            clientAppId: null);

        attempts503.Should().Be(1,
            because: "HTTP 503 retries are owned solely by RateLimitingHttpHandler and must not be multiplied by RegisterAgentInstanceAsyncV2's outer RetryHelper");

        var attempts502 = 0;
        using var handler502 = new DelegateHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"user-1"}""", Encoding.UTF8, "application/json")
                });
            }

            attempts502++;
            return Task.FromResult(attempts502 == 1
                ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{"id":"reg-1"}""", Encoding.UTF8, "application/json")
                });
        });

        var graph502 = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler: handler502,
            tokenProvider: tokenProvider,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 3, baseDelaySeconds: 0));

        var (regId, _) = await graph502.RegisterAgentInstanceAsyncV2(
            "11111111-1111-1111-1111-111111111111",
            "MyAgent",
            description: "Test agent",
            blueprintId: "22222222-2222-2222-2222-222222222222",
            agentIdentityId: null,
            clientAppId: null);

        attempts502.Should().Be(2,
            because: "transient 502/504 gateway errors must still be retried by RegisterAgentInstanceAsyncV2");
        regId.Should().Be("reg-1");
    }

    [Fact]
    public async Task InteractiveGraphAuthService_RemovesKiotaRetryHandler_SetsInfiniteTimeout_AndDisposesHttpClient()
    {
        var credential = Substitute.For<TokenCredential>();
        credential.GetTokenAsync(Arg.Any<TokenRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<AccessToken>(new AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1))));

        using var authService = new InteractiveGraphAuthService(
            NullLogger.Instance,
            "11111111-1111-1111-1111-111111111111",
            credentialFactory: (_, _) => credential,
            loginHintResolver: () => Task.FromResult<string?>(null));

        var graphClient = await authService.GetAuthenticatedGraphClientAsync("22222222-2222-2222-2222-222222222222");

        // Inspect underlying HttpClient on BaseGraphRequestAdapter -> HttpClientRequestAdapter.
        var httpClientField = typeof(Microsoft.Kiota.Http.HttpClientLibrary.HttpClientRequestAdapter)
            .GetField("client", BindingFlags.Instance | BindingFlags.NonPublic);
        httpClientField.Should().NotBeNull();
        var underlyingClient = (HttpClient)httpClientField!.GetValue(graphClient.RequestAdapter)!;

        underlyingClient.Timeout.Should().Be(Timeout.InfiniteTimeSpan,
            because: "GraphServiceClient's HttpClient must use InfiniteTimeSpan so RateLimitingHttpHandler owns per-attempt timeouts without aborting Retry-After sleeps");

        var invokerHandlerField = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        var current = (HttpMessageHandler?)invokerHandlerField!.GetValue(underlyingClient);
        var pipelineTypes = new List<Type>();
        while (current is not null)
        {
            pipelineTypes.Add(current.GetType());
            current = current is DelegatingHandler dh ? dh.InnerHandler : null;
        }

        pipelineTypes.Should().NotContain(typeof(RetryHandler),
            because: "Kiota's RetryHandler must be removed so RateLimitingHttpHandler is the single owner of bounded 429/503 retries");
        pipelineTypes.Should().Contain(typeof(RateLimitingHttpHandler),
            because: "GraphServiceClient requests must pass through the shared CLI rate-limiting handler");

        // Disposing GraphServiceClient must dispose the owned HttpClient.
        graphClient.Dispose();
        var sendAfterDispose = () => underlyingClient.GetAsync("https://graph.microsoft.com/v1.0/me");
        await sendAfterDispose.Should().ThrowAsync<ObjectDisposedException>(
            because: "disposing GraphServiceClient must dispose the HttpClient created for it");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("Wed, 21 Oct 2020 07:28:00 GMT")]
    public async Task SendAsync_WithZeroOrPastRetryAfter_AppliesMinimumBackoffFloorAndRetries(string retryAfterValue)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempt = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.TryAddWithoutValidation("Retry-After", retryAfterValue);
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var client = new HttpClient(handler, disposeHandler: false);

        using var response = await client.GetAsync("https://graph.microsoft.com/v1.0/me");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        attempt.Should().Be(2);
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromMilliseconds(250),
            because: "zero or past Retry-After headers must apply the minimum backoff floor (default 250ms) so retries never tight-spin at 0ms");
    }

    [Fact]
    public async Task SendAsync_IdempotentPut503WithoutRetryAfter_RetriesWithBackoff()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempts = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempts++;
            return Task.FromResult(attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MinWriteInterval = TimeSpan.Zero },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 2,
                BaseBackoffDelay = TimeSpan.FromSeconds(1),
                MaxJitter = TimeSpan.Zero
            },
            timeProvider: clock,
            delayAsync: FakeDelay,
            jitterProvider: () => 0.0);
        using var client = new HttpClient(handler, disposeHandler: false);
        using var body = new StringContent("""{"name":"test"}""", Encoding.UTF8, "application/json");

        using var response = await client.PutAsync("https://graph.microsoft.com/v1.0/applications/1", body);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "idempotent PUT requests receiving 503 without Retry-After remain safe to retry with exponential backoff");
        attempts.Should().Be(2);
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task SendAsync_NonIdempotent503WithoutRetryAfter_DoesNotRetry(string httpMethod)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var attempts = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MinWriteInterval = TimeSpan.Zero },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);
        using var handler = new RateLimitingHttpHandler(
            inner, limiter, ownsLimiter: false,
            timeProvider: clock, delayAsync: (_, _) => Task.CompletedTask);
        using var client = new HttpClient(handler, disposeHandler: false);
        using var content = new StringContent("""{"name":"test"}""", Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(new HttpMethod(httpMethod), "https://graph.microsoft.com/v1.0/applications")
        {
            Content = content
        };

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        attempts.Should().Be(1,
            because: "a 503 without Retry-After on POST/PATCH/DELETE may occur after the write was applied and must not be retried blindly");
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task SendAsync_NonIdempotent503WithRetryAfter_RetriesAfterHonoringDelay(string httpMethod)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempts = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MinWriteInterval = TimeSpan.Zero },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner, limiter, ownsLimiter: false,
            timeProvider: clock, delayAsync: FakeDelay);
        using var client = new HttpClient(handler, disposeHandler: false);
        using var content = new StringContent("""{"name":"test"}""", Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(new HttpMethod(httpMethod), "https://graph.microsoft.com/v1.0/applications")
        {
            Content = content
        };

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        attempts.Should().Be(2,
            because: "non-idempotent requests receiving 503 with an explicit Retry-After header may safely retry after the server backoff");
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(4));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task SendAsync_IdempotentGetOrHeadOn504_RetriesWithBoundedBackoff(string httpMethod)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempts = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempts++;
            return Task.FromResult(attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
                : new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 2,
                BaseBackoffDelay = TimeSpan.FromSeconds(1),
                MaxJitter = TimeSpan.Zero
            },
            timeProvider: clock,
            delayAsync: FakeDelay,
            jitterProvider: () => 0.0);
        using var client = new HttpClient(handler, disposeHandler: false);
        using var request = new HttpRequestMessage(new HttpMethod(httpMethod), "https://graph.microsoft.com/v1.0/me");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "transient HTTP 504 gateway timeouts on idempotent GET/HEAD requests must be retried to maintain Kiota RetryHandler parity");
        attempts.Should().Be(2);
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task SendAsync_PostOn504_DoesNotRetry()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var attempts = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MinWriteInterval = TimeSpan.Zero },
            timeProvider: clock,
            delayAsync: (_, _) => Task.CompletedTask);
        using var handler = new RateLimitingHttpHandler(
            inner, limiter, ownsLimiter: false,
            timeProvider: clock, delayAsync: (_, _) => Task.CompletedTask);
        using var client = new HttpClient(handler, disposeHandler: false);
        using var body = new StringContent("""{"name":"test"}""", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("https://graph.microsoft.com/v1.0/applications", body);

        response.StatusCode.Should().Be(HttpStatusCode.GatewayTimeout);
        attempts.Should().Be(1,
            because: "HTTP 504 on POST may occur after server-side creation succeeded and must not be retried automatically");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-valid-header")]
    public async Task SendAsync_WhenRetryAfterMissingOrMalformed_UsesExponentialBackoffWithJitter(string? rawHeader)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempt = 0;
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempt++;
            if (attempt <= 3)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (rawHeader is not null)
                {
                    resp.Headers.TryAddWithoutValidation("Retry-After", rawHeader);
                }

                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions
            {
                MaxRetries = 3,
                BaseBackoffDelay = TimeSpan.FromSeconds(1),
                MaxJitter = TimeSpan.FromMilliseconds(400)
            },
            timeProvider: clock,
            delayAsync: FakeDelay,
            jitterProvider: () => 0.5); // deterministic +200ms jitter
        using var client = new HttpClient(handler, disposeHandler: false);

        using var response = await client.GetAsync("https://graph.microsoft.com/v1.0/applications");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        recordedDelays.Should().Equal(
            [
                TimeSpan.FromMilliseconds(1200),
                TimeSpan.FromMilliseconds(2200),
                TimeSpan.FromMilliseconds(4200)
            ],
            because: "missing or malformed Retry-After headers must fall back to exponential backoff with bounded jitter");
    }

    [Fact]
    public async Task SendAsync_WhenRetriesExhausted_ReturnsFinalThrottleResponseUndisposed()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var contents = new List<TrackingDisposableContent>();
        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            var content = new TrackingDisposableContent("""{"error":"still-throttled"}""");
            contents.Add(content);
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = content };
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return Task.FromResult(resp);
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetries = 2 },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var client = new HttpClient(handler, disposeHandler: false);

        using var response = await client.GetAsync("https://graph.microsoft.com/v1.0/applications");

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            because: "after exhausting bounded retries the final 429 response must be surfaced to the caller");
        contents.Should().HaveCount(3,
            because: "MaxRetries = 2 means 1 initial attempt plus 2 retries");
        contents[0].IsDisposed.Should().BeTrue(because: "attempt 0 response must be disposed before retry 1");
        contents[1].IsDisposed.Should().BeTrue(because: "attempt 1 response must be disposed before retry 2");
        contents[2].IsDisposed.Should().BeFalse(because: "the returned final response belongs to the caller");
        (await response.Content.ReadAsStringAsync()).Should().Contain("still-throttled");
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task SendAsync_NonGetRequestsOn429_BuffersAndClonesBodyAndHeadersAcrossRetries(string httpMethod)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        const string payload = """{"agentIdentityBlueprintId":"bp-123","callbackUri":"https://example.contoso.com/api/messages"}""";
        var receivedBodies = new List<string>();
        var receivedContentTypes = new List<string?>();
        var receivedCorrelationIds = new List<string?>();
        var receivedAuthHeaders = new List<string?>();

        var attempt = 0;
        using var inner = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            attempt++;
            receivedBodies.Add(req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : string.Empty);
            receivedContentTypes.Add(req.Content?.Headers.ContentType?.ToString());
            receivedCorrelationIds.Add(req.Headers.TryGetValues("x-ms-correlation-id", out var corr) ? corr.FirstOrDefault() : null);
            receivedAuthHeaders.Add(req.Headers.Authorization?.ToString());

            if (attempt == 1)
            {
                var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return throttled;
            }

            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MinWriteInterval = TimeSpan.Zero },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var client = new HttpClient(handler, disposeHandler: false);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        client.DefaultRequestHeaders.Add("x-ms-correlation-id", "corr-abc");

        // Use a non-seekable StreamContent to prove buffering works even for single-use streams.
        using var stream = new NonSeekableMemoryStream(Encoding.UTF8.GetBytes(payload));
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var request = new HttpRequestMessage(new HttpMethod(httpMethod), "https://agent365.svc.cloud.microsoft/agents/botManagement/createAgentBlueprint")
        {
            Content = content
        };

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            because: "retried mutating requests rejected with 429 must replay their full payload cleanly");
        receivedBodies.Should().Equal([payload, payload],
            because: "request content must be buffered once and cloned identically for every retry attempt");
        receivedContentTypes.Should().AllBe("application/json; charset=utf-8",
            because: "Content-Type and charset headers must be preserved across retries");
        receivedCorrelationIds.Should().AllBe("corr-abc",
            because: "correlation headers must be preserved across retries for end-to-end tracing");
        receivedAuthHeaders.Should().AllBe("Bearer test-token",
            because: "Authorization headers must be preserved across retries");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task SendAsync_NonThrottleStatusOnPost_DoesNotRetry(HttpStatusCode statusCode)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var attempts = 0;

        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(statusCode));
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: (_, _) => Task.CompletedTask);
        using var handler = new RateLimitingHttpHandler(inner, limiter, ownsLimiter: false, timeProvider: clock, delayAsync: (_, _) => Task.CompletedTask);
        using var client = new HttpClient(handler, disposeHandler: false);
        using var body = new StringContent("""{"name":"test"}""", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("https://graph.microsoft.com/v1.0/applications", body);

        response.StatusCode.Should().Be(statusCode);
        attempts.Should().Be(1,
            because: "non-429/503 responses on POST may have executed server-side and must not be blindly retried by the rate limiter");
    }

    [Fact]
    public async Task ClientHttpRateLimiter_SerializesConcurrentWriteRequests()
    {
        var activeWrites = 0;
        var maxConcurrentWrites = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var inner = new DelegateHttpMessageHandler(async (req, _) =>
        {
            var current = Interlocked.Increment(ref activeWrites);
            try
            {
                int observed;
                do
                {
                    observed = Volatile.Read(ref maxConcurrentWrites);
                } while (current > observed && Interlocked.CompareExchange(ref maxConcurrentWrites, current, observed) != observed);

                if (req.RequestUri!.AbsolutePath.EndsWith("/first", StringComparison.Ordinal))
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task;
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            finally
            {
                Interlocked.Decrement(ref activeWrites);
            }
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions
            {
                MaxConcurrentRequests = 4,
                SerializeWriteRequests = true,
                TokenBucketCapacity = 20,
                MinWriteInterval = TimeSpan.Zero
            },
            delayAsync: (_, _) => Task.CompletedTask);
        using var handler = new RateLimitingHttpHandler(inner, limiter, ownsLimiter: false, delayAsync: (_, _) => Task.CompletedTask);
        using var client = new HttpClient(handler, disposeHandler: false);

        using var body1 = new StringContent("{}", Encoding.UTF8, "application/json");
        using var body2 = new StringContent("{}", Encoding.UTF8, "application/json");
        using var body3 = new StringContent("{}", Encoding.UTF8, "application/json");

        var firstTask = client.PostAsync("https://graph.microsoft.com/v1.0/first", body1);
        await firstEntered.Task;

        var secondTask = client.PostAsync("https://graph.microsoft.com/v1.0/second", body2);
        var thirdTask = client.PatchAsync("https://graph.microsoft.com/v1.0/third", body3);

        // Give second and third tasks a chance to hit the write gate before releasing the first.
        await Task.Yield();
        Volatile.Read(ref activeWrites).Should().Be(1,
            because: "write serialization must permit only one mutating request in flight at a time to prevent Graph write bursts");

        releaseFirst.SetResult();
        using var r1 = await firstTask;
        using var r2 = await secondTask;
        using var r3 = await thirdTask;

        maxConcurrentWrites.Should().Be(1,
            because: "SerializeWriteRequests must strictly serialize POST/PATCH/PUT/DELETE requests");
    }

    [Fact]
    public async Task ClientHttpRateLimiter_EnforcesMaxConcurrentRequestsCeiling()
    {
        var activeRequests = 0;
        var maxObservedConcurrency = 0;
        var allTwoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCount = 0;

        using var inner = new DelegateHttpMessageHandler(async (_, _) =>
        {
            var current = Interlocked.Increment(ref activeRequests);
            try
            {
                int observed;
                do
                {
                    observed = Volatile.Read(ref maxObservedConcurrency);
                } while (current > observed && Interlocked.CompareExchange(ref maxObservedConcurrency, current, observed) != observed);

                if (Interlocked.Increment(ref enteredCount) == 2)
                {
                    allTwoEntered.TrySetResult();
                }

                await releaseGate.Task;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            finally
            {
                Interlocked.Decrement(ref activeRequests);
            }
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions
            {
                MaxConcurrentRequests = 2,
                TokenBucketCapacity = 20,
                MinWriteInterval = TimeSpan.Zero
            },
            delayAsync: (_, _) => Task.CompletedTask);
        using var handler = new RateLimitingHttpHandler(inner, limiter, ownsLimiter: false, delayAsync: (_, _) => Task.CompletedTask);
        using var client = new HttpClient(handler, disposeHandler: false);

        var tasks = Enumerable.Range(0, 5)
            .Select(i => client.GetAsync($"https://graph.microsoft.com/v1.0/item-{i}"))
            .ToArray();

        await allTwoEntered.Task;
        await Task.Yield();
        Volatile.Read(ref activeRequests).Should().Be(2,
            because: "MaxConcurrentRequests = 2 must hold additional requests queued until an active slot completes");

        releaseGate.SetResult();
        var responses = await Task.WhenAll(tasks);
        foreach (var resp in responses)
        {
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        maxObservedConcurrency.Should().Be(2,
            because: "concurrent in-flight HTTP calls must never exceed MaxConcurrentRequests");
    }

    [Fact]
    public async Task ClientHttpRateLimiter_EnforcesTokenBucketBurstAndRefill()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        using var inner = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions
            {
                TokenBucketCapacity = 2,
                TokensPerSecond = 2.0, // 500ms per token after burst of 2
                MinWriteInterval = TimeSpan.Zero
            },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var handler = new RateLimitingHttpHandler(inner, limiter, ownsLimiter: false, timeProvider: clock, delayAsync: FakeDelay);
        using var client = new HttpClient(handler, disposeHandler: false);

        for (int i = 0; i < 4; i++)
        {
            using var resp = await client.GetAsync("https://graph.microsoft.com/v1.0/applications");
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        recordedDelays.Should().HaveCount(2,
            because: "the first 2 requests consume burst capacity immediately and requests 3 and 4 must wait for token refill");
        recordedDelays.Should().AllSatisfy(d => d.Should().Be(TimeSpan.FromMilliseconds(500),
            because: "at 2 tokens/second each request beyond burst capacity must be paced by 500ms"));
    }

    [Fact]
    public async Task SharedRateLimiter_PropagatesRetryAfterCooldownAcrossSeparateHttpClients()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var clientBDelays = new ConcurrentQueue<TimeSpan>();
        Task ClientADelay(TimeSpan delay, CancellationToken ct) => Task.CompletedTask; // does not advance clock
        Task ClientBDelay(TimeSpan delay, CancellationToken ct)
        {
            clientBDelays.Enqueue(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        using var sharedLimiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: ClientBDelay);

        using var innerA = new DelegateHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return Task.FromResult(resp);
        });
        using var innerB = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        // Client A has MaxRetries = 0 so it returns the 429 after recording the server cooldown on the shared limiter.
        using var handlerA = new RateLimitingHttpHandler(
            innerA,
            sharedLimiter,
            ownsLimiter: false,
            options: new RateLimitingHttpHandlerOptions { MaxRetries = 0 },
            timeProvider: clock,
            delayAsync: ClientADelay);
        using var handlerB = new RateLimitingHttpHandler(
            innerB,
            sharedLimiter,
            ownsLimiter: false,
            timeProvider: clock,
            delayAsync: ClientBDelay);

        using var clientA = new HttpClient(handlerA, disposeHandler: false);
        using var clientB = new HttpClient(handlerB, disposeHandler: false);

        using var respA = await clientA.GetAsync("https://graph.microsoft.com/v1.0/applications");
        respA.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        using var respB = await clientB.GetAsync("https://graph.microsoft.com/v1.0/servicePrincipals");
        respB.StatusCode.Should().Be(HttpStatusCode.OK);

        clientBDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(7),
            because: "a Retry-After cooldown recorded for a host must pace subsequent requests even from newly created HttpClient instances");
    }

    [Fact]
    public async Task SendAsync_WhenCanceledDuringRetryAfterWait_ThrowsAndDisposesSupersededResponse()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        using var cts = new CancellationTokenSource();
        using var throttledContent = new TrackingDisposableContent("throttled");

        using var inner = new DelegateHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = throttledContent };
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(resp);
        });

        using var limiter = new ClientHttpRateLimiter(timeProvider: clock, delayAsync: (_, ct) => Task.Delay(TimeSpan.FromMinutes(1), ct));
        using var handler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            timeProvider: clock,
            delayAsync: (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });
        using var client = new HttpClient(handler, disposeHandler: false);

        var act = async () => await client.GetAsync("https://graph.microsoft.com/v1.0/me", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            because: "caller cancellation must abort Retry-After waits promptly");
        throttledContent.IsDisposed.Should().BeTrue(
            because: "the 429 response must already be disposed before entering the retry wait");
    }

    [Fact]
    public void HttpClientFactory_CreateAuthenticatedClient_WiresRateLimitingHttpHandlerByDefault()
    {
        using var client = HttpClientFactory.CreateAuthenticatedClient();

        // Inspect HttpMessageInvoker._handler to verify the production pipeline includes RateLimitingHttpHandler.
        var handlerField = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        handlerField.Should().NotBeNull();
        var pipelineHandler = handlerField!.GetValue(client);

        pipelineHandler.Should().BeOfType<RateLimitingHttpHandler>(
            because: "all production HttpClient instances from HttpClientFactory must pass through RateLimitingHttpHandler");
        client.Timeout.Should().Be(Timeout.InfiniteTimeSpan,
            because: "rate-limited HttpClient instances must delegate per-attempt timeouts to RateLimitingHttpHandler so Retry-After waits do not trigger spurious TaskCanceledException");
    }

    [Fact]
    public async Task GraphApiService_WithRateLimitingHttpHandler_RetriesPostOn429AndReturnsParsedJson()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 0, 0, TimeSpan.Zero));
        var recordedDelays = new List<TimeSpan>();
        Task FakeDelay(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }

        var attempts = 0;
        var capturedBodies = new List<string>();
        using var inner = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            attempts++;
            capturedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
            if (attempts == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"id":"sp-created-1"}""", Encoding.UTF8, "application/json")
            };
        });

        using var limiter = new ClientHttpRateLimiter(
            new HttpRateLimiterOptions { MinWriteInterval = TimeSpan.Zero },
            timeProvider: clock,
            delayAsync: FakeDelay);
        using var rateLimitingHandler = new RateLimitingHttpHandler(
            inner,
            limiter,
            ownsLimiter: false,
            timeProvider: clock,
            delayAsync: FakeDelay);

        var auth = Substitute.For<IAuthenticationService>();
        auth.GetAccessTokenAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromResult("fake-graph-token"));

        var executor = Substitute.For<CommandExecutor>(NullLogger<CommandExecutor>.Instance);
        var graphService = new GraphApiService(
            NullLogger<GraphApiService>.Instance,
            executor,
            auth,
            handler: rateLimitingHandler,
            loginHintResolver: () => Task.FromResult<string?>(null),
            retryHelper: new RetryHelper(NullLogger.Instance, maxRetries: 1, baseDelaySeconds: 0));

        var response = await graphService.GraphPostWithResponseAsync(
            "11111111-1111-1111-1111-111111111111",
            "/v1.0/servicePrincipals",
            new { appId = "22222222-2222-2222-2222-222222222222" });
        using var json = response.Json;

        response.IsSuccess.Should().BeTrue(
            because: "Graph POST writes throttled with 429 must succeed transparently once Retry-After elapses");
        attempts.Should().Be(2);
        recordedDelays.Should().ContainSingle(d => d == TimeSpan.FromSeconds(3));
        capturedBodies.Should().HaveCount(2);
        capturedBodies[0].Should().Be(capturedBodies[1],
            because: "Graph POST payload must be replayed identically on retry");
        json!.RootElement.GetProperty("id").GetString().Should().Be("sp-created-1");
    }
}
