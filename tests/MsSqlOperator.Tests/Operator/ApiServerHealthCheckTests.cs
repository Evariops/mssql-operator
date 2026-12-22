using System.Net;
using k8s;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Operator;

/// <summary>
/// <c>/readyz</c> follows the age of the last answer of the API server: a slow or briefly absent server
/// must not take every replica out of the webhook Service at once, and a lost one still must.
/// </summary>
public class ApiServerHealthCheckTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly ApiServer _server = new();

    [Fact]
    public async Task Answering_IsReady_WithOneCallPerProbe()
    {
        var check = Check();

        Assert.Equal(HealthStatus.Healthy, await ProbeAsync(check));
        Assert.Equal(HealthStatus.Healthy, await ProbeAsync(check));

        Assert.Equal(2, _server.Calls);
    }

    [Fact]
    public async Task NeverAnswered_IsNotReady()
    {
        _server.Respond = _ => throw new HttpRequestException("connection refused");

        Assert.Equal(HealthStatus.Unhealthy, await ProbeAsync(Check()));
    }

    [Fact]
    public async Task SlowServer_StaysReady_AndTheProbesShareOneCall()
    {
        var check = Check();
        await ProbeAsync(check);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Respond = _ => pending.Task;

        // The probes return although the call does not, and do not pile up calls on a slow server.
        for (var probe = 0; probe < 2; probe++)
        {
            var status = ProbeAsync(check);
            Assert.False(status.IsCompleted);
            _time.Advance(ApiServerHealthCheck.ProbeWait);
            Assert.Equal(HealthStatus.Healthy, await status);
        }
        Assert.Equal(2, _server.Calls);

        pending.SetException(new HttpRequestException("reset"));
    }

    [Fact]
    public async Task LostServer_IsNotReady_OnceItsLastAnswerIsTooOld()
    {
        var check = Check();
        await ProbeAsync(check);
        _server.Respond = _ => throw new HttpRequestException("connection refused");

        _time.Advance(ApiServerHealthCheck.MaxSilence);
        Assert.Equal(HealthStatus.Healthy, await ProbeAsync(check));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HealthStatus.Unhealthy, await ProbeAsync(check));

        _server.Respond = null;
        Assert.Equal(HealthStatus.Healthy, await ProbeAsync(check));
    }

    private ApiServerHealthCheck Check()
        => new(new Kubernetes(new KubernetesClientConfiguration { Host = "http://localhost" }, _server), _time);

    private static async Task<HealthStatus> ProbeAsync(ApiServerHealthCheck check)
        => (await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status;

    private sealed class ApiServer : DelegatingHandler
    {
        private int _calls;

        public int Calls => _calls;

        /// <summary>Null: a version, at once.</summary>
        public Func<HttpRequestMessage, Task<HttpResponseMessage>>? Respond { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Respond?.Invoke(request) ?? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"major":"1","minor":"35","gitVersion":"v1.35.0"}""", System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }
}
