using System.Data.Common;
using Respawn;
using Respawn.Graph;

namespace Vulthil.xUnit.Fixtures;

/// <summary>
/// Finds the foreign keys that make a reset damage a table it must keep. Without this check the result depends on the
/// database, and most of the time no error shows it: PostgreSQL also empties the table that is kept, SQL Server applies
/// the delete rule of the foreign key or refuses the delete, and MySQL leaves rows that point to nothing.
/// </summary>
internal static class KeptTableForeignKeys
{
    /// <summary>
    /// Throws when a table that a reset with <paramref name="options"/> keeps has a foreign key to a table that the reset
    /// empties.
    /// </summary>
    /// <param name="connection">An open connection to the database of the reset.</param>
    /// <param name="options">The options of the reset, with an adapter.</param>
    /// <param name="cancellationToken">A token to observe for cancellation.</param>
    /// <returns>A task that completes when the foreign keys are checked.</returns>
    /// <exception cref="InvalidOperationException">A kept table has a foreign key to a table that the reset empties.</exception>
    public static async Task ThrowOnForeignKeyToResetTableAsync(DbConnection connection, RespawnerOptions options, CancellationToken cancellationToken)
    {
        var adapter = options.DbAdapter
            ?? throw new ArgumentException("The options have no database adapter.", nameof(options));

        var resetTables = (await QueryAsync(connection, adapter.BuildTableCommandText(options), reader => ReadTable(reader, 0), cancellationToken).ConfigureAwait(false)).ToHashSet();
        var foreignKeys = await QueryAsync(
            connection,
            adapter.BuildRelationshipCommandText(new RespawnerOptions { SchemasToInclude = options.SchemasToInclude }),
            reader => new Relationship(ReadTable(reader, 0), ReadTable(reader, 2), reader.GetString(4)),
            cancellationToken).ConfigureAwait(false);

        // The query for PostgreSQL finds foreign keys by name only. When two tables have a key with the same name, each key
        // comes back once for every table that the two keys point to, and only one of those tables is the real one. So a
        // key is a problem for sure only when the reset empties all of them.
        var conflicts = foreignKeys
            .Where(foreignKey => !resetTables.Contains(foreignKey.ParentTable))
            .GroupBy(foreignKey => (foreignKey.ParentTable, foreignKey.Name))
            .Where(candidates => candidates.All(foreignKey => resetTables.Contains(foreignKey.ReferencedTable)))
            .Select(candidates => candidates.First())
            .Select(foreignKey => $"'{foreignKey.ParentTable}' has the foreign key '{foreignKey.Name}' to '{foreignKey.ReferencedTable}'")
            .ToList();

        if (conflicts.Count > 0)
        {
            throw new InvalidOperationException(
                "The database reset keeps a table that points to a table it empties, so the kept rows would be deleted or would point to missing rows: " +
                $"{string.Join("; ", conflicts)}. Add the other table to TablesToKeep too, or remove the kept table from it.");
        }
    }

    private static Table ReadTable(DbDataReader reader, int ordinal) =>
        new(reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal), reader.GetString(ordinal + 1));

    private static async Task<List<TRow>> QueryAsync<TRow>(DbConnection connection, string commandText, Func<DbDataReader, TRow> read, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using var commandDisposer = command.ConfigureAwait(false);
#pragma warning disable CA2100 // Respawn builds the query from the names of tables and schemas, which cannot be parameters.
        command.CommandText = commandText;
#pragma warning restore CA2100

        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var readerDisposer = reader.ConfigureAwait(false);

        var rows = new List<TRow>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(read(reader));
        }

        return rows;
    }
}
