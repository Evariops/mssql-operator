using System.Data;
using Microsoft.Data.SqlClient;

namespace MsSqlOperator.Services.SqlServer;

/// <summary>
/// String parameters with a declared size. AddWithValue declares <c>nvarchar(length of the value)</c>,
/// so SQL Server compiles and caches one plan per length of the names it is given.
/// </summary>
internal static class SqlParameters
{
    /// <summary>A name of an object, a login, a database… (<c>sysname</c>).</summary>
    public static void AddSysname(this SqlCommand command, string parameter, string value)
        => command.AddText(parameter, value, 128);

    /// <summary>Text up to <paramref name="size"/> characters. A longer value keeps its length: SqlClient
    /// would cut it silently, and a name cut short may be the name of something else.</summary>
    public static void AddText(this SqlCommand command, string parameter, string? value, int size)
        => command.Parameters.Add(parameter, SqlDbType.NVarChar, Math.Max(size, value?.Length ?? 0)).Value = (object?)value ?? DBNull.Value;

    /// <summary>Text of any length (<c>nvarchar(max)</c>).</summary>
    public static void AddMaxText(this SqlCommand command, string parameter, string value)
        => command.Parameters.Add(parameter, SqlDbType.NVarChar, -1).Value = value;
}
