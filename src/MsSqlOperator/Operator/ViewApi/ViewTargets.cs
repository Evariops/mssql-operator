using System.Collections.Concurrent;
using k8s;
using k8s.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Operator.ViewApi;

/// <summary>What a provider read: its items, and the servers or resources it could not read — said in
/// the response, or a missing row looks like something that does not exist. <paramref name="Cut"/>: the
/// deadline of the read was reached before its end.</summary>
public sealed record ViewListing(List<Dictionary<string, object?>> Items, IReadOnlyList<string> Unread, bool Cut = false)
{
    public ViewListing(List<Dictionary<string, object?>> items) : this(items, []) { }
}

/// <summary>
/// The fan-out of the view providers. A <see cref="ResolvedTarget"/> is either a single
/// <c>SqlInstance</c> (connect directly) or a <c>SqlAvailabilityGroup</c> (connect to the live primary
/// replica, since the catalog/DMV truth the providers read lives on the primary). Each server is
/// resolved and opened once for a listing, whatever the number of resources that select it: 50 users
/// of one AG used to look for its primary 50 times, one after the other, and an unreachable server cost
/// its connection timeout for each of them.
/// </summary>
public static class ViewTargets
{
    /// <summary>Servers read at the same time for one listing (<see cref="ViewQueryGate"/> bounds the listings).</summary>
    internal const int MaxParallel = 4;

    /// <summary>
    /// The rows of every resource on every target it selects, in the order of the resources, then of their
    /// targets. <paramref name="readerOf"/> is called once per target; what it returns reads one resource
    /// there, and may keep what it read of the server for the next resources.
    /// </summary>
    public static async Task<ViewListing> ReadAsync<T>(IReadOnlyList<T> resources, Func<T, TargetSelector> selectorOf,
        ITargetResolver targetResolver, ISqlConnectionFactory connectionFactory, ILogger logger,
        Func<ResolvedTarget, Func<SqlConnection, T, Task<List<Dictionary<string, object?>>>>> readerOf, CancellationToken ct)
        where T : IKubernetesObject<V1ObjectMeta>
    {
        var unread = new ConcurrentBag<string>();

        // Resources with the same selector have the same targets.
        var targetsOf = new List<ResolvedTarget>[resources.Count];
        var selectors = Enumerable.Range(0, resources.Count)
            .GroupBy(i => (resources[i].Metadata.NamespaceProperty, Selector: KubernetesJson.Serialize(selectorOf(resources[i]))));
        await ForEachAsync(selectors, async group =>
        {
            var first = resources[group.First()];
            var targets = await targetResolver.ResolveAsync(selectorOf(first), first.Metadata.NamespaceProperty, ct);
            foreach (var i in group)
                targetsOf[i] = targets;
        }, group => group.Select(i => Name(typeof(T).Name, resources[i].Metadata.NamespaceProperty, resources[i].Metadata.Name)), unread, logger, ct);

        var servers = new Dictionary<string, (ResolvedTarget Target, List<int> Resources)>(StringComparer.Ordinal);
        for (var i = 0; i < resources.Count; i++)
            foreach (var target in targetsOf[i] ?? [])
            {
                if (!servers.TryGetValue(Key(target), out var server))
                    servers[Key(target)] = server = (target, []);
                server.Resources.Add(i);
            }

        var rows = new ConcurrentDictionary<(int Resource, string Target), List<Dictionary<string, object?>>>();
        await ForEachAsync(servers, async server =>
        {
            var (target, selecting) = server.Value;
            var read = readerOf(target);
            SqlConnection? connection = null;
            try
            {
                foreach (var i in selecting)
                {
                    connection ??= await OpenAsync(target, connectionFactory, targetResolver, ct);
                    if (connection is null)
                    {
                        logger.LogWarning("view: no reachable primary for {Target}", server.Key);
                        unread.Add(server.Key);
                        return;
                    }
                    try
                    {
                        rows[(i, server.Key)] = await read(connection, resources[i]);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "view: {Kind} {Name} not read on {Target}", typeof(T).Name, resources[i].Metadata.Name, server.Key);
                        unread.Add(server.Key);
                        // An error that closed the connection is not the next resource's.
                        if (connection.State != System.Data.ConnectionState.Open)
                        {
                            await connection.DisposeAsync();
                            connection = null;
                        }
                    }
                }
            }
            finally
            {
                if (connection is not null)
                    await connection.DisposeAsync();
            }
        }, server => [server.Key], unread, logger, ct);

        var items = new List<Dictionary<string, object?>>();
        for (var i = 0; i < resources.Count; i++)
            foreach (var target in targetsOf[i] ?? [])
                if (rows.TryGetValue((i, Key(target)), out var found))
                    items.AddRange(found);
        return new ViewListing(items, Distinct(unread), ct.IsCancellationRequested);
    }

    /// <summary>The rows of every AG, several at a time, in the order given. <paramref name="read"/> gets
    /// what to call with the name of a server it could not read.</summary>
    public static async Task<ViewListing> ReadGroupsAsync<T>(IReadOnlyList<T> groups, Func<T, (string? Namespace, string Name)> nameOf,
        ILogger logger, Func<T, Action<string>, Task<List<Dictionary<string, object?>>>> read, CancellationToken ct)
    {
        var unread = new ConcurrentBag<string>();
        var rows = new List<Dictionary<string, object?>>?[groups.Count];
        await ForEachAsync(Enumerable.Range(0, groups.Count), async i => rows[i] = await read(groups[i], unread.Add),
            i => [Name(TargetKinds.AvailabilityGroup, nameOf(groups[i]).Namespace, nameOf(groups[i]).Name)], unread, logger, ct);
        return new ViewListing([.. rows.SelectMany(r => r ?? [])], Distinct(unread), ct.IsCancellationRequested);
    }

    internal static string Name(string kind, string? ns, string name) => $"{kind} {ns}/{name}";

    private static string Key(ResolvedTarget target) => Name(target.Kind, target.Namespace, target.Name);

    private static List<string> Distinct(IEnumerable<string> unread) => [.. unread.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>A failure costs its own rows, never the listing. Past the deadline (<paramref name="ct"/>)
    /// nothing more is tried: what was read is served, and the rest is said to be missing.</summary>
    private static Task ForEachAsync<T>(IEnumerable<T> sources, Func<T, Task> read, Func<T, IEnumerable<string>> namesOf,
        ConcurrentBag<string> unread, ILogger logger, CancellationToken ct)
        => Parallel.ForEachAsync(sources, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel }, async (source, _) =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                await read(source);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "view: {Source} not read", string.Join(", ", namesOf(source)));
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // The deadline.
            }
            foreach (var name in namesOf(source))
                unread.Add(name);
        });

    /// <summary>
    /// Opens a master-database connection to <paramref name="target"/>. Returns <c>null</c> when an AG
    /// has no reachable primary (caller skips the target). The caller owns disposal of the connection.
    /// </summary>
    private static async Task<SqlConnection?> OpenAsync(
        ResolvedTarget target, ISqlConnectionFactory connectionFactory, ITargetResolver targetResolver, CancellationToken ct)
    {
        if (target.IsAvailabilityGroup)
        {
            var primary = await targetResolver.FindPrimaryReplicaAsync(
                target.Name, target.Namespace, target.SaPassword, target.ReplicaCount ?? 3, ct);
            return primary?.Connection;
        }

        // View queries use the short probe profile — a kubectl get must never hold
        // 30s x retries connection attempts against an unreachable instance.
        return await connectionFactory.CreateProbeConnectionAsync(target.Host, target.Port, target.SaPassword, "master", ct);
    }
}
