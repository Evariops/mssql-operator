namespace MsSqlOperator.Services.SqlServer;

/// <summary>The encryption key of a database: its state, and the thumbprint of the certificate that
/// protects it.</summary>
public sealed record DatabaseEncryption(string State, string? ProtectorThumbprint);

public interface ISqlTdeManager
{
    Task<bool> MasterKeyExistsAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    Task CreateMasterKeyAsync(Microsoft.Data.SqlClient.SqlConnection connection, string password, CancellationToken ct = default);
    Task OpenMasterKeyAsync(Microsoft.Data.SqlClient.SqlConnection connection, string password, CancellationToken ct = default);
    /// <summary>Moves the open Database Master Key from <paramref name="oldPassword"/> to
    /// <paramref name="newPassword"/> — added, verified by opening the key with it, and only then the old
    /// one removed. A failed verification leaves the old password in place.</summary>
    Task ReprotectMasterKeyAsync(Microsoft.Data.SqlClient.SqlConnection connection, string oldPassword, string newPassword, CancellationToken ct = default);
    Task<bool> CertificateExistsAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, CancellationToken ct = default);
    Task CreateCertificateAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, string subject, string? expiryDate, CancellationToken ct = default);
    Task<string?> GetCertificateThumbprintAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, CancellationToken ct = default);
    Task EnableDatabaseEncryptionAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string certName, string algorithm, CancellationToken ct = default);
    /// <summary>The encryption key of one database, or null when it has none — the read an action on
    /// this database is decided on.</summary>
    Task<DatabaseEncryption?> GetDatabaseEncryptionAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);

    /// <summary>The encryption key of every database that has one, in one read of the server-wide DMV.
    /// A database without a key is absent.</summary>
    Task<Dictionary<string, DatabaseEncryption>> GetDatabaseEncryptionsAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);

    /// <summary>The states alone of <see cref="GetDatabaseEncryptionsAsync"/>.</summary>
    Task<Dictionary<string, string>> GetDatabaseEncryptionStatesAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);

    // Rotation support
    Task<List<string>> GetUserDatabaseNamesAsync(Microsoft.Data.SqlClient.SqlConnection connection, CancellationToken ct = default);
    Task ChangeDekProtectorAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string newCertName, CancellationToken ct = default);
    Task RegenerateDekAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, string algorithm, CancellationToken ct = default);
    /// <summary>Whether a DEK regeneration is owed to <paramref name="database"/> — recorded in
    /// the database (extended property <c>mssqlop.dekRegenerationDue</c>), so that it survives a
    /// failover and the loss of the CR status.</summary>
    Task<bool> IsDekRegenerationDueAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, CancellationToken ct = default);

    /// <summary>The databases of <paramref name="databases"/> that are owed a DEK regeneration
    /// (<see cref="IsDekRegenerationDueAsync"/>), read together. One database that cannot be read fails
    /// the whole read.</summary>
    Task<HashSet<string>> GetDekRegenerationsDueAsync(Microsoft.Data.SqlClient.SqlConnection connection, IReadOnlyList<string> databases, CancellationToken ct = default);

    /// <summary>Records (or clears) the DEK regeneration owed to <paramref name="database"/>.</summary>
    Task SetDekRegenerationDueAsync(Microsoft.Data.SqlClient.SqlConnection connection, string database, bool due, CancellationToken ct = default);

    Task<(byte[] CertBytes, byte[] KeyBytes)> BackupCertificateWithPasswordAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, string encryptionPassword, CancellationToken ct = default);
    Task RestoreCertificateWithPasswordAsync(Microsoft.Data.SqlClient.SqlConnection connection, string certName, byte[] certBytes, byte[] keyBytes, string decryptionPassword, CancellationToken ct = default);
}
