namespace MsSqlOperator.Validators;

/// <summary>
/// The time of the API calls of one admission: 2 s each and 6 s in all, under the 10 s of the webhook.
/// The checks across resources let the object through when they cannot run; past those 10 s the API
/// server would apply <c>failurePolicy: Fail</c> and refuse it instead.
/// </summary>
internal sealed class AdmissionBudget : IDisposable
{
    internal static readonly TimeSpan PerCall = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan Total = TimeSpan.FromSeconds(6);

    private readonly CancellationTokenSource _total;

    public AdmissionBudget(CancellationToken ct)
    {
        _total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _total.CancelAfter(Total);
    }

    public async Task<T> CallAsync<T>(Func<CancellationToken, Task<T>> call)
    {
        using var one = CancellationTokenSource.CreateLinkedTokenSource(_total.Token);
        one.CancelAfter(PerCall);
        return await call(one.Token);
    }

    public void Dispose() => _total.Dispose();
}
