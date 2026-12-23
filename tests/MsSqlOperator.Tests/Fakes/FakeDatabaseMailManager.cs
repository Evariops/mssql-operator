using Microsoft.Data.SqlClient;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="IDatabaseMailManager"/>: a server that is always as the spec wants it.</summary>
public sealed class FakeDatabaseMailManager : FakeBase, IDatabaseMailManager
{
    public Task<bool> ConfigureAsync(SqlConnection connection, DatabaseMailSpec? mail, IReadOnlyCollection<AgentOperatorSpec>? operators,
        IReadOnlyDictionary<string, string?> smtpPasswords, CancellationToken ct = default)
        => Reply([connection, mail, operators, smtpPasswords], () => false, ct);
}
