using k8s.Models;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Webhooks;

namespace MsSqlOperator.Validators;

/// <summary>
/// Admission-time half of the cross-kind collision defence; the reconcile-time
/// half is <see cref="Services.Kubernetes.ChildOwnershipGuard"/>.
///
/// Kubernetes enforces name uniqueness per KIND, but this operator derives every child's name from
/// the CR's name: a <c>SqlInstance</c> and a <c>SqlAvailabilityGroup</c> both called <c>x</c> in the
/// same namespace fight over the StatefulSet <c>x</c>, the ConfigMap <c>x-mssql-conf</c>, the PVCs
/// <c>data-x-0</c> and the Secret <c>x-machine-key</c>. Names derived with a suffix collide too: a
/// SqlInstance called <c>x-headless</c> owns a Service named exactly like the AG's headless Service.
///
/// Rejecting at admission turns a silent, data-destroying conflict into an error message at
/// <c>kubectl apply</c> time. The webhook endpoint does not authenticate its caller, so the
/// messages name nothing beyond what the request itself carries.
/// </summary>
public static class CrossKindNameGuard
{
    /// <summary>Suffixes the operator appends to a CR name to build Service names.</summary>
    private static readonly string[] ServiceSuffixes = ["-headless", "-listener", "-ro"];

    public static async Task<string?> ConflictAsync(IKubernetesClient client, string kind, string name, string ns, CancellationToken ct)
    {
        using var api = new AdmissionBudget(ct);
        // Asked together, and reported in the order of the checks.
        var checks = Checks(kind, name).ToList();
        var exists = await Task.WhenAll(checks.Select(c => ExistsAsync(api, client, c.Kind, c.Name, ns, ct)));
        var conflict = Array.IndexOf(exists, true);
        return conflict < 0 ? null : checks[conflict].Message;
    }

    /// <summary>The resources that must not exist, and what is said when one does.</summary>
    private static IEnumerable<(string Kind, string Name, string Message)> Checks(string kind, string name)
    {
        // 1. A CR of the OTHER kind with the same name owns the same children.
        var otherKind = kind == "SqlInstance" ? "SqlAvailabilityGroup" : "SqlInstance";
        yield return (otherKind, name,
            $"A {otherKind} with the same name already exists. Both kinds derive their " +
            $"StatefulSet, ConfigMap, PVCs and key Secrets from the resource name, so they would share — and " +
            $"corrupt — the same children. Choose a different name.");

        // 2. This name collides with a Service the other kind derives from ITS name
        //    (a SqlInstance called 'x-headless' vs an AG called 'x').
        foreach (var suffix in ServiceSuffixes)
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
                yield return ("SqlAvailabilityGroup", name[..^suffix.Length],
                    $"Name '{name}' collides with the '{suffix}' Service of an existing SqlAvailabilityGroup. " +
                    "Choose a different name.");

        // 3. The reverse: creating AG 'x' while a SqlInstance 'x-headless' already owns that Service name.
        if (kind == "SqlAvailabilityGroup")
            foreach (var suffix in ServiceSuffixes)
                yield return ("SqlInstance", name + suffix,
                    $"An existing SqlInstance owns the Service name this availability group needs for its " +
                    $"'{suffix.TrimStart('-')}' endpoint. Choose a different name.");
    }

    private static async Task<bool> ExistsAsync(AdmissionBudget api, IKubernetesClient client, string kind, string name, string ns,
        CancellationToken ct)
    {
        // Cancellation propagates; every API error fails open (see below), and so does a call past its time.
        try
        {
            return kind switch
            {
                "SqlInstance" => await api.CallAsync(t => client.GetAsync<SqlInstance>(name, ns, t)) is not null,
                "SqlAvailabilityGroup" => await api.CallAsync(t => client.GetAsync<SqlAvailabilityGroup>(name, ns, t)) is not null,
                _ => false,
            };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The webhook must not fail closed on a transient API error: the reconcile-time
            // ChildOwnershipGuard still refuses to touch a foreign child.
            return false;
        }
    }
}
