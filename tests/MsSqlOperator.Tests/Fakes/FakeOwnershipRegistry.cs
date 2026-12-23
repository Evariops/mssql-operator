using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlOwnershipRegistry"/>: one in-memory msdb.mssqlop per
/// server (the connection's data source).</summary>
public sealed class FakeOwnershipRegistry : FakeBase, ISqlOwnershipRegistry
{
    public readonly Dictionary<(string Server, string Principal), OwnedPrincipal> Principals = [];
    public readonly Dictionary<(string Server, string Setting), OwnedSetting> Settings = [];
    public readonly Dictionary<(string Server, int Flag), ResourceOwner> TraceFlags = [];

    private static string Server(SqlConnection c) => c.DataSource ?? "";

    private static bool Same(ResourceOwner recorded, ResourceOwner owner)
        => recorded.Uid == owner.Uid || (recorded.Kind == owner.Kind && recorded.Namespace == owner.Namespace && recorded.Name == owner.Name);

    public Task<OwnedPrincipal> ClaimPrincipalAsync(SqlConnection c, string principal, ResourceOwner owner, CancellationToken ct = default)
        => Reply<OwnedPrincipal>([c, principal, owner], () =>
        {
            var key = (Server(c), principal);
            if (!Principals.TryGetValue(key, out var record))
                Principals[key] = record = new OwnedPrincipal(principal, owner, null);
            return record;
        }, ct);

    public Task<OwnedPrincipal?> GetPrincipalAsync(SqlConnection c, string principal, CancellationToken ct = default)
        => Reply([c, principal], () => Principals.GetValueOrDefault((Server(c), principal)), ct);

    public Task<bool> TakeOverPrincipalAsync(SqlConnection c, string principal, string formerUid, ResourceOwner owner, CancellationToken ct = default)
        => Reply<bool>([c, principal, formerUid, owner], () =>
        {
            var key = (Server(c), principal);
            if (!Principals.TryGetValue(key, out var record) || record.Owner.Uid != formerUid)
                return false;
            Principals[key] = record with { Owner = owner };
            return true;
        }, ct);

    public Task RecordServerGrantsAsync(SqlConnection c, string principal, string ownerUid, string serverGrants, CancellationToken ct = default)
        => Reply([c, principal, ownerUid, serverGrants], () =>
        {
            var key = (Server(c), principal);
            if (Principals.TryGetValue(key, out var record) && record.Owner.Uid == ownerUid)
                Principals[key] = record with { ServerGrants = serverGrants };
        }, ct);

    public Task ReleasePrincipalAsync(SqlConnection c, string principal, string ownerUid, CancellationToken ct = default)
        => Reply([c, principal, ownerUid], () =>
        {
            var key = (Server(c), principal);
            if (Principals.TryGetValue(key, out var record) && record.Owner.Uid == ownerUid)
                Principals.Remove(key);
        }, ct);

    public Task RecordOriginalSettingAsync(SqlConnection c, string setting, long originalValue, ResourceOwner owner, CancellationToken ct = default)
        => Reply([c, setting, originalValue, owner], () => Settings.TryAdd((Server(c), setting), new OwnedSetting(setting, originalValue, owner)), ct);

    public Task<OwnedChanges> GetOwnedChangesAsync(SqlConnection c, ResourceOwner owner, CancellationToken ct = default)
        => Reply([c, owner], () => new OwnedChanges(
            Settings.Where(e => e.Key.Server == Server(c) && Same(e.Value.Owner, owner)).Select(e => e.Value).ToList(),
            TraceFlags.Where(e => e.Key.Server == Server(c) && Same(e.Value, owner)).Select(e => e.Key.Flag).Order().ToList()), ct);

    public Task ForgetOwnedChangesAsync(SqlConnection c, ResourceOwner owner, CancellationToken ct = default)
        => Reply([c, owner], () =>
        {
            foreach (var key in Settings.Where(e => e.Key.Server == Server(c) && Same(e.Value.Owner, owner)).Select(e => e.Key).ToList())
                Settings.Remove(key);
            foreach (var key in TraceFlags.Where(e => e.Key.Server == Server(c) && Same(e.Value, owner)).Select(e => e.Key).ToList())
                TraceFlags.Remove(key);
        }, ct);

    public Task ForgetSettingAsync(SqlConnection c, string setting, ResourceOwner owner, CancellationToken ct = default)
        => Reply([c, setting, owner], () =>
        {
            if (Settings.TryGetValue((Server(c), setting), out var record) && Same(record.Owner, owner))
                Settings.Remove((Server(c), setting));
        }, ct);

    public Task RecordTraceFlagAsync(SqlConnection c, int traceFlag, ResourceOwner owner, CancellationToken ct = default)
        => Reply([c, traceFlag, owner], () => TraceFlags.TryAdd((Server(c), traceFlag), owner), ct);

    public Task ForgetTraceFlagAsync(SqlConnection c, int traceFlag, ResourceOwner owner, CancellationToken ct = default)
        => Reply([c, traceFlag, owner], () =>
        {
            if (TraceFlags.TryGetValue((Server(c), traceFlag), out var recorded) && Same(recorded, owner))
                TraceFlags.Remove((Server(c), traceFlag));
        }, ct);
}
