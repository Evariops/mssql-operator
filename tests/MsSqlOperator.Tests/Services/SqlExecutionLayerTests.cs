using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Services;

/// <summary>Profiles, error taxonomy, execution helper.</summary>
public class SqlExecutionLayerTests
{
    [Theory]
    [InlineData(1222, SqlErrorKind.LockTimeout)]
    [InlineData(1205, SqlErrorKind.Deadlock)]
    [InlineData(-2, SqlErrorKind.CommandTimeout)]
    [InlineData(18456, SqlErrorKind.LoginFailed)]
    [InlineData(229, SqlErrorKind.PermissionDenied)]
    [InlineData(15025, SqlErrorKind.AlreadyExists)]
    [InlineData(15151, SqlErrorKind.NotFound)]
    [InlineData(976, SqlErrorKind.AgUnavailable)]
    [InlineData(40613, SqlErrorKind.Transient)]
    [InlineData(50000, SqlErrorKind.Other)]
    public void Classify_ByNumber(int number, SqlErrorKind kind)
    {
        Assert.Equal(kind, SqlErrors.Classify(number));
        Assert.Equal(kind, SqlErrors.Classify(SqlExceptions.WithNumbers(number)));
    }

    [Theory]
    [InlineData(-2, true)]
    [InlineData(1205, true)]
    [InlineData(4060, true)]
    [InlineData(10054, true)]
    [InlineData(11001, true)]
    [InlineData(0, false)] // a command cancelled by its caller
    [InlineData(1222, false)] // a lock timeout is retried only by an idempotent operation (SqlExecution)
    [InlineData(18456, false)]
    public void TransientSqlErrors_KeepsItsFormerSet(int number, bool transient)
        => Assert.Equal(transient, TransientSqlErrors.IsTransient(SqlExceptions.WithNumbers(number)));

    [Fact]
    public void ConnectionString_NamesTheOperatorAndItsComponent()
    {
        var factory = new SqlConnectionFactory(Options.Create(new SqlConnectionOptions()));

        var builder = new SqlConnectionStringBuilder(factory.BuildConnectionString("h", 1433, "pw", component: "SqlUserController"));

        Assert.Equal("mssql-operator/SqlUserController", builder.ApplicationName);
        Assert.Equal("SqlAvailabilityGroupController", SqlConnectionFactory.ComponentOf("/src/Controllers/SqlAvailabilityGroupController.cs"));
    }

    [Fact]
    public void DdlProfile_FailsFastOnLocksAndLosesDeadlocks()
    {
        var ddl = SqlProfileSettings.For(SqlProfile.Ddl, new SqlConnectionOptions());

        Assert.Equal((5, 2, 30), (ddl.ConnectTimeoutSeconds, ddl.OpenRetries, ddl.CommandTimeoutSeconds));
        Assert.Contains("LOCK_TIMEOUT 3000", ddl.SessionBatch);
        Assert.Contains("DEADLOCK_PRIORITY LOW", ddl.SessionBatch);
        Assert.Contains("XACT_ABORT ON", ddl.SessionBatch);
        Assert.Null(SqlProfileSettings.For(SqlProfile.Probe, new SqlConnectionOptions()).SessionBatch);
    }

    [Fact]
    public void Probe_AlwaysTriesTheNetwork()
    {
        // SqlClient answers the opens that follow a failed one from its cache, for up to a minute.
        var factory = new SqlConnectionFactory(Options.Create(new SqlConnectionOptions()));
        var options = new SqlConnectionOptions();

        foreach (var settings in (SqlProfileSettings[])[SqlProfileSettings.For(SqlProfile.Probe, options), SqlProfileSettings.ProbeThenAct])
        {
            var probe = new SqlConnectionStringBuilder(factory.ConnectionStringFor("h", 1433, "pw", settings));
            Assert.Equal(PoolBlockingPeriod.NeverBlock, probe.PoolBlockingPeriod);
            Assert.Equal((3, 0), (probe.ConnectTimeout, probe.ConnectRetryCount));
        }

        // The other profiles keep the circuit breaker: their timeouts are long.
        var hadr = new SqlConnectionStringBuilder(factory.ConnectionStringFor("h", 1433, "pw", SqlProfileSettings.For(SqlProfile.Hadr, options)));
        Assert.Equal(PoolBlockingPeriod.Auto, hadr.PoolBlockingPeriod);
    }

    [Fact]
    public void AFamilySharesOnePool_WhateverTheComponent()
    {
        var factory = new SqlConnectionFactory(Options.Create(new SqlConnectionOptions()));
        var ddl = SqlProfileSettings.For(SqlProfile.Ddl, new SqlConnectionOptions());

        var first = factory.ConnectionStringFor("h", 1433, "pw", ddl);

        Assert.Same(first, factory.ConnectionStringFor("h", 1433, "pw", ddl));
        Assert.Equal("mssql-operator/ddl", new SqlConnectionStringBuilder(first).ApplicationName);
        Assert.NotEqual(first, factory.ConnectionStringFor("h", 1433, "rotated", ddl));
        Assert.NotEqual(first, factory.ConnectionStringFor("h", 1433, "pw", ddl, user: "mssqlop_proc_deployer"));
    }

    [Fact]
    public void FirstBatch_NamesTheComponentAndSetsTheSession()
    {
        var batch = SqlConnectionFactory.FirstBatch(SqlProfileSettings.For(SqlProfile.Ddl, new SqlConnectionOptions()), "SqlUserController");

        Assert.StartsWith("SET CONTEXT_INFO 0x" + Convert.ToHexString("SqlUserController"u8) + "; ", batch, StringComparison.Ordinal);
        Assert.EndsWith(SqlProfileSettings.DdlSession, batch, StringComparison.Ordinal);
    }

    [Fact]
    public void Retries_AreForTheBlips_NotForASilentServer()
    {
        var options = new SqlConnectionOptions();
        var factory = new SqlConnectionFactory(Options.Create(options));
        var byDefault = SqlProfileSettings.For(SqlProfile.Default, options);

        // Refused at once: the four retries.
        Assert.NotNull(factory.RetryDelay(byDefault, 4, TimeSpan.FromSeconds(6)));
        Assert.Null(factory.RetryDelay(byDefault, 5, TimeSpan.FromSeconds(6)));
        // 30 s without an answer: a second attempt could not end within the budget.
        Assert.Null(factory.RetryDelay(byDefault, 1, TimeSpan.FromSeconds(30)));
        // The HADR profile keeps its one retry after a full timeout.
        Assert.NotNull(factory.RetryDelay(SqlProfileSettings.For(SqlProfile.Hadr, options), 1, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task ACutConnection_IsTransient()
    {
        // On Linux it carries the number 0, unlike the Windows errors of the table.
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        var port = ((System.Net.IPEndPoint)server.LocalEndpoint).Port;
        var accepting = Task.Run(async () => (await server.AcceptTcpClientAsync(TestContext.Current.CancellationToken)).Close(), TestContext.Current.CancellationToken);
        var factory = new SqlConnectionFactory(Options.Create(new SqlConnectionOptions()));

        var error = await Assert.ThrowsAsync<SqlException>(() =>
            factory.OpenAsync("127.0.0.1", port, "pw", SqlProfile.Probe, ct: TestContext.Current.CancellationToken));
        await accepting;

        Assert.True(TransientSqlErrors.IsTransient(error));
    }

    [Fact]
    public async Task RunAsync_SqlErrorAfterTheCallerCancelled_IsACancellation()
    {
        // SqlClient reports a cancelled command as a SqlException; counted as a failure, it became a
        // business error (event, condition) for what was a shutdown or a leadership loss.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SqlExecution.RunAsync(_ => Task.FromException(SqlExceptions.WithNumbers(0)), cts.Token));
    }

    [Fact]
    public async Task RunAsync_LockTimeout_RetriedOnlyWhenIdempotent()
    {
        var calls = 0;
        Task Op(CancellationToken _) => ++calls < 2 ? Task.FromException(SqlExceptions.WithNumbers(1222)) : Task.CompletedTask;

        await SqlExecution.RunAsync(Op, CancellationToken.None, idempotent: true);
        Assert.Equal(2, calls);

        calls = 0;
        await Assert.ThrowsAsync<SqlException>(() => SqlExecution.RunAsync(Op, CancellationToken.None));
        Assert.Equal(1, calls);
    }
}
