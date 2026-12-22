using Microsoft.Data.SqlClient;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="ISqlTdeManager"/>: serves configurable certificate/DEK
/// state and records the DEK-protector change (the rotation-safety tests assert it is NOT moved).</summary>
public sealed class FakeSqlTdeManager : FakeBase, ISqlTdeManager
{
    public bool MasterKeyExists { get; set; }
    public Func<string, bool> CertificateExists { get; set; } = _ => false;
    public string? Thumbprint { get; set; }
    public string? DekProtectorThumbprint { get; set; }
    public string? EncryptionState { get; set; }
    public List<string> UserDatabases { get; set; } = [];
    public (byte[] CertBytes, byte[] KeyBytes) BackupWithPasswordResult { get; set; } = ([], []);

    public readonly List<(string Database, string NewCert)> ChangeDekProtectorCalls = [];
    public readonly List<string> CreateCertificateCalls = [];
    public readonly List<string> BackupWithPasswordCalls = [];

    public Task<bool> MasterKeyExistsAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => MasterKeyExists, ct);
    public readonly List<string> CreateMasterKeyCalls = [];

    public Task CreateMasterKeyAsync(SqlConnection c, string password, CancellationToken ct = default)
        => Reply([c, password], () => CreateMasterKeyCalls.Add(password), ct);
    /// <summary>The passwords the DMK opens with; any, when null.</summary>
    public HashSet<string>? MasterKeyPasswords { get; set; }
    public readonly List<(string Old, string New)> ReprotectCalls = [];

    public Task OpenMasterKeyAsync(SqlConnection c, string password, CancellationToken ct = default)
        => Reply([c, password], () =>
        {
            if (MasterKeyPasswords?.Contains(password) == false)
                throw new InvalidOperationException("15313: wrong password");
        }, ct);

    public Task ReprotectMasterKeyAsync(SqlConnection c, string oldPassword, string newPassword, CancellationToken ct = default)
        => Reply([c, oldPassword, newPassword], () =>
        {
            ReprotectCalls.Add((oldPassword, newPassword));
            MasterKeyPasswords?.Remove(oldPassword);
            MasterKeyPasswords?.Add(newPassword);
        }, ct);
    public Task<bool> CertificateExistsAsync(SqlConnection c, string certName, CancellationToken ct = default)
        => Reply([c, certName], () => CertificateExists(certName), ct);

    public Task CreateCertificateAsync(SqlConnection c, string certName, string subject, string? expiryDate, CancellationToken ct = default)
        => Reply([c, certName, subject, expiryDate], () => CreateCertificateCalls.Add(certName), ct);

    public Task<string?> GetCertificateThumbprintAsync(SqlConnection c, string certName, CancellationToken ct = default)
        => Reply([c, certName], () => Thumbprint, ct);
    public readonly List<string> EnableEncryptionCalls = [];

    public Task EnableDatabaseEncryptionAsync(SqlConnection c, string database, string certName, string algorithm, CancellationToken ct = default)
        => Reply([c, database, certName, algorithm], () => EnableEncryptionCalls.Add(database), ct);
    public Task<string?> GetDatabaseEncryptionStateAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => EncryptionState, ct);

    /// <summary>Per-database states for the batched read; empty unless configured.</summary>
    public Dictionary<string, string> EncryptionStates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Task<Dictionary<string, string>> GetDatabaseEncryptionStatesAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => new Dictionary<string, string>(EncryptionStates, StringComparer.OrdinalIgnoreCase), ct);
    public Task<List<string>> GetUserDatabaseNamesAsync(SqlConnection c, CancellationToken ct = default)
        => Reply([c], () => UserDatabases, ct);
    public Task<string?> GetDekProtectorThumbprintAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => DekProtectorThumbprint, ct);

    public Task ChangeDekProtectorAsync(SqlConnection c, string database, string newCertName, CancellationToken ct = default)
        => Reply([c, database, newCertName], () => ChangeDekProtectorCalls.Add((database, newCertName)), ct);

    public readonly List<string> RegenerateDekCalls = [];

    public Task RegenerateDekAsync(SqlConnection c, string database, string algorithm, CancellationToken ct = default)
        => Reply([c, database, algorithm], () => RegenerateDekCalls.Add(database), ct);
    public Task<(byte[] CertBytes, byte[] KeyBytes)> BackupCertificateWithPasswordAsync(SqlConnection c, string certName, string encryptionPassword, CancellationToken ct = default)
        => Reply<(byte[] CertBytes, byte[] KeyBytes)>([c, certName, encryptionPassword], () =>
        {
            BackupWithPasswordCalls.Add(certName);
            return BackupWithPasswordResult;
        }, ct);
    /// <summary>The databases whose DEK regeneration is recorded as owed.</summary>
    public readonly HashSet<string> DekRegenerationDue = new(StringComparer.OrdinalIgnoreCase);

    public Task<bool> IsDekRegenerationDueAsync(SqlConnection c, string database, CancellationToken ct = default)
        => Reply([c, database], () => DekRegenerationDue.Contains(database), ct);

    public Task SetDekRegenerationDueAsync(SqlConnection c, string database, bool due, CancellationToken ct = default)
        => Reply([c, database, due], () =>
        {
            if (due) DekRegenerationDue.Add(database);
            else DekRegenerationDue.Remove(database);
        }, ct);

    public Task RestoreCertificateWithPasswordAsync(SqlConnection c, string certName, byte[] certBytes, byte[] keyBytes, string decryptionPassword, CancellationToken ct = default)
        => Reply([c, certName, certBytes, keyBytes, decryptionPassword], null, ct);
}

/// <summary>Hand-written fake for <see cref="MsSqlOperator.Services.Backup.IBackupEncryptor"/> (passthrough).</summary>
public sealed class FakeBackupEncryptor : MsSqlOperator.Services.Backup.IBackupEncryptor
{
    // Copies, as the real encryptor returns new buffers: the callers zero their clear text.
    public byte[] EncryptWithAesKey(byte[] plaintext, byte[] aesKey, byte[] aad) => (byte[])plaintext.Clone();
    public byte[] DecryptWithAesKey(byte[] ciphertext, byte[] aesKey, byte[] aad, bool allowLegacyV1 = false) => (byte[])ciphertext.Clone();
    public byte[] EncryptWithEnvelope(byte[] plaintext, byte[] rsaPublicKeyPem, byte[] aad) => (byte[])plaintext.Clone();
    public byte[] DecryptWithEnvelope(byte[] ciphertext, byte[] rsaPrivateKeyPem, byte[] aad, bool allowLegacyV1 = false) => (byte[])ciphertext.Clone();
}
