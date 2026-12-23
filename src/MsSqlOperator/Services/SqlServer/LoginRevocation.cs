using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Actuation;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Services.SqlServer;

/// <summary>Outcome of a revocation on every server of a target: the servers handled
/// (<c>{kind}/{target}[/{replica}]</c>), and those that could not be reached or failed, with why.</summary>
public sealed record RevocationOutcome(List<string> Done, List<(string Server, string Error)> Pending)
{
    /// <summary>The servers whose sessions were killed by this call.</summary>
    public List<string> Killed { get; } = [];

    /// <summary>The servers where killed sessions are still rolling back.</summary>
    public List<(string Server, int Sessions)> RollingBack { get; } = [];
}

/// <summary>
/// Revokes a login on every server of a target, each one independently and all at once. A stopped
/// replica no longer holds back the revocation on the others: the login is disabled at once wherever the
/// server answers, and the stopped one is reported pending until it comes back. On each server the
/// login is disabled first — even when it is to be dropped — then its sessions are killed, then
/// (for a drop) its database users and the login itself are dropped.
/// </summary>
public static class LoginRevocation
{
    /// <summary>The name of a server in the status: <c>{kind}/{target}[/{replica}]</c>.</summary>
    private static string NameOf(ResolvedTarget target, string? replica)
        => replica is null ? $"{target.Kind}/{target.Name}" : $"{target.Kind}/{target.Name}/{replica}";

    /// <remarks>
    /// Every step goes through <paramref name="gateway"/>, on behalf of <paramref name="owner"/>: the
    /// revocation declared by the spec, or the cleanup of its deletion.
    /// <para><paramref name="sessionsKilledOn"/>: the servers where an earlier pass killed the sessions. Not
    /// again, unless the login is found active: someone enabled it since, and new sessions had time to open.</para>
    /// <para><paramref name="settled"/>: an earlier pass revoked the login on every server, for the same
    /// spec. Its state is still read on each of them, and nothing more is done unless it is back.</para>
    /// <para><paramref name="skip"/>: servers an earlier pass handled for good, not visited.</para>
    /// </remarks>
    public static async Task<RevocationOutcome> RevokeAsync(ResolvedTarget target, string login, bool drop, bool terminateSessions,
        ISqlConnectionFactory connectionFactory, IKubernetesClient kubernetesClient, ISqlUserManager users,
        ISqlServerManager servers, ILogger logger, CancellationToken ct,
        Actuation.ActuationGateway? gateway = null, k8s.IKubernetesObject<k8s.Models.V1ObjectMeta>? owner = null,
        Actuation.ActuationIntent intent = Actuation.ActuationIntent.SpecDeclared, IReadOnlyCollection<string>? sessionsKilledOn = null,
        ISqlOwnershipRegistry? ownership = null, string? ownerUid = null, bool settled = false, IReadOnlyCollection<string>? skip = null)
    {
        gateway ??= Actuation.ActuationGateway.Default;
        owner ??= new k8s.Models.V1Secret { Metadata = new k8s.Models.V1ObjectMeta { Name = login, NamespaceProperty = target.Namespace } };

        async Task<RevocationOutcome> RevokeOnAsync(string host, int port, string server)
        {
            var outcome = new RevocationOutcome([], []);
            try
            {
                await using var connection = await connectionFactory.CreateProbeConnectionAsync(host, port, target.SaPassword, "master", ct);
                var enabled = await users.IsLoginEnabledAsync(connection, login, ct); // null: no such login
                if (settled && (drop ? enabled is null : enabled is not true))
                {
                    outcome.Done.Add(server);
                    return outcome;
                }
                // A login recorded as another resource's is neither disabled nor dropped here.
                if (ownership is not null && ownerUid is not null
                    && await ownership.GetPrincipalAsync(connection, login, ct) is { } record && record.Owner.Uid != ownerUid)
                {
                    logger.LogInformation("Login {Login} on {Server} is owned by {Owner}: left untouched", login, server, record.Owner);
                    outcome.Done.Add(server);
                    return outcome;
                }
                if (enabled is true)
                    await gateway.DisableLoginAsync(owner, users, connection, login, server, intent, ct);
                // Once per revocation and per server, not at every pass.
                if (enabled is not null && (terminateSessions || drop) && (enabled is true || sessionsKilledOn?.Contains(server) != true))
                {
                    await gateway.KillSessionsAsync(owner, users, connection, login, server, intent, ct);
                    outcome.Killed.Add(server);
                    if (await users.GetRollbacksInProgressAsync(connection, ct) is > 0 and var rolling)
                        outcome.RollingBack.Add((server, rolling));
                }
                if (drop)
                    await DropAsync(connection, server, loginExists: enabled is not null);
                outcome.Done.Add(server);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Revocation of login {Login} pending on {Server}", login, server);
                outcome.Pending.Add((server, ex.Message));
            }
            return outcome;
        }

        async Task DropAsync(Microsoft.Data.SqlClient.SqlConnection connection, string server, bool loginExists)
        {
            // Database users only in the writable databases of this server: an AG database is
            // dropped from on its primary, and replication carries the drop to the secondaries.
            var databases = await servers.GetDatabaseNamesAsync(connection, ct);
            var found = await users.ReadDatabaseUserStatesAsync(connection, databases, login, ct);
            foreach (var db in found.Users.Keys.Order(StringComparer.Ordinal))
            {
                try
                {
                    await gateway.DropDatabaseUserAsync(owner, users, connection, db, login, server, intent, ct);
                }
                catch (Microsoft.Data.SqlClient.SqlException)
                {
                    await users.TransferSchemaOwnershipAsync(connection, db, login, ct);
                    await gateway.DropDatabaseUserAsync(owner, users, connection, db, login, server, intent, ct);
                }
            }
            if (loginExists)
                await gateway.DropLoginAsync(owner, users, connection, login, server, intent, ct);
            // The access is closed: a user left in a database that did not answer is only cleaned up later.
            if (found.Unreadable.Count > 0)
                throw new InvalidOperationException("Its user could not be looked for in " +
                    string.Join(", ", found.Unreadable.Select(u => $"{u.Key} ({u.Value})")));
            if (ownership is not null && ownerUid is not null)
                await ownership.ReleasePrincipalAsync(connection, login, ownerUid, ct);
        }

        var every = await TargetConnections.EveryServerAsync(target, kubernetesClient, ct);
        var outcomes = await Task.WhenAll(every
            .Select(s => (s.Host, s.Port, Server: NameOf(target, s.ReplicaName)))
            .Where(s => skip?.Contains(s.Server) != true)
            .Select(s => RevokeOnAsync(s.Host, s.Port, s.Server)));

        var all = new RevocationOutcome([], []);
        foreach (var outcome in outcomes)
        {
            all.Done.AddRange(outcome.Done);
            all.Pending.AddRange(outcome.Pending);
            all.Killed.AddRange(outcome.Killed);
            all.RollingBack.AddRange(outcome.RollingBack);
        }
        return all;
    }
}
