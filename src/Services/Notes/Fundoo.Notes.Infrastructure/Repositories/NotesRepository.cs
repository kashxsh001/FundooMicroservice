using Fundoo.Notes.Application.Interfaces;
using Fundoo.Notes.Application.Models;
using Fundoo.Notes.Domain.Entity;
using Fundoo.Notes.Infrastructure.Data;
using Fundoo.Notes.Infrastructure.Resilience;
using Npgsql;
using NpgsqlTypes;

namespace Fundoo.Notes.Infrastructure.Repositories;

public class NotesRepository : INotesRepository
{
    private const string SelectColumns = """
        SELECT n.id, n.user_id, n.title, n.content, n.color,
               n.is_pinned, n.is_archived, n.is_trashed,
               n.created_at_utc, n.updated_at_utc, n.version
        FROM notes n
        """;

    private const string CanAccessNote = "(n.user_id = @userId OR EXISTS (SELECT 1 FROM note_collaborators nc WHERE nc.note_id = n.id AND nc.user_id = @userId))";
    private readonly NotesDbConnectionFactory _connectionFactory;
    private readonly DbResiliencePolicies _policies;

    public NotesRepository(NotesDbConnectionFactory connectionFactory, DbResiliencePolicies policies)
    {
        _connectionFactory = connectionFactory;
        _policies = policies;
    }

    public Task<Note?> GetByIdAsync(Guid noteId, Guid userId, CancellationToken cancellationToken = default)
        => _policies.Safe.ExecuteAsync<Note?>(async token =>
        {
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(SelectColumns + $" WHERE n.id = @noteId AND {CanAccessNote};", connection);
            command.Parameters.AddWithValue("noteId", noteId);
            command.Parameters.AddWithValue("userId", userId);
            Note? note;
            await using (var reader = await command.ExecuteReaderAsync(token))
                note = await reader.ReadAsync(token) ? MapNote(reader) : null;
            if (note is not null)
                await LoadLabelsAsync(connection, new[] { note }, userId, token);
            return note;
        }, cancellationToken);

    public Task<IReadOnlyList<Note>> GetAllAsync(Guid userId, CancellationToken cancellationToken = default)
        => GetNotesAsync(SelectColumns + $" WHERE {CanAccessNote} ORDER BY n.created_at_utc DESC;", userId, cancellationToken);

    public Task<IReadOnlyList<Note>> GetActiveAsync(Guid userId, CancellationToken cancellationToken = default)
        => GetNotesAsync(SelectColumns + $" WHERE {CanAccessNote} AND n.is_archived = FALSE AND n.is_trashed = FALSE ORDER BY n.is_pinned DESC, n.created_at_utc DESC;", userId, cancellationToken);

    public Task<IReadOnlyList<Note>> GetArchivedAsync(Guid userId, CancellationToken cancellationToken = default)
        => GetNotesAsync(SelectColumns + $" WHERE {CanAccessNote} AND n.is_archived = TRUE AND n.is_trashed = FALSE ORDER BY n.updated_at_utc DESC;", userId, cancellationToken);

    public Task<IReadOnlyList<Note>> GetTrashedAsync(Guid userId, CancellationToken cancellationToken = default)
        => GetNotesAsync(SelectColumns + $" WHERE {CanAccessNote} AND n.is_trashed = TRUE ORDER BY n.updated_at_utc DESC;", userId, cancellationToken);

    public async Task<Note> CreateAsync(Note note, CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO notes (id, user_id, title, content, color, is_pinned, is_archived, is_trashed, created_at_utc, updated_at_utc, version)
            VALUES (@id, @userId, @title, @content, @color, @isPinned, FALSE, FALSE, @createdAtUtc, @updatedAtUtc, 1);
            """;
        if (note.Id == Guid.Empty) note.Id = Guid.NewGuid();
        note.CreatedAtUtc = DateTime.UtcNow;
        note.UpdatedAtUtc = note.CreatedAtUtc;
        note.IsArchived = false;
        note.IsTrashed = false;
        note.Version = 1;

        await _policies.NoRetry.ExecuteAsync(async token =>
        {
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", note.Id);
            command.Parameters.AddWithValue("userId", note.UserId);
            command.Parameters.AddWithValue("title", note.Title);
            command.Parameters.AddWithValue("content", note.Content);
            command.Parameters.AddWithValue("color", (object?)note.Color ?? DBNull.Value);
            command.Parameters.AddWithValue("isPinned", note.IsPinned);
            command.Parameters.AddWithValue("createdAtUtc", note.CreatedAtUtc);
            command.Parameters.AddWithValue("updatedAtUtc", note.UpdatedAtUtc);
            await command.ExecuteNonQueryAsync(token);
        }, cancellationToken);
        return note;
    }

    public Task<NoteMutationResult> UpdateAsync(Note note, Guid userId, long expectedVersion, CancellationToken cancellationToken = default)
        => _policies.NoRetry.ExecuteAsync(async token =>
        {
            const string sql = """
                UPDATE notes AS n
                SET title = @title, content = @content, color = @color, is_pinned = @isPinned,
                    version = n.version + 1, updated_at_utc = @updatedAtUtc
                WHERE n.id = @id AND n.version = @expectedVersion AND n.is_trashed = FALSE
                  AND (n.user_id = @userId OR EXISTS (SELECT 1 FROM note_collaborators nc WHERE nc.note_id = n.id AND nc.user_id = @userId))
                RETURNING n.version;
                """;
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", note.Id);
            command.Parameters.AddWithValue("userId", userId);
            command.Parameters.AddWithValue("expectedVersion", expectedVersion);
            command.Parameters.AddWithValue("title", note.Title);
            command.Parameters.AddWithValue("content", note.Content);
            command.Parameters.AddWithValue("color", (object?)note.Color ?? DBNull.Value);
            command.Parameters.AddWithValue("isPinned", note.IsPinned);
            command.Parameters.AddWithValue("updatedAtUtc", DateTime.UtcNow);
            var updatedVersion = await command.ExecuteScalarAsync(token);
            if (updatedVersion is not null)
                return new NoteMutationResult(NoteMutationStatus.Applied, (long)updatedVersion);
            return await ConflictOrNotFoundAsync(note.Id, userId, token);
        }, cancellationToken);

    public Task<NoteMutationResult> SetStatusAsync(Guid noteId, Guid userId, long expectedVersion,
        bool? isArchived, bool? isTrashed, CancellationToken cancellationToken = default)
        => _policies.NoRetry.ExecuteAsync(async token =>
        {
            const string sql = """
                UPDATE notes AS n
                SET is_archived = CASE WHEN @isTrashed = FALSE THEN FALSE WHEN @isArchived IS NULL THEN n.is_archived ELSE @isArchived END,
                    is_trashed = CASE WHEN @isTrashed IS NULL THEN n.is_trashed ELSE @isTrashed END,
                    version = n.version + 1, updated_at_utc = @updatedAtUtc
                WHERE n.id = @noteId AND n.version = @expectedVersion
                  AND (n.user_id = @userId OR EXISTS (SELECT 1 FROM note_collaborators nc WHERE nc.note_id = n.id AND nc.user_id = @userId))
                  AND (n.is_trashed = FALSE OR @isTrashed = FALSE)
                RETURNING n.version;
                """;
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("noteId", noteId);
            command.Parameters.AddWithValue("userId", userId);
            command.Parameters.AddWithValue("expectedVersion", expectedVersion);
            command.Parameters.Add("isArchived", NpgsqlDbType.Boolean).Value = (object?)isArchived ?? DBNull.Value;
            command.Parameters.Add("isTrashed", NpgsqlDbType.Boolean).Value = (object?)isTrashed ?? DBNull.Value;
            command.Parameters.AddWithValue("updatedAtUtc", DateTime.UtcNow);
            var updatedVersion = await command.ExecuteScalarAsync(token);
            return updatedVersion is not null
                ? new NoteMutationResult(NoteMutationStatus.Applied, (long)updatedVersion)
                : await ConflictOrNotFoundAsync(noteId, userId, token);
        }, cancellationToken);

    public Task<NoteMutationResult> DeleteAsync(Guid noteId, Guid userId, long expectedVersion, CancellationToken cancellationToken = default)
        => _policies.NoRetry.ExecuteAsync(async token =>
        {
            const string sql = """
                DELETE FROM notes AS n
                WHERE n.id = @noteId AND n.version = @expectedVersion AND n.is_trashed = TRUE
                  AND (n.user_id = @userId OR EXISTS (SELECT 1 FROM note_collaborators nc WHERE nc.note_id = n.id AND nc.user_id = @userId));
                """;
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("noteId", noteId);
            command.Parameters.AddWithValue("userId", userId);
            command.Parameters.AddWithValue("expectedVersion", expectedVersion);
            if (await command.ExecuteNonQueryAsync(token) > 0)
                return new NoteMutationResult(NoteMutationStatus.Applied, expectedVersion + 1);
            return await ConflictOrNotFoundAsync(noteId, userId, token);
        }, cancellationToken);

    public Task<NoteMutationResult> AddCollaboratorAsync(Guid noteId, Guid ownerId, Guid collaboratorUserId,
        long expectedVersion, CancellationToken cancellationToken = default)
        => ChangeCollaboratorAsync(noteId, ownerId, collaboratorUserId, expectedVersion, add: true, cancellationToken);

    public Task<NoteMutationResult> RemoveCollaboratorAsync(Guid noteId, Guid ownerId, Guid collaboratorUserId,
        long expectedVersion, CancellationToken cancellationToken = default)
        => ChangeCollaboratorAsync(noteId, ownerId, collaboratorUserId, expectedVersion, add: false, cancellationToken);

    private Task<NoteMutationResult> ChangeCollaboratorAsync(Guid noteId, Guid ownerId, Guid collaboratorUserId,
        long expectedVersion, bool add, CancellationToken cancellationToken)
        => _policies.NoRetry.ExecuteAsync(async token =>
        {
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            try
            {
                const string lockSql = "SELECT version FROM notes WHERE id = @noteId AND user_id = @ownerId FOR UPDATE;";
                await using var lockCommand = new NpgsqlCommand(lockSql, connection, transaction);
                lockCommand.Parameters.AddWithValue("noteId", noteId);
                lockCommand.Parameters.AddWithValue("ownerId", ownerId);
                var value = await lockCommand.ExecuteScalarAsync(token);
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
                if (ownerId == collaboratorUserId)
                {
                    await transaction.RollbackAsync(token);
                    return new NoteMutationResult(NoteMutationStatus.NotFound, currentVersion);
                }

                int changed;
                if (add)
                {
                    const string sql = "INSERT INTO note_collaborators (note_id, user_id, shared_by_user_id) VALUES (@noteId, @userId, @ownerId) ON CONFLICT (note_id, user_id) DO NOTHING;";
                    await using var command = new NpgsqlCommand(sql, connection, transaction);
                    command.Parameters.AddWithValue("noteId", noteId);
                    command.Parameters.AddWithValue("userId", collaboratorUserId);
                    command.Parameters.AddWithValue("ownerId", ownerId);
                    changed = await command.ExecuteNonQueryAsync(token);
                }
                else
                {
                    const string sql = "DELETE FROM note_collaborators WHERE note_id = @noteId AND user_id = @userId;";
                    await using var command = new NpgsqlCommand(sql, connection, transaction);
                    command.Parameters.AddWithValue("noteId", noteId);
                    command.Parameters.AddWithValue("userId", collaboratorUserId);
                    changed = await command.ExecuteNonQueryAsync(token);
                }

                if (changed > 0)
                {
                    await using var bump = new NpgsqlCommand("UPDATE notes SET version = version + 1, updated_at_utc = @now WHERE id = @noteId;", connection, transaction);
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

    public Task<IReadOnlyList<Guid>> GetCollaboratorUserIdsAsync(Guid noteId, CancellationToken cancellationToken = default)
        => _policies.Safe.ExecuteAsync<IReadOnlyList<Guid>>(async token =>
        {
            var ids = new List<Guid>();
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            const string sql = "SELECT user_id FROM notes WHERE id = @noteId UNION SELECT user_id FROM note_collaborators WHERE note_id = @noteId;";
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("noteId", noteId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) ids.Add(reader.GetGuid(0));
            return ids;
        }, cancellationToken);

    public Task<IReadOnlyList<Guid>?> GetCollaboratorsAsync(Guid noteId, Guid userId, CancellationToken cancellationToken = default)
        => _policies.Safe.ExecuteAsync<IReadOnlyList<Guid>?>(async token =>
        {
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            await using (var access = new NpgsqlCommand(SelectColumns + $" WHERE n.id = @noteId AND {CanAccessNote};", connection))
            {
                access.Parameters.AddWithValue("noteId", noteId);
                access.Parameters.AddWithValue("userId", userId);
                await using var reader = await access.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token)) return null;
            }
            var ids = new List<Guid>();
            const string sql = "SELECT user_id FROM note_collaborators WHERE note_id = @noteId ORDER BY user_id;";
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("noteId", noteId);
            await using var collaborators = await command.ExecuteReaderAsync(token);
            while (await collaborators.ReadAsync(token)) ids.Add(collaborators.GetGuid(0));
            return ids;
        }, cancellationToken);

    private async Task<NoteMutationResult> ConflictOrNotFoundAsync(Guid noteId, Guid userId, CancellationToken cancellationToken)
    {
        var current = await GetByIdAsync(noteId, userId, cancellationToken);
        return current is null
            ? new NoteMutationResult(NoteMutationStatus.NotFound)
            : new NoteMutationResult(NoteMutationStatus.Conflict, current.Version, current);
    }

    private Task<IReadOnlyList<Note>> GetNotesAsync(string query, Guid userId, CancellationToken cancellationToken)
        => _policies.Safe.ExecuteAsync<IReadOnlyList<Note>>(async token =>
        {
            var notes = new List<Note>();
            await using var connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(token);
            await using (var command = new NpgsqlCommand(query, connection))
            {
                command.Parameters.AddWithValue("userId", userId);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) notes.Add(MapNote(reader));
            }
            await LoadLabelsAsync(connection, notes, userId, token);
            return notes;
        }, cancellationToken);

    private static async Task LoadLabelsAsync(NpgsqlConnection connection, IEnumerable<Note> notes, Guid userId, CancellationToken cancellationToken)
    {
        var noteList = notes.ToList();
        if (noteList.Count == 0) return;
        const string sql = """
            SELECT nl.note_id, l.id AS label_id, l.user_id AS label_user_id, l.name AS label_name
            FROM note_labels nl
            INNER JOIN labels l ON l.id = nl.label_id
            INNER JOIN notes n ON n.id = nl.note_id
            WHERE nl.note_id = ANY(@noteIds)
              AND (n.user_id = @userId OR EXISTS (SELECT 1 FROM note_collaborators nc WHERE nc.note_id = n.id AND nc.user_id = @userId))
            ORDER BY l.name;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("noteIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid, noteList.Select(n => n.Id).ToArray());
        command.Parameters.AddWithValue("userId", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var notesById = noteList.ToDictionary(n => n.Id);
        while (await reader.ReadAsync(cancellationToken))
        {
            var noteId = reader.GetGuid(reader.GetOrdinal("note_id"));
            if (!notesById.TryGetValue(noteId, out var note)) continue;
            note.NoteLabels.Add(new NoteLabel
            {
                NoteId = noteId,
                LabelId = reader.GetGuid(reader.GetOrdinal("label_id")),
                Label = new Label
                {
                    Id = reader.GetGuid(reader.GetOrdinal("label_id")),
                    UserId = reader.GetGuid(reader.GetOrdinal("label_user_id")),
                    Name = reader.GetString(reader.GetOrdinal("label_name"))
                }
            });
        }
    }

    private static Note MapNote(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetGuid(reader.GetOrdinal("id")),
        UserId = reader.GetGuid(reader.GetOrdinal("user_id")),
        Title = reader.GetString(reader.GetOrdinal("title")),
        Content = reader.GetString(reader.GetOrdinal("content")),
        Color = reader.IsDBNull(reader.GetOrdinal("color")) ? null : reader.GetString(reader.GetOrdinal("color")),
        IsPinned = reader.GetBoolean(reader.GetOrdinal("is_pinned")),
        IsArchived = reader.GetBoolean(reader.GetOrdinal("is_archived")),
        IsTrashed = reader.GetBoolean(reader.GetOrdinal("is_trashed")),
        CreatedAtUtc = reader.GetDateTime(reader.GetOrdinal("created_at_utc")),
        UpdatedAtUtc = reader.GetDateTime(reader.GetOrdinal("updated_at_utc")),
        Version = reader.GetInt64(reader.GetOrdinal("version"))
    };
}
