using Microsoft.Data.SqlClient;
using MsSqlOperator.Entities.V1Alpha1;

namespace MsSqlOperator.Services.SqlServer;

public interface IDatabaseMailManager
{
    /// <summary>
    /// Brings the mail profiles and accounts of <paramref name="mail"/> and the Agent
    /// <paramref name="operators"/> of a server to the spec: what is there is read in one request, and only
    /// what differs is written. Nothing is removed, and a field the spec leaves empty is left as it is.
    /// Returns whether something was written. The <c>Database Mail XPs</c> option is the caller's business.
    /// </summary>
    /// <param name="connection">The server.</param>
    /// <param name="mail">Null: Database Mail is not managed.</param>
    /// <param name="operators">Null: the Agent operators are not managed.</param>
    /// <param name="smtpPasswords">The SMTP password per account. An account that is missing here has a
    /// password that could not be read: the one the server has is kept.</param>
    /// <param name="ct">The token of the pass.</param>
    Task<bool> ConfigureAsync(SqlConnection connection, DatabaseMailSpec? mail, IReadOnlyCollection<AgentOperatorSpec>? operators,
        IReadOnlyDictionary<string, string?> smtpPasswords, CancellationToken ct = default);
}
