using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class SqlTdeManagerTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task MasterKey_CreateAndCheck()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlTdeManager();

        if (!await manager.MasterKeyExistsAsync(connection))
        {
            await manager.CreateMasterKeyAsync(connection, "M@sterK3y!");
        }

        var exists = await manager.MasterKeyExistsAsync(connection);
        Assert.True(exists);
    }

    [Fact]
    public async Task MasterKey_Reprotect_OpensWithTheNewPasswordOnly()
    {
        // The DMK leaves the SA password for its dedicated one. In a database of its own,
        // so that the master DMK the other tests share keeps its password.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlTdeManager();
        var db = $"dmk_{Guid.NewGuid():N}"[..20];
        var oldPassword = $"{Guid.NewGuid():N}Aa1!";
        var newPassword = $"{Guid.NewGuid():N}Bb2!";
        await ExecAsync(connection, $"CREATE DATABASE [{db}]");
        try
        {
            connection.ChangeDatabase(db);
            await manager.CreateMasterKeyAsync(connection, oldPassword);
            await manager.OpenMasterKeyAsync(connection, oldPassword);

            await manager.ReprotectMasterKeyAsync(connection, oldPassword, newPassword);

            await ExecAsync(connection, "CLOSE MASTER KEY");
            await manager.OpenMasterKeyAsync(connection, newPassword);
            await ExecAsync(connection, "CLOSE MASTER KEY");
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => manager.OpenMasterKeyAsync(connection, oldPassword));
        }
        finally
        {
            connection.ChangeDatabase("master");
            await ExecAsync(connection, $"DROP DATABASE [{db}]");
        }
    }

    [Fact]
    public async Task EncryptionAndRegenerationsOwed_AreReadForEveryDatabaseAtOnce()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlTdeManager();
        if (!await manager.MasterKeyExistsAsync(connection))
            await manager.CreateMasterKeyAsync(connection, "M@sterK3y!");
        await manager.OpenMasterKeyAsync(connection, "M@sterK3y!");
        var suffix = $"{Guid.NewGuid():N}"[..8];
        var certificate = $"TdeAll_{suffix}";
        await manager.CreateCertificateAsync(connection, certificate, "Batched reads", null);

        // Names to quote, and a collation the other databases do not have.
        string encrypted = $"it's]enc_{suffix}", owed = $"owed_{suffix}", plain = $"plain_{suffix}";
        string[] databases = [encrypted, owed, plain];
        foreach (var db in databases)
            await ExecAsync(connection, $"CREATE DATABASE {SqlQuoting.QuoteIdentifier(db)}{(db == owed ? " COLLATE Latin1_General_BIN2" : "")}");
        try
        {
            await manager.EnableDatabaseEncryptionAsync(connection, encrypted, certificate, "AES_256");
            connection.ChangeDatabase("master");
            await manager.SetDekRegenerationDueAsync(connection, owed, true);

            var all = await manager.GetDatabaseEncryptionsAsync(connection);

            var thumbprint = await manager.GetCertificateThumbprintAsync(connection, certificate);
            Assert.Equal(thumbprint, all[encrypted].ProtectorThumbprint);
            Assert.Contains(all[encrypted].State, new[] { "EncryptionInProgress", "Encrypted" });
            Assert.DoesNotContain(plain, all.Keys);
            Assert.Equal(thumbprint, (await manager.GetDatabaseEncryptionAsync(connection, encrypted))?.ProtectorThumbprint);
            Assert.Null(await manager.GetDatabaseEncryptionAsync(connection, plain));

            Assert.Equal([owed], await manager.GetDekRegenerationsDueAsync(connection, databases));

            // One database that cannot be read fails the read of all: the caller then asks one by one.
            await ExecAsync(connection, $"ALTER DATABASE {SqlQuoting.QuoteIdentifier(plain)} SET OFFLINE");
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => manager.GetDekRegenerationsDueAsync(connection, databases));
            Assert.True(await manager.IsDekRegenerationDueAsync(connection, owed));
        }
        finally
        {
            connection.ChangeDatabase("master");
            foreach (var db in databases)
                await ExecAsync(connection, $"DROP DATABASE {SqlQuoting.QuoteIdentifier(db)}");
        }
    }

    private static async Task ExecAsync(Microsoft.Data.SqlClient.SqlConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Certificate_CreateAndGetThumbprint()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlTdeManager();

        // Ensure master key
        if (!await manager.MasterKeyExistsAsync(connection))
        {
            await manager.CreateMasterKeyAsync(connection, "M@sterK3y!");
        }

        var certName = $"TestCert_{Guid.NewGuid():N}"[..30];
        await manager.CreateCertificateAsync(connection, certName, "Test Certificate", null);

        var exists = await manager.CertificateExistsAsync(connection, certName);
        Assert.True(exists);

        var thumbprint = await manager.GetCertificateThumbprintAsync(connection, certName);
        Assert.False(string.IsNullOrEmpty(thumbprint));
    }

    [Fact]
    public async Task Certificate_BackupAndRestoreFromBinary_RoundTrips()
    {
        // Regression: the controller exports a certificate to binary and re-imports it via
        // CREATE CERTIFICATE FROM BINARY. That used query parameters for the bytes and
        // password, which T-SQL rejects ("Incorrect syntax near '@cert'"). The round-trip
        // must succeed with binary (0x...) literals and an escaped password literal.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlTdeManager();

        if (!await manager.MasterKeyExistsAsync(connection))
            await manager.CreateMasterKeyAsync(connection, "M@sterK3y!");

        var source = $"TdeSrc_{Guid.NewGuid():N}"[..28];
        var target = $"TdeDst_{Guid.NewGuid():N}"[..28];
        const string pwd = "C3rtP@ss'word!";

        await manager.CreateCertificateAsync(connection, source, "RoundTrip Cert", null);
        var (certBytes, keyBytes) = await manager.BackupCertificateWithPasswordAsync(connection, source, pwd);
        Assert.NotEmpty(certBytes);
        Assert.NotEmpty(keyBytes);

        // The same certificate material cannot exist twice in one instance; drop the source so
        // the re-import (which on a real replica lands in a fresh database) can succeed here.
        await DropCertificateAsync(connection, source);

        var act = async () => await manager.RestoreCertificateWithPasswordAsync(connection, target, certBytes, keyBytes, pwd);
        await act();
        Assert.True((await manager.CertificateExistsAsync(connection, target)));
    }

    [Fact]
    public async Task ImportCertificate_OnFreshSession_RequiresOpenMasterKey()
    {
        // Regression: importing a certificate's private key re-encrypts it with the database
        // master key, which must be OPEN in the session. A DMK created in an earlier session is
        // not auto-opened for this on SQL Server for Linux, so the operator opens it explicitly.
        // This reproduces the cluster failure ("Please ... open the master key ...") by doing
        // the import on a brand-new connection.
        const string dmkPwd = "M@sterK3y!";
        const string certPwd = "C3rtP@ss'word!";
        var source = $"TdeXsrc_{Guid.NewGuid():N}"[..28];
        var target = $"TdeXdst_{Guid.NewGuid():N}"[..28];
        var manager = new SqlTdeManager();

        byte[] certBytes, keyBytes;
        await using (var setup = await fixture.CreateConnectionAsync())
        {
            if (!await manager.MasterKeyExistsAsync(setup))
                await manager.CreateMasterKeyAsync(setup, dmkPwd);
            await manager.OpenMasterKeyAsync(setup, dmkPwd);
            await manager.CreateCertificateAsync(setup, source, "Xsession Cert", null);
            (certBytes, keyBytes) = await manager.BackupCertificateWithPasswordAsync(setup, source, certPwd);
            await DropCertificateAsync(setup, source);
        }

        // Fresh session: the DMK is not auto-open here. The operator must open it first.
        await using var fresh = await fixture.CreateConnectionAsync();
        await manager.OpenMasterKeyAsync(fresh, dmkPwd);
        var act = async () => await manager.RestoreCertificateWithPasswordAsync(fresh, target, certBytes, keyBytes, certPwd);
        await act();
        Assert.True((await manager.CertificateExistsAsync(fresh, target)));
    }

    // The operator never drops a TDE certificate (the manager no longer can); the tests
    // drop their own fixtures.
    private static async Task DropCertificateAsync(Microsoft.Data.SqlClient.SqlConnection connection, string name)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DROP CERTIFICATE {SqlQuoting.QuoteIdentifier(name)}";
        await cmd.ExecuteNonQueryAsync();
    }
}
