using Microsoft.Data.SqlClient;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

/// <summary>What <see cref="DatabaseMailManager"/> reads back from msdb is what it wrote: a second pass
/// writes nothing, and each field that differs is written.</summary>
[Collection(SqlServerCollection.Name)]
public class DatabaseMailManagerTests(SqlServerFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Suffix = Guid.NewGuid().ToString("N")[..8];

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql, string name)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@name", name);
        return await cmd.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task Accounts_AreWrittenOnlyWhenTheyDiffer()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new DatabaseMailManager();
        var account = new MailAccountSpec
        {
            Name = $"acc-{Suffix}",
            EmailAddress = "ops@example.com",
            Smtp = new SmtpSpec { Server = "smtp.example.com", Username = "relay" },
            Profiles = [$"second-{Suffix}"],
        };
        var mail = new DatabaseMailSpec
        {
            Enabled = true,
            Profiles = [new MailProfileSpec { Name = $"first-{Suffix}", Default = true }, new MailProfileSpec { Name = $"second-{Suffix}", Description = "second" }],
            Accounts = [account, new MailAccountSpec { Name = $"open-{Suffix}", EmailAddress = "o@example.com", Smtp = new SmtpSpec { Server = "smtp.example.com" } }],
        };
        var passwords = new Dictionary<string, string?> { [account.Name] = "one", [$"open-{Suffix}"] = null };
        Task<bool> ConfigureAsync(DatabaseMailManager? with = null) => (with ?? manager).ConfigureAsync(connection, mail, null, passwords, Ct);
        Task<object?> CredentialAsync() => ScalarAsync(connection,
            "SELECT CONCAT(s.credential_id, ' ', c.modify_date) FROM msdb.dbo.sysmail_account a JOIN msdb.dbo.sysmail_server s ON s.account_id = a.account_id LEFT JOIN sys.credentials c ON c.credential_id = s.credential_id WHERE a.name = @name", account.Name);

        Assert.True(await ConfigureAsync());
        Assert.False(await ConfigureAsync());

        // Each field in turn, and what the server then says of it.
        foreach (var change in (Action[])[
            () => account.Description = "relay of the operations", () => account.EmailAddress = "dba@example.com", () => account.DisplayName = "DBA",
            () => account.ReplyTo = "noreply@example.com", () => account.Smtp.Server = "smtp2.example.com", () => account.Smtp.Port = 25,
            () => account.Smtp.UseSsl = false, () => account.Smtp.Username = "relay2", () => account.Profiles!.Add($"first-{Suffix}"),
            () => mail.Profiles[1].Default = true, () => mail.Profiles[1].Default = false, () => passwords[account.Name] = "two"])
        {
            change();
            Assert.True(await ConfigureAsync());
            Assert.False(await ConfigureAsync());
        }

        // Another password set on the server is put back, as it was when every pass wrote it.
        // The change shows in the date of the credential: not in the same tick of the server's clock.
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        await using (var byHand = connection.CreateCommand())
        {
            byHand.CommandText = "EXEC msdb.dbo.sysmail_update_account_sp @account_name = @name, @username = N'relay2', @password = N'by hand';";
            byHand.Parameters.AddWithValue("@name", account.Name);
            await byHand.ExecuteNonQueryAsync(Ct);
        }
        Assert.True(await ConfigureAsync());
        Assert.False(await ConfigureAsync());

        // A Secret that cannot be read keeps the credential, even when another field is written.
        var credential = await CredentialAsync();
        passwords.Remove(account.Name);
        account.Smtp.Port = 26;
        Assert.True(await ConfigureAsync());
        Assert.False(await ConfigureAsync());
        Assert.Equal(credential, await CredentialAsync());

        // After a restart of the operator nothing is known of the password: it is written once.
        passwords[account.Name] = "two";
        var restarted = new DatabaseMailManager();
        Assert.True(await ConfigureAsync(restarted));
        Assert.False(await ConfigureAsync(restarted));

        // Without a user the relay is anonymous again.
        account.Smtp.Username = null;
        passwords[account.Name] = null;
        Assert.True(await ConfigureAsync());
        Assert.False(await ConfigureAsync());
        Assert.Equal(" ", await CredentialAsync());
    }

    [Fact]
    public async Task Operators_AreWrittenOnlyWhenTheyDiffer_WithTheirPager()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new DatabaseMailManager();
        var wanted = new AgentOperatorSpec { Name = $"dba-{Suffix}", EmailAddress = "dba@example.com" };
        Task<bool> ConfigureAsync() => manager.ConfigureAsync(connection, null, [wanted], new Dictionary<string, string?>(), Ct);
        Task<object?> PagerAsync() => ScalarAsync(connection,
            "SELECT CONCAT(pager_address, ' ', weekday_pager_start_time, '-', weekday_pager_end_time, ' ', saturday_pager_start_time, '-', saturday_pager_end_time, ' ', pager_days) FROM msdb.dbo.sysoperators WHERE name = @name", wanted.Name);

        Assert.True(await ConfigureAsync());
        Assert.False(await ConfigureAsync());
        Assert.Equal(" 90000-180000 90000-180000 0", await PagerAsync());

        // An operator that is there can only be changed where the Agent is on.
        await SpConfigure.ApplyAsync(connection, new Dictionary<string, int> { ["Agent XPs"] = 1 }, Ct);
        foreach (var change in (Action[])[() => wanted.Enabled = !wanted.Enabled, () => wanted.EmailAddress = "oncall@example.com", () => wanted.PagerAddress = "pager@example.com"])
        {
            change();
            Assert.True(await ConfigureAsync());
            Assert.False(await ConfigureAsync());
        }

        (wanted.WeekdayPagerStartTime, wanted.WeekdayPagerEndTime) = ("83000", "18:00");
        Assert.True(await ConfigureAsync());
        Assert.False(await ConfigureAsync());
        Assert.Equal("pager@example.com 83000-180000 90000-180000 62", await PagerAsync()); // Saturday hours are those of msdb, and that day is off

        (wanted.SaturdayPagerStartTime, wanted.SaturdayPagerEndTime) = ("100000", "12:00:00");
        Assert.True(await ConfigureAsync());
        Assert.False(await ConfigureAsync());
        Assert.Equal("pager@example.com 83000-180000 100000-120000 126", await PagerAsync());

        wanted.WeekdayPagerStartTime = "25:00";
        await Assert.ThrowsAsync<InvalidOperationException>(ConfigureAsync);
    }
}
