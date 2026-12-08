using Fundoo.Notes.Application.Interfaces;
using Fundoo.Notes.Domain.Entity;
using Fundoo.Notes.Application.Models;
using Fundoo.Notes.Infrastructure.Data;
using Fundoo.Notes.Infrastructure.Resilience;      // NEW
using Npgsql;

namespace Fundoo.Notes.Infrastructure.Repositories
{
    public class LabelsRepository : ILabelsRepository
    {
        private readonly NotesDbConnectionFactory _connectionFactory;
        private readonly DbResiliencePolicies _policies;                      // NEW

        public LabelsRepository(NotesDbConnectionFactory connectionFactory, DbResiliencePolicies policies)   // CHANGED
        {
            _connectionFactory = connectionFactory;
            _policies = policies;
        }

        // CREATE -> NoRetry
        public async Task<Label> CreateAsync(Label label, CancellationToken cancellationToken = default)
        {
            label.Id = Guid.NewGuid();      // MOVED: wrap se pehle, taaki id sirf ek baar bane

            return await _policies.NoRetry.ExecuteAsync(async token =>
            {
                await using var connection = _connectionFactory.CreateConnection();
                await connection.OpenAsync(token);

                const string sql = """
                    INSERT INTO labels (id, user_id, name)
                    VALUES (@id, @userId, @name)
                    RETURNING id, user_id, name;
                    """;

                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("id", label.Id);
                command.Parameters.AddWithValue("userId", label.UserId);
                command.Parameters.AddWithValue("name", label.Name);

                await using var reader = await command.ExecuteReaderAsync(token);
                await reader.ReadAsync(token);

                return new Label
                {
                    Id = reader.GetGuid(0),
                    UserId = reader.GetGuid(1),
                    Name = reader.GetString(2)
                };
            }, cancellationToken);
        }

        // READ -> Safe
        public Task<IReadOnlyList<Label>> GetAllAsync(Guid userId, CancellationToken cancellationToken = default)
            => _policies.Safe.ExecuteAsync<IReadOnlyList<Label>>(async token =>
            {
                var labels = new List<Label>();

                await using var connection = _connectionFactory.CreateConnection();
                await connection.OpenAsync(token);

                const string sql = "SELECT id, user_id, name FROM labels WHERE user_id = @userId ORDER BY name;";

                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("userId", userId);

                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    labels.Add(new Label
                    {
                        Id = reader.GetGuid(0),
                        UserId = reader.GetGuid(1),
                        Name = reader.GetString(2)
                    });
                }

                return labels;
            }, cancellationToken);

        // RENAME -> Safe (wahi naam dobara set karna harmless)
        public Task<bool> UpdateAsync(Guid labelId, Guid userId, string name,
            CancellationToken cancellationToken = default)
            => _policies.Safe.ExecuteAsync(async token =>
            {
                await using var connection = _connectionFactory.CreateConnection();
                await connection.OpenAsync(token);

                const string sql = "UPDATE labels SET name = @name WHERE id = @labelId AND user_id = @userId;";

                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("labelId", labelId);
                command.Parameters.AddWithValue("userId", userId);
                command.Parameters.AddWithValue("name", name);

                return await command.ExecuteNonQueryAsync(token) > 0;
            }, cancellationToken);

        // DELETE -> NoRetry
        public Task<bool> DeleteAsync(Guid labelId, Guid userId, CancellationToken cancellationToken = default)
            => _policies.NoRetry.ExecuteAsync(async token =>
            {
                await using var connection = _connectionFactory.CreateConnection();
                await connection.OpenAsync(token);

                const string sql = "DELETE FROM labels WHERE id = @labelId AND user_id = @userId;";

                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("labelId", labelId);
                command.Parameters.AddWithValue("userId", userId);

                return await command.ExecuteNonQueryAsync(token) > 0;
            }, cancellationToken);

        // The note AND the label must both belong to the user.
        // ATTACH -> Safe: poora transaction (begin se commit tak) wrap ke andar hai,
        // aur INSERT ... ON CONFLICT DO NOTHING hai, to dobara chalana harmless hai.
        public Task<NoteMutationResult> AttachToNoteAsync(Guid noteId, Guid labelId, Guid userId, long expectedVersion,
            CancellationToken cancellationToken = default)
            => MutateNoteLabelAsync(noteId, labelId, userId, expectedVersion, attach: true, cancellationToken);

        public Task<NoteMutationResult> DetachFromNoteAsync(Guid noteId, Guid labelId, Guid userId, long expectedVersion,
            CancellationToken cancellationToken = default)
            => MutateNoteLabelAsync(noteId, labelId, userId, expectedVersion, attach: false, cancellationToken);

        private Task<NoteMutationResult> MutateNoteLabelAsync(Guid noteId, Guid labelId, Guid userId, long expectedVersion,
            bool attach, CancellationToken cancellationToken)
            => _policies.NoRetry.ExecuteAsync(async token =>
            {
                await using var connection = _connectionFactory.CreateConnection();
                await connection.OpenAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                try
                {
                    const string noteSql = """
                        SELECT n.version FROM notes n
                        WHERE n.id = @noteId AND n.is_trashed = FALSE
                          AND (n.user_id = @userId OR EXISTS (SELECT 1 FROM note_collaborators nc WHERE nc.note_id = n.id AND nc.user_id = @userId))
                        FOR UPDATE;
                        """;
                    await using var noteCommand = new NpgsqlCommand(noteSql, connection, transaction);
                    noteCommand.Parameters.AddWithValue("noteId", noteId);
                    noteCommand.Parameters.AddWithValue("userId", userId);
                    var value = await noteCommand.ExecuteScalarAsync(token);
                    if (value is null)
                    {
                        await transaction.RollbackAsync(token);
                        return new NoteMutationResult(NoteMutationStatus.NotFound);
                    }
                    var currentVersion = (long)value;
                    if (currentVersion != expectedVersion)
                    {
                        await transaction.RollbackAsync(token);
                        return new NoteMutationResult(NoteMutationStatus.Conflict, currentVersion);
                    }

                    const string labelSql = "SELECT EXISTS (SELECT 1 FROM labels WHERE id = @labelId AND user_id = @userId);";
                    await using var labelCommand = new NpgsqlCommand(labelSql, connection, transaction);
                    labelCommand.Parameters.AddWithValue("labelId", labelId);
                    labelCommand.Parameters.AddWithValue("userId", userId);
                    if (!(bool)(await labelCommand.ExecuteScalarAsync(token) ?? false))
                    {
                        await transaction.RollbackAsync(token);
                        return new NoteMutationResult(NoteMutationStatus.NotFound, currentVersion);
                    }

                    int changed;
                    if (attach)
                    {
                        const string sql = "INSERT INTO note_labels (note_id, label_id) VALUES (@noteId, @labelId) ON CONFLICT (note_id, label_id) DO NOTHING;";
                        await using var command = new NpgsqlCommand(sql, connection, transaction);
                        command.Parameters.AddWithValue("noteId", noteId);
                        command.Parameters.AddWithValue("labelId", labelId);
                        changed = await command.ExecuteNonQueryAsync(token);
                    }
                    else
                    {
                        const string sql = "DELETE FROM note_labels WHERE note_id = @noteId AND label_id = @labelId;";
                        await using var command = new NpgsqlCommand(sql, connection, transaction);
                        command.Parameters.AddWithValue("noteId", noteId);
                        command.Parameters.AddWithValue("labelId", labelId);
                        changed = await command.ExecuteNonQueryAsync(token);
                    }

                    if (changed > 0)
                    {
                        const string bumpSql = "UPDATE notes SET version = version + 1, updated_at_utc = @now WHERE id = @noteId;";
                        await using var bump = new NpgsqlCommand(bumpSql, connection, transaction);
                        bump.Parameters.AddWithValue("now", DateTime.UtcNow);
                        bump.Parameters.AddWithValue("noteId", noteId);
                        await bump.ExecuteNonQueryAsync(token);
                        currentVersion++;
                    }
                    await transaction.CommitAsync(token);
                    return new NoteMutationResult(NoteMutationStatus.Applied, currentVersion);
                }
                catch
                {
                    await transaction.RollbackAsync(token);
                    throw;
                }
            }, cancellationToken);
    }
}
