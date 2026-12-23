using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.IntegrationTests;

[Collection(SqlServerCollection.Name)]
public class SqlAgentManagerTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task NewJob_WithDefaultCategory_IsCreated_AndReadBack()
    {
        // Regression: the default job category was passed as "Uncategorized (Local)" without
        // the square brackets that are part of the real category name, so sp_add_job failed
        // with "The specified @category_name (...) does not exist." A null/empty category must
        // resolve to the built-in "[Uncategorized (Local)]" and create the job.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlAgentManager();
        var jobName = $"test_job_{Guid.NewGuid():N}"[..28];
        Assert.Null(await manager.GetJobAsync(connection, jobName));
        Assert.Null(await manager.GetJobStatusAsync(connection, jobName));

        await manager.ReplaceJobDefinitionAsync(connection, new JobDefinition(jobName, "regression", true, null, null,
            [Step("first", 1), Step("second", 2)], [], null));

        Assert.NotNull(await manager.GetJobIdAsync(connection, jobName));
        Assert.Equal(new AgentJobState("regression", Enabled: true, StepCount: 2), await manager.GetJobAsync(connection, jobName));
        // It never ran: no date, and no status either.
        var status = await manager.GetJobStatusAsync(connection, jobName);
        Assert.NotNull(status);
        Assert.Null(status.Value.lastRun);
        Assert.Null(status.Value.lastStatus);

        await manager.DeleteJobAsync(connection, jobName);
        Assert.Null(await manager.GetJobAsync(connection, jobName));
    }

    [Fact]
    public async Task JobStatus_SaysWhenTheJobLastRan()
    {
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlAgentManager();
        var jobName = $"test_job_{Guid.NewGuid():N}"[..28];
        await manager.ReplaceJobDefinitionAsync(connection, new JobDefinition(jobName, "history", true, null, null, [Step("first", 1)], [], null));
        // What the Agent records at the end of a run.
        await ScalarAsync(connection, """
            INSERT msdb.dbo.sysjobhistory (job_id, step_id, step_name, sql_message_id, sql_severity, message, run_status, run_date, run_time,
                run_duration, operator_id_emailed, operator_id_netsent, operator_id_paged, retries_attempted, server)
            SELECT job_id, 0, N'(Job outcome)', 0, 0, N'', r.run_status, r.run_date, r.run_time, 0, 0, 0, 0, 0, @@SERVERNAME
            FROM msdb.dbo.sysjobs CROSS JOIN (VALUES (0, 20261130, 235959), (1, 20261201, 30507)) r(run_status, run_date, run_time)
            WHERE name = @job
            """, jobName);

        var status = await manager.GetJobStatusAsync(connection, jobName);

        Assert.Equal(new DateTime(2026, 12, 1, 3, 5, 7), status?.lastRun);
        Assert.Equal("Succeeded", status?.lastStatus);
        await manager.DeleteJobAsync(connection, jobName);
    }

    [Fact]
    public async Task NewJob_WithCustomCategory_CreatesCategoryThenJob()
    {
        // A previously unknown custom category must be created on demand rather than failing.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlAgentManager();
        var jobName = $"test_job_{Guid.NewGuid():N}"[..28];
        var category = $"cat_{Guid.NewGuid():N}"[..20];

        await manager.ReplaceJobDefinitionAsync(connection, new JobDefinition(jobName, "regression", true, category, null, [Step("first", 1)], [], null));

        Assert.Equal(category, await ScalarAsync(connection,
            "SELECT c.name FROM msdb.dbo.sysjobs j JOIN msdb.dbo.syscategories c ON c.category_id = j.category_id WHERE j.name = @job", jobName));
        await manager.DeleteJobAsync(connection, jobName);
    }

    private static JobStepDefinition Step(string name, int id, string subsystem = "TSQL")
        => new(name, id, subsystem, "master", "SELECT 1", "QuitWithSuccess", "QuitWithFailure", 0, 0);

    private static JobScheduleDefinition Daily(string name) => new(name, true, 4, 1, 0, 1, 0, 30000, null);

    private static async Task<object?> ScalarAsync(Microsoft.Data.SqlClient.SqlConnection connection, string sql, string job)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@job", job);
        return await cmd.ExecuteScalarAsync();
    }

    [Fact]
    public async Task ReplaceJobDefinition_ErrorMidway_LeavesThePreviousDefinitionIntactAndActive()
    {
        // An invalid step in
        // the middle of the replacement rolls the whole replacement back.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlAgentManager();
        var jobName = $"p007_job_{Guid.NewGuid():N}"[..28];
        await manager.ReplaceJobDefinitionAsync(connection, new JobDefinition(jobName, "v1 [mssqlop:1111111111111111]", true,
            null, null, [Step("first", 1)], [Daily($"{jobName}_daily")], null));

        await Assert.ThrowsAnyAsync<Microsoft.Data.SqlClient.SqlException>(() => manager.ReplaceJobDefinitionAsync(connection,
            new JobDefinition(jobName, "v2 [mssqlop:2222222222222222]", true, null, null,
                [Step("first", 1), Step("broken", 2, subsystem: "NoSuchSubsystem")], [], null)));

        Assert.Equal(new AgentJobState("v1 [mssqlop:1111111111111111]", Enabled: true, StepCount: 1), await manager.GetJobAsync(connection, jobName));
        Assert.Equal(1, await ScalarAsync(connection,
            "SELECT COUNT(*) FROM msdb.dbo.sysjobschedules js JOIN msdb.dbo.sysjobs j ON j.job_id = js.job_id WHERE j.name = @job", jobName));
        await manager.DeleteJobAsync(connection, jobName);
    }

    [Fact]
    public async Task ReplaceJobDefinition_ScheduleSharedWithAnotherJob_Survives()
    {
        // sp_delete_schedule @force_delete = 1 deleted a schedule another job used too.
        await using var connection = await fixture.CreateConnectionAsync();
        var manager = new SqlAgentManager();
        var jobName = $"p007_own_{Guid.NewGuid():N}"[..28];
        var otherJob = $"p007_oth_{Guid.NewGuid():N}"[..28];
        var schedule = $"{jobName}_daily";
        await manager.ReplaceJobDefinitionAsync(connection, new JobDefinition(jobName, "v1 [mssqlop:1111111111111111]", true,
            null, null, [Step("first", 1)], [Daily(schedule)], null));
        await manager.ReplaceJobDefinitionAsync(connection, new JobDefinition(otherJob, "other", true, null, null, [Step("first", 1)], [], null));
        await ScalarAsync(connection, $"EXEC msdb.dbo.sp_attach_schedule @job_name = @job, @schedule_name = N'{schedule}'", otherJob);

        await manager.ReplaceJobDefinitionAsync(connection, new JobDefinition(jobName, "v2 [mssqlop:2222222222222222]", true,
            null, null, [Step("first", 1)], [], null));

        Assert.Equal(1, await ScalarAsync(connection,
            "SELECT COUNT(*) FROM msdb.dbo.sysjobschedules js JOIN msdb.dbo.sysjobs j ON j.job_id = js.job_id WHERE j.name = @job", otherJob));
        await manager.DeleteJobAsync(connection, jobName);
        await manager.DeleteJobAsync(connection, otherJob);
    }
}
