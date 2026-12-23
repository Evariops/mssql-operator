using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.Kubernetes;

namespace MsSqlOperator.Services.SqlServer;

public class DatabaseMailManager : IDatabaseMailManager
{
    /// <summary>The credentials last written, per server and account: their digest, and the credential
    /// SQL Server holds for them (id and date of change). SQL Server does not give an SMTP password back:
    /// a rotated Secret is seen from the digest, a change made on the server from the date. Lost with the
    /// process: the accounts are then written once.</summary>
    private readonly ConcurrentDictionary<(string Server, string Account), (string Digest, string? Stored)> _credentials = new();

    /// <summary>The credential of an account, as an SQL expression over sysmail_server s and sys.credentials c.</summary>
    private const string StoredCredential = "CAST(s.credential_id AS nvarchar(20)) + N' ' + CONVERT(nvarchar(30), c.modify_date, 126)";

    private sealed record Account(string? Description, string? Email, string? DisplayName, string? ReplyTo,
        string? Server, int? Port, bool? UseSsl, string? Username, string? StoredCredential);

    private sealed record Operator(bool Enabled, string? Email, string? Pager,
        int WeekdayStart, int WeekdayEnd, int SaturdayStart, int SaturdayEnd, int PagerDays);

    private sealed class State
    {
        /// <summary>The profiles, and whether each is the default one of everyone.</summary>
        public Dictionary<string, bool> Profiles { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Account> Accounts { get; } = new(StringComparer.Ordinal);
        public HashSet<(string Profile, string Account)> Associations { get; } = [];
        public Dictionary<string, Operator> Operators { get; } = new(StringComparer.Ordinal);
    }

    public async Task<bool> ConfigureAsync(SqlConnection connection, DatabaseMailSpec? mail, IReadOnlyCollection<AgentOperatorSpec>? operators,
        IReadOnlyDictionary<string, string?> smtpPasswords, CancellationToken ct = default)
    {
        if (mail is null && operators is null)
            return false;
        // The names are compared as they are spelled. On a server that ignores the case, a name written
        // differently is not found here: the statements below find it, and update it at every pass.
        var state = await ReadStateAsync(connection, ct);
        var changed = false;

        // A server has one default profile: the last one the spec asks for.
        var defaultProfile = mail?.Profiles?.LastOrDefault(p => p.Default);
        foreach (var profile in mail?.Profiles ?? [])
        {
            if (state.Profiles.TryGetValue(profile.Name, out var isDefault) && (isDefault || profile != defaultProfile))
                continue;
            await WriteProfileAsync(connection, profile, isDefault: profile == defaultProfile, ct);
            changed = true;
        }

        foreach (var account in mail?.Accounts ?? [])
        {
            var key = (connection.DataSource, account.Name);
            var readable = smtpPasswords.TryGetValue(account.Name, out var password);
            var digest = TargetProgress.Fingerprint(account.Smtp.Username, password);
            var current = state.Accounts.GetValueOrDefault(account.Name);
            var sameCredentials = !readable || (current?.Username == account.Smtp.Username
                && (account.Smtp.Username is null
                    ? password is null
                    : _credentials.TryGetValue(key, out var written) && written == (digest, current?.StoredCredential)));
            if (current is null || !sameCredentials || !SameAccount(current, account))
            {
                var stored = await WriteAccountAsync(connection, account, password, keepCredentials: !readable, ct);
                if (readable)
                    _credentials[key] = (digest, stored);
                changed = true;
            }

            foreach (var profile in account.Profiles ?? [])
            {
                if (state.Associations.Contains((profile, account.Name)))
                    continue;
                await AssociateAsync(connection, profile, account.Name, ct);
                changed = true;
            }
        }

        foreach (var wanted in operators ?? [])
        {
            var weekday = PagerHours(wanted, "weekday", wanted.WeekdayPagerStartTime, wanted.WeekdayPagerEndTime);
            var saturday = PagerHours(wanted, "saturday", wanted.SaturdayPagerStartTime, wanted.SaturdayPagerEndTime);
            // The hours only count on the days the operator is on duty.
            var days = (weekday is (null, null) ? 0 : MondayToFriday) | (saturday is (null, null) ? 0 : Saturday);
            var current = state.Operators.GetValueOrDefault(wanted.Name);
            if (current is not null && current.Enabled == wanted.Enabled
                && Same(wanted.EmailAddress, current.Email) && Same(wanted.PagerAddress, current.Pager)
                && (weekday.Start ?? current.WeekdayStart) == current.WeekdayStart && (weekday.End ?? current.WeekdayEnd) == current.WeekdayEnd
                && (saturday.Start ?? current.SaturdayStart) == current.SaturdayStart && (saturday.End ?? current.SaturdayEnd) == current.SaturdayEnd
                && (current.PagerDays & days) == days)
                continue;
            await WriteOperatorAsync(connection, wanted, weekday, saturday, days == 0 ? null : days | (current?.PagerDays ?? 0), ct);
            changed = true;
        }
        return changed;
    }

    private const int MondayToFriday = 2 | 4 | 8 | 16 | 32;
    private const int Saturday = 64;

    /// <summary>Whether a field needs no write: the procedures of msdb take null for "as it is".</summary>
    private static bool Same(string? wanted, string? current) => wanted is null || wanted.Trim() == (current ?? "");

    private static bool SameAccount(Account current, MailAccountSpec wanted)
        => Same(wanted.Description, current.Description) && Same(wanted.EmailAddress, current.Email)
           && Same(wanted.DisplayName, current.DisplayName) && Same(wanted.ReplyTo, current.ReplyTo)
           && Same(wanted.Smtp.Server, current.Server) && wanted.Smtp.Port == current.Port && wanted.Smtp.UseSsl == current.UseSsl;

    /// <summary>The hours of a pager as msdb stores them: an integer, HHMMSS, whose leading zeros may be
    /// missing.</summary>
    private static (int? Start, int? End) PagerHours(AgentOperatorSpec wanted, string days, string? start, string? end)
    {
        int? Parse(string field, string? text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text))
                return null;
            return TimeOnly.TryParseExact(text.All(char.IsAsciiDigit) ? text.PadLeft(6, '0') : text, ["HHmmss", "HH:mm:ss", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                ? time.Hour * 10000 + time.Minute * 100 + time.Second
                : throw new InvalidOperationException($"Agent operator {wanted.Name}: {days}Pager{field} is not a time of day (HHmmss): {text}");
        }
        return (Parse("StartTime", start), Parse("EndTime", end));
    }

    private static async Task<State> ReadStateAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.name, CAST(CASE WHEN EXISTS (SELECT 1 FROM msdb.dbo.sysmail_principalprofile d
                                                  WHERE d.profile_id = p.profile_id AND d.principal_sid = 0x00 AND d.is_default = 1) THEN 1 ELSE 0 END AS bit)
            FROM msdb.dbo.sysmail_profile p;

            SELECT a.name, a.description, a.email_address, a.display_name, a.replyto_address, s.servername, s.port, s.enable_ssl, s.username,
                   {StoredCredential}
            FROM msdb.dbo.sysmail_account a
            LEFT JOIN msdb.dbo.sysmail_server s ON s.account_id = a.account_id AND s.servertype = N'SMTP'
            LEFT JOIN sys.credentials c ON c.credential_id = s.credential_id;

            SELECT p.name, a.name
            FROM msdb.dbo.sysmail_profileaccount pa
            JOIN msdb.dbo.sysmail_profile p ON p.profile_id = pa.profile_id
            JOIN msdb.dbo.sysmail_account a ON a.account_id = pa.account_id;

            SELECT name, CAST(enabled AS bit), email_address, pager_address, weekday_pager_start_time, weekday_pager_end_time,
                   saturday_pager_start_time, saturday_pager_end_time, CAST(pager_days AS int)
            FROM msdb.dbo.sysoperators;
            """;
        var state = new State();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

        while (await reader.ReadAsync(ct))
            state.Profiles[reader.GetString(0)] = reader.GetBoolean(1);
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct))
            state.Accounts[reader.GetString(0)] = new Account(Text(1), Text(2), Text(3), Text(4), Text(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.IsDBNull(7) ? null : reader.GetBoolean(7), Text(8), Text(9));
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct))
            state.Associations.Add((reader.GetString(0), reader.GetString(1)));
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct))
            state.Operators[reader.GetString(0)] = new Operator(reader.GetBoolean(1), Text(2), Text(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8));
        return state;
    }

    private static async Task WriteProfileAsync(SqlConnection connection, MailProfileSpec profile, bool isDefault, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM msdb.dbo.sysmail_profile WHERE name = @profileName)
                EXEC msdb.dbo.sysmail_add_profile_sp @profile_name = @profileName, @description = @description;
            IF @isDefault = 1
            BEGIN
                -- Already there for everyone, without being their default: a profile another one replaced.
                IF EXISTS (
                    SELECT 1 FROM msdb.dbo.sysmail_principalprofile pp
                    JOIN msdb.dbo.sysmail_profile p ON p.profile_id = pp.profile_id
                    WHERE p.name = @profileName AND pp.principal_sid = 0x00
                )
                    EXEC msdb.dbo.sysmail_update_principalprofile_sp @principal_name = 'public', @profile_name = @profileName, @is_default = 1;
                ELSE
                    EXEC msdb.dbo.sysmail_add_principalprofile_sp @principal_name = 'public', @profile_name = @profileName, @is_default = 1;
            END
            """;
        cmd.AddSysname("@profileName", profile.Name);
        cmd.AddText("@description", profile.Description, 256);
        cmd.Parameters.Add("@isDefault", SqlDbType.Bit).Value = isDefault;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Returns the credential the server now holds for the account.</summary>
    private static async Task<string?> WriteAccountAsync(SqlConnection connection, MailAccountSpec account, string? password, bool keepCredentials,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            IF NOT EXISTS (SELECT 1 FROM msdb.dbo.sysmail_account WHERE name = @accountName)
                EXEC msdb.dbo.sysmail_add_account_sp
                    @account_name = @accountName, @description = @description,
                    @email_address = @emailAddress, @display_name = @displayName,
                    @replyto_address = @replyTo, @mailserver_name = @smtpServer,
                    @mailserver_type = 'SMTP', @port = @port,
                    @enable_ssl = @useSsl, @username = @username, @password = @password;
            ELSE
                EXEC msdb.dbo.sysmail_update_account_sp
                    @account_name = @accountName, @description = @description, @email_address = @emailAddress,
                    @display_name = @displayName, @replyto_address = @replyTo,
                    @mailserver_name = @smtpServer, @port = @port,
                    @enable_ssl = @useSsl, @username = @username, @password = @password,
                    @no_credential_change = @keepCredentials;
            SELECT {StoredCredential}
            FROM msdb.dbo.sysmail_account a
            JOIN msdb.dbo.sysmail_server s ON s.account_id = a.account_id AND s.servertype = N'SMTP'
            JOIN sys.credentials c ON c.credential_id = s.credential_id
            WHERE a.name = @accountName;
            """;
        cmd.AddSysname("@accountName", account.Name);
        cmd.AddText("@description", account.Description, 256);
        cmd.AddText("@emailAddress", account.EmailAddress, 128);
        cmd.AddText("@displayName", account.DisplayName, 128);
        cmd.AddText("@replyTo", account.ReplyTo, 128);
        cmd.AddSysname("@smtpServer", account.Smtp.Server);
        cmd.Parameters.Add("@port", SqlDbType.Int).Value = account.Smtp.Port;
        cmd.Parameters.Add("@useSsl", SqlDbType.Bit).Value = account.Smtp.UseSsl;
        cmd.AddText("@username", account.Smtp.Username, 128);
        cmd.AddText("@password", password, 128);
        cmd.Parameters.Add("@keepCredentials", SqlDbType.Bit).Value = keepCredentials;
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static async Task AssociateAsync(SqlConnection connection, string profileName, string accountName, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            IF NOT EXISTS (
                SELECT 1 FROM msdb.dbo.sysmail_profileaccount pa
                JOIN msdb.dbo.sysmail_profile p ON p.profile_id = pa.profile_id
                JOIN msdb.dbo.sysmail_account a ON a.account_id = pa.account_id
                WHERE p.name = @profileName AND a.name = @accountName
            )
                EXEC msdb.dbo.sysmail_add_profileaccount_sp @profile_name = @profileName, @account_name = @accountName, @sequence_number = 1;
            """;
        cmd.AddSysname("@profileName", profileName);
        cmd.AddSysname("@accountName", accountName);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task WriteOperatorAsync(SqlConnection connection, AgentOperatorSpec wanted, (int? Start, int? End) weekday,
        (int? Start, int? End) saturday, int? pagerDays, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        // The update needs the Agent XPs, the creation does not. It takes null for "as it is"; the
        // creation has no such meaning, and gets the defaults of msdb.
        cmd.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM msdb.dbo.sysoperators WHERE name = @name)
            BEGIN
                SELECT @weekdayStart = COALESCE(@weekdayStart, 90000), @weekdayEnd = COALESCE(@weekdayEnd, 180000),
                       @saturdayStart = COALESCE(@saturdayStart, 90000), @saturdayEnd = COALESCE(@saturdayEnd, 180000),
                       @pagerDays = COALESCE(@pagerDays, 0);
                EXEC msdb.dbo.sp_add_operator
                    @name = @name, @enabled = @enabled, @email_address = @emailAddress, @pager_address = @pagerAddress,
                    @weekday_pager_start_time = @weekdayStart, @weekday_pager_end_time = @weekdayEnd,
                    @saturday_pager_start_time = @saturdayStart, @saturday_pager_end_time = @saturdayEnd, @pager_days = @pagerDays;
            END
            ELSE
                EXEC msdb.dbo.sp_update_operator
                    @name = @name, @enabled = @enabled, @email_address = @emailAddress, @pager_address = @pagerAddress,
                    @weekday_pager_start_time = @weekdayStart, @weekday_pager_end_time = @weekdayEnd,
                    @saturday_pager_start_time = @saturdayStart, @saturday_pager_end_time = @saturdayEnd, @pager_days = @pagerDays;
            """;
        void AddInt(string parameter, int? value) => cmd.Parameters.Add(parameter, SqlDbType.Int).Value = (object?)value ?? DBNull.Value;
        cmd.AddSysname("@name", wanted.Name);
        cmd.Parameters.Add("@enabled", SqlDbType.TinyInt).Value = wanted.Enabled ? 1 : 0;
        cmd.AddText("@emailAddress", wanted.EmailAddress, 100);
        cmd.AddText("@pagerAddress", wanted.PagerAddress, 100);
        AddInt("@weekdayStart", weekday.Start);
        AddInt("@weekdayEnd", weekday.End);
        AddInt("@saturdayStart", saturday.Start);
        AddInt("@saturdayEnd", saturday.End);
        AddInt("@pagerDays", pagerDays);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
