using k8s;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MsSqlOperator.Services.Health;

/// <summary>
/// Readiness check that confirms the operator can still reach the Kubernetes API server. Without
/// it, <c>/readyz</c> returns 200 even when the operator is disconnected and inert — it would keep
/// receiving traffic and never be restarted. Calls <c>GET /version</c>, which needs no RBAC.
/// <para>
/// The verdict is the age of the last answer, not the outcome of one call. Every replica asks the same
/// API server: when each probe waited for its own call, a server that was only slow made all of them
/// NotReady together, the webhook lost its last endpoint, and every write on the custom resources was
/// refused (<c>failurePolicy: Fail</c>). A probe now starts a call when none is in progress, gives it a
/// moment, and answers in time whatever the API server does.
/// </para>
/// One instance for the process (registered as a singleton): it holds the last answer.
/// </summary>
public sealed class ApiServerHealthCheck(IKubernetes client, TimeProvider? timeProvider = null) : IHealthCheck
{
    /// <summary>How long the last answer of the API server keeps the replica ready.</summary>
    internal static readonly TimeSpan MaxSilence = TimeSpan.FromSeconds(60);

    /// <summary>How long a probe waits for the call, well under the probe timeout of the chart (5 s).</summary>
    internal static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(2);

    /// <summary>Deadline of the call itself, which outlives the probe that started it.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    private sealed record Answer(DateTimeOffset At, string Version);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private Task _call = Task.CompletedTask;
    private volatile Answer? _last;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        Task call;
        lock (_gate)
        {
            if (_call.IsCompleted)
                _call = AskAsync();
            call = _call;
        }

        // The call failed, or is still in progress: the last answer decides.
        Exception? error = null;
        try { await call.WaitAsync(ProbeWait, _time, cancellationToken); }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) { error = ex; }

        if (_last is not { } last)
            return HealthCheckResult.Unhealthy("The Kubernetes API server has not answered yet", error);
        var age = _time.GetUtcNow() - last.At;
        return age <= MaxSilence
            ? HealthCheckResult.Healthy($"API server reachable (git {last.Version}), last answer {age.TotalSeconds:F0} s ago")
            : HealthCheckResult.Unhealthy($"Kubernetes API server unreachable for {age.TotalSeconds:F0} s", error);
    }

    private async Task AskAsync()
    {
        using var deadline = new CancellationTokenSource(CallTimeout, _time);
        var version = await client.Version.GetCodeAsync(deadline.Token).ConfigureAwait(false);
        _last = new Answer(_time.GetUtcNow(), version.GitVersion);
    }
}
