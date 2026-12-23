using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Tests.Services;

/// <summary>Grants removed from the spec are revoked, others' grants never.</summary>
public class GrantLedgerTests
{
    [Fact]
    public void Stale_IsWhatWasGrantedAndIsNoLongerWanted()
    {
        var ledger = GrantLedger.For(
            ["SqlInstance/a|srole|dbcreator", "SqlInstance/a|srole|bulkadmin", "SqlInstance/b|srole|sysadmin"],
            "SqlInstance/a");

        Assert.Equal(["bulkadmin"], ledger.Stale(GrantLedger.ServerRole, ["DBCREATOR"]));
    }

    [Fact]
    public void Merge_ReplacesOnlyThisTarget_Sorted()
    {
        var entries = new List<string> { "SqlInstance/b|srole|sysadmin", "SqlInstance/a|srole|bulkadmin" };
        var ledger = GrantLedger.For(entries, "SqlInstance/a");
        ledger.Replace(GrantLedger.ServerRole, ["dbcreator"]);
        ledger.SetDatabase("App", DatabaseGrants.Of(false, ["db_datareader"], []));

        Assert.Equal(
            [
                """SqlInstance/a|dgrants|{"user":false,"roles":["db_datareader"],"schema":[],"databases":["App"]}""",
                "SqlInstance/a|srole|dbcreator", "SqlInstance/b|srole|sysadmin",
            ],
            ledger.Merge(entries));
    }

    [Fact]
    public void Merge_DatabasesWithTheSameGrants_ShareOneEntry_AndReadBackTheSame()
    {
        var ledger = GrantLedger.For(null, "SqlInstance/a");
        for (var i = 0; i < 200; i++)
            ledger.SetDatabase($"tenant_{i:000}", DatabaseGrants.Of(true, ["db_datawriter", "db_datareader"], ["dbo|SELECT", "dbo|EXECUTE"]));
        ledger.SetDatabase("we|ird", DatabaseGrants.Of(false, ["db_owner"], []));

        var entries = ledger.Merge(null)!;
        Assert.Equal(2, entries.Count);
        Assert.InRange(entries.Sum(e => e.Length), 0, 4000);

        var read = GrantLedger.For(entries, "SqlInstance/a");
        Assert.Equal(201, read.Databases.Count);
        Assert.Equal(ledger.InDatabase("tenant_199").ToJson(), read.InDatabase("tenant_199").ToJson());
        Assert.Equal(["db_owner"], read.InDatabase("we|ird").Roles);
        Assert.Equal(entries, read.Merge(entries));
    }

    [Fact]
    public void EntriesOfAnEarlierVersion_AreRead_AndRewrittenInTheCurrentFormat()
    {
        var entries = new List<string>
        {
            "SqlInstance/a|dbrecords|1", "SqlInstance/a|drole|App|db_datareader", "SqlInstance/a|duser|App",
            "SqlInstance/a|schema|App|dbo|SELECT", "SqlInstance/a|srole|dbcreator",
        };

        var ledger = GrantLedger.For(entries, "SqlInstance/a");

        Assert.True(ledger.DatabaseRecordsRead);
        Assert.Equal("""{"user":true,"roles":["db_datareader"],"schema":["dbo|SELECT"]}""", ledger.InDatabase("App").ToJson());
        Assert.Equal(
            [
                "SqlInstance/a|dbrecords|2",
                """SqlInstance/a|dgrants|{"user":true,"roles":["db_datareader"],"schema":["dbo|SELECT"],"databases":["App"]}""",
                "SqlInstance/a|srole|dbcreator",
            ],
            ledger.Merge(entries));
    }

    [Fact]
    public void AfterADowngrade_TheEntriesOfTheEarlierVersionWin()
    {
        // It kept the entry it does not know, rebuilt its own from the database users, and went on.
        var ledger = GrantLedger.For(
            [
                "SqlInstance/a|dbrecords|1", "SqlInstance/a|dbrecords|2", "SqlInstance/a|drole|App|db_datareader",
                """SqlInstance/a|dgrants|{"user":true,"roles":["db_owner"],"schema":[],"databases":["App","Old"]}""",
            ],
            "SqlInstance/a");

        Assert.Equal(["App"], ledger.Databases);
        Assert.Equal(["db_datareader"], ledger.InDatabase("App").Roles);
    }

    [Fact]
    public void Split_ReadsFromTheRight()
    {
        Assert.Equal(("we|ird", "role"), GrantLedger.Split2("we|ird|role"));
        Assert.Equal(("db", "sales", "SELECT"), GrantLedger.Split3("db|sales|SELECT"));
    }
}
