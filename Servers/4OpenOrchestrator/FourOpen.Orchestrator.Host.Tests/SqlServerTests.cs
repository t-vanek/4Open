using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class SqlServerTests
{
    private static ControlDb Database(string connection) => new(new DbContextOptionsBuilder<ControlDb>()
        .UseSqlServer(connection).Options);

    [Fact]
    public void SqlServerLoginUsesOneTypedParameterAndNoPassword()
    {
        using var db = Database("Server=localhost;Database=unopened;Integrated Security=true");
        const string input = "O'Brien; -- test";
        using var cmd = Accounts.Lookup(db, input).CreateDbCommand();
        Assert.Equal("EXEC dbo.TOPLoginV2 @Login", cmd.CommandText.Trim());
        var login = Assert.IsType<SqlParameter>(Assert.Single(cmd.Parameters.Cast<object>()));
        Assert.Equal(SqlDbType.NVarChar, login.SqlDbType);
        Assert.Equal(50, login.Size);
        Assert.Equal(input, login.Value);
        Assert.DoesNotContain("EXEC", Accounts.Procedure, StringComparison.OrdinalIgnoreCase);
        var ddl = db.Database.GenerateCreateScript();
        Assert.Contains("CREATE TABLE [Operators]", ddl);
        Assert.Contains("CREATE UNIQUE INDEX [IX_Operators_Login]", ddl);
    }

    [SqlServerFact]
    public async Task InstalledProcedureTreatsSpecialCharactersAsData()
    {
        await using var db = Database(Environment.GetEnvironmentVariable("TCONTROL_TEST_STATE")!);
        Assert.Empty(await Accounts.Lookup(db, "nonexistent' -- test").ToListAsync());
    }

    private sealed class SqlServerFactAttribute : FactAttribute
    {
        public SqlServerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TCONTROL_TEST_STATE")))
                Skip = "TCONTROL_TEST_STATE is not configured.";
        }
    }
}
