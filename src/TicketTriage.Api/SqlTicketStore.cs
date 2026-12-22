using System.Data;
using Microsoft.Data.SqlClient;

namespace TicketTriage;

internal sealed class SqlTicketStore(string connectionString) : ITicketStore
{
    public async Task AddAsync(Ticket ticket, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO dbo.Tickets (Id, Title, Description, CreatedAt)
            VALUES (@Id, @Title, @Description, @CreatedAt);
            """;
        command.Parameters.Add("@Id", SqlDbType.UniqueIdentifier).Value = ticket.Id;
        command.Parameters.Add("@Title", SqlDbType.NVarChar, 160).Value = ticket.Title;
        command.Parameters.Add("@Description", SqlDbType.NVarChar, 4000).Value = ticket.Description;
        command.Parameters.Add("@CreatedAt", SqlDbType.DateTimeOffset).Value = ticket.CreatedAt;
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<Ticket?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Title, Description, CreatedAt, Category, Priority, Reason, ClassificationSource
            FROM dbo.Tickets
            WHERE Id = @Id;
            """;
        command.Parameters.Add("@Id", SqlDbType.UniqueIdentifier).Value = id;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
        if (!await reader.ReadAsync(ct))
            return null;

        var classification = await reader.IsDBNullAsync(4, ct) ? null :
            new Classification(reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7));
        return new Ticket(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3), classification);
    }

    public async Task SaveClassificationAsync(Guid id, Classification classification, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.Tickets
            SET Category = @Category, Priority = @Priority, Reason = @Reason, ClassificationSource = @Source
            WHERE Id = @Id AND Category IS NULL;
            """;
        command.Parameters.Add("@Id", SqlDbType.UniqueIdentifier).Value = id;
        command.Parameters.Add("@Category", SqlDbType.VarChar, 20).Value = classification.Category;
        command.Parameters.Add("@Priority", SqlDbType.VarChar, 10).Value = classification.Priority;
        command.Parameters.Add("@Reason", SqlDbType.NVarChar, 240).Value = classification.Reason;
        command.Parameters.Add("@Source", SqlDbType.VarChar, 10).Value = classification.Source;
        await command.ExecuteNonQueryAsync(ct);
    }
}
