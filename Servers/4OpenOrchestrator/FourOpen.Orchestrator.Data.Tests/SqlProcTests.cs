using System.Data;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FourOpen.Orchestrator.Data.Tests;

public class SqlProcTests
{
    [Fact]
    public void ProcedureAndParameterNamesCannotChangeStatementStructure()
    {
        using var connection = new SqlConnection();
        const string login = "O'Brien; -- test";
        using var command = SqlProc.Build(connection, "TOPLogin", SqlProc.Ret(),
            [SqlProc.In("@untrusted name", SqlDbType.VarChar, login, 50), SqlProc.In("@pw", SqlDbType.VarChar, "a'b", 50)]);
        Assert.Equal("EXEC @__ret = dbo.[TOPLogin] @p0, @p1", command.CommandText);
        Assert.Equal(login, command.Parameters["@p0"].Value);
        Assert.Equal(50, command.Parameters["@p1"].Size);
        Assert.Throws<ArgumentException>(() => SqlProc.Build(connection, "TOPLogin] --", null, []));
    }
}
