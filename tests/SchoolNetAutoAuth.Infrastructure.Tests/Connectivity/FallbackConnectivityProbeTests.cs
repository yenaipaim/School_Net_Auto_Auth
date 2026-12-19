using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Connectivity;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Connectivity;

public sealed class FallbackConnectivityProbeTests
{
    private sealed class StubProbe(params ConnectivityResult[] results) : IConnectivityProbe
    {
        private readonly List<Uri> _calls = [];

        public IReadOnlyList<Uri> Calls => _calls;

        public Task<ConnectivityResult> CheckAsync(Uri probeUri, TimeSpan timeout, CancellationToken cancellationToken)
        {
            _calls.Add(probeUri);
            return Task.FromResult(results[Math.Min(_calls.Count - 1, results.Length - 1)]);
        }
    }

    private static readonly Uri Fallback = new("https://fallback.example/probe.txt");

    [Fact]
    public async Task ReturnsPrimary_WhenPrimaryOnline()
    {
        var inner = new StubProbe(new ConnectivityResult(true, "ok"), new ConnectivityResult(true, "ok"));
        var probe = new FallbackConnectivityProbe(inner, Fallback);

        var result = await probe.CheckAsync(new Uri("https://primary.example"), TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.True(result.IsOnline);
        Assert.Single(inner.Calls);
    }

    [Fact]
    public async Task RetriesWithFallback_WhenPrimaryTimesOut()
    {
        var inner = new StubProbe(new ConnectivityResult(false, "timeout"), new ConnectivityResult(true, "ok"));
        var probe = new FallbackConnectivityProbe(inner, Fallback);

        var result = await probe.CheckAsync(new Uri("https://primary.example"), TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.True(result.IsOnline);
        Assert.Equal(2, inner.Calls.Count);
        Assert.Equal(Fallback, inner.Calls[1]);
    }

    [Fact]
    public async Task KeepsPrimaryReason_WhenFallbackAlsoFails()
    {
        var inner = new StubProbe(new ConnectivityResult(false, "timeout"), new ConnectivityResult(false, "http_404"));
        var probe = new FallbackConnectivityProbe(inner, Fallback);

        var result = await probe.CheckAsync(new Uri("https://primary.example"), TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.False(result.IsOnline);
        Assert.Equal("timeout", result.Reason);
    }

    [Fact]
    public async Task DoesNotRetry_WhenPrimaryWasIntercepted()
    {
        // 被劫持到认证页是明确结论，换目标只会浪费时间。
        var inner = new StubProbe(new ConnectivityResult(false, "captive_portal_detected"));
        var probe = new FallbackConnectivityProbe(inner, Fallback);

        var result = await probe.CheckAsync(new Uri("https://primary.example"), TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.False(result.IsOnline);
        Assert.Single(inner.Calls);
    }
}
