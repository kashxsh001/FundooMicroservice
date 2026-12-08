using Fundoo.Notes.Application.Interfaces;
using Fundoo.Notes.Domain.Entity;
using Fundoo.Notes.Application.Models;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Fundoo.Notes.Application.Services
    //application trigeers event publising after successful note mutations
{
    public class NotesService : INotesService
    {
        private readonly INotesRepository _notesRepository;
        private readonly IDistributedCache _cache;
        private readonly INoteEventPublisher _events;
        private readonly IUserNotesCache _userNotesCache;
        private readonly ILogger<NotesService> _logger;

        public NotesService(INotesRepository notesRepository, IDistributedCache cache,
            INoteEventPublisher events, IUserNotesCache userNotesCache, ILogger<NotesService> logger)
        {
            _notesRepository = notesRepository;
            _cache = cache;
            _events = events;
            _userNotesCache = userNotesCache;
            _logger = logger;
        }

        public Task<Note?> GetByIdAsync(Guid noteId, Guid userId, CancellationToken cancellationToken = default)
            => GetNoteCachedAsync(noteId, userId, cancellationToken);

        public async Task<IReadOnlyList<Note>> GetAllAsync(Guid userId, CancellationToken cancellationToken = default)
            => await GetCachedListAsync(userId, "all", () => _notesRepository.GetAllAsync(userId, cancellationToken), cancellationToken);

        public async Task<IReadOnlyList<Note>> GetActiveAsync(Guid userId, CancellationToken cancellationToken = default)
            => await GetCachedListAsync(userId, "active", () => _notesRepository.GetActiveAsync(userId, cancellationToken), cancellationToken);

        public async Task<IReadOnlyList<Note>> GetArchivedAsync(Guid userId, CancellationToken cancellationToken = default)
            => await GetCachedListAsync(userId, "archived", () => _notesRepository.GetArchivedAsync(userId, cancellationToken), cancellationToken);

        public async Task<IReadOnlyList<Note>> GetTrashedAsync(Guid userId, CancellationToken cancellationToken = default)
            => await GetCachedListAsync(userId, "trash", () => _notesRepository.GetTrashedAsync(userId, cancellationToken), cancellationToken);

        public async Task<Note> CreateAsync(Note note, CancellationToken cancellationToken = default)
        {
            ValidateTitle(note.Title);

            // A new note always starts as active.
            note.IsArchived = false;
            note.IsTrashed = false;

            var created = await _notesRepository.CreateAsync(note, cancellationToken);
            await ChangedAsync(created.Id, created.UserId, "note.created", cancellationToken);
            return created;
        }

        public async Task<NoteMutationResult> UpdateAsync(Note note, Guid userId, long expectedVersion, CancellationToken cancellationToken = default)
        {
            ValidateTitle(note.Title);
            note.Title = note.Title.Trim();
            var result = await _notesRepository.UpdateAsync(note, userId, expectedVersion, cancellationToken);
            if (result.Status == NoteMutationStatus.Applied)
                await ChangedAsync(note.Id, userId, "note.updated", cancellationToken);
            return result;
        }

        public async Task<NoteMutationResult> SetArchivedAsync(Guid noteId, Guid userId, long expectedVersion, bool isArchived,
            CancellationToken cancellationToken = default)
        {
            var result = await _notesRepository.SetStatusAsync(noteId, userId, expectedVersion, isArchived, null, cancellationToken);
            if (result.Status == NoteMutationStatus.Applied)
                await ChangedAsync(noteId, userId, isArchived ? "note.archived" : "note.unarchived", cancellationToken);
            return result;
        }

        public async Task<NoteMutationResult> SetTrashedAsync(Guid noteId, Guid userId, long expectedVersion, bool isTrashed,
            CancellationToken cancellationToken = default)
        {
            var result = await _notesRepository.SetStatusAsync(noteId, userId, expectedVersion, null, isTrashed, cancellationToken);
            if (result.Status == NoteMutationStatus.Applied)
                await ChangedAsync(noteId, userId, isTrashed ? "note.trashed" : "note.restored", cancellationToken);
            return result;
        }

        public async Task<NoteMutationResult> DeleteAsync(Guid noteId, Guid userId, long expectedVersion, CancellationToken cancellationToken = default)
        {
            var audience = await _notesRepository.GetCollaboratorUserIdsAsync(noteId, cancellationToken);
            var result = await _notesRepository.DeleteAsync(noteId, userId, expectedVersion, cancellationToken);
            if (result.Status == NoteMutationStatus.Applied)
                await ChangedAsync(noteId, userId, "note.deleted", cancellationToken, audience);
            return result;
        }

        public async Task<NoteMutationResult> AddCollaboratorAsync(Guid noteId, Guid ownerId, Guid collaboratorUserId,
            long expectedVersion, CancellationToken cancellationToken = default)
        {
            var result = await _notesRepository.AddCollaboratorAsync(noteId, ownerId, collaboratorUserId, expectedVersion, cancellationToken);
            if (result.Status == NoteMutationStatus.Applied && result.CurrentVersion != expectedVersion)
                await ChangedAsync(noteId, ownerId, "note.collaborator-added", cancellationToken, new[] { collaboratorUserId });
            return result;
        }

        public async Task<NoteMutationResult> RemoveCollaboratorAsync(Guid noteId, Guid ownerId, Guid collaboratorUserId,
            long expectedVersion, CancellationToken cancellationToken = default)
        {
            var result = await _notesRepository.RemoveCollaboratorAsync(noteId, ownerId, collaboratorUserId, expectedVersion, cancellationToken);
            if (result.Status == NoteMutationStatus.Applied && result.CurrentVersion != expectedVersion)
                await ChangedAsync(noteId, ownerId, "note.collaborator-removed", cancellationToken, new[] { collaboratorUserId });
            return result;
        }

        public Task<IReadOnlyList<Guid>?> GetCollaboratorsAsync(Guid noteId, Guid userId, CancellationToken cancellationToken = default)
            => _notesRepository.GetCollaboratorsAsync(noteId, userId, cancellationToken);

        private async Task<T?> GetCachedAsync<T>(string key, Func<Task<T>> load, CancellationToken cancellationToken)
        {
            try
            {
                var json = await _cache.GetStringAsync(key, cancellationToken);
                if (json is not null) return JsonSerializer.Deserialize<T>(json);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Redis read failed for cache key {CacheKey}", key); }

            var value = await load();
            if (value is not null)
            {
                try
                {
                    await _cache.SetStringAsync(key, JsonSerializer.Serialize(value),
                        new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) }, cancellationToken);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Redis write failed for cache key {CacheKey}", key); }
            }
            return value;
        }

        //invalidates the cache for affected users and publishes a Kafka event.
        private async Task ChangedAsync(Guid noteId, Guid userId, string eventType, CancellationToken cancellationToken,IEnumerable<Guid>? additionallyInvalidate = null)
        {
            var userIds = (await _notesRepository.GetCollaboratorUserIdsAsync(noteId, cancellationToken))
                .Concat(additionallyInvalidate ?? Array.Empty<Guid>())
                .Append(userId)
                .Distinct();
            foreach (var affectedUserId in userIds)
                await _userNotesCache.InvalidateAsync(affectedUserId, cancellationToken);

            // Kafka is an integration notification; a broker outage must not turn a committed DB write into an HTTP failure.
            try { await _events.PublishAsync(eventType, noteId, userId, cancellationToken); }
            catch (Exception ex) { _logger.LogError(ex, "Kafka publish failed for {EventType}, note {NoteId}", eventType, noteId); }
        }

        private async Task<Note?> GetNoteCachedAsync(Guid noteId, Guid userId, CancellationToken cancellationToken)
        {
            var version = await _userNotesCache.GetVersionAsync(userId, cancellationToken);
            return await GetCachedAsync($"notes:user:{userId}:v:{version}:note:{noteId}",
                () => _notesRepository.GetByIdAsync(noteId, userId, cancellationToken), cancellationToken);
        }

        private async Task<string> VersionedListKeyAsync(Guid userId, string view, CancellationToken cancellationToken)
            => $"notes:user:{userId}:v:{await _userNotesCache.GetVersionAsync(userId, cancellationToken)}:{view}";
        // generate version-specific cache keys and retrieve cached note lists.
        private async Task<IReadOnlyList<Note>> GetCachedListAsync(Guid userId, string view,Func<Task<IReadOnlyList<Note>>> load, CancellationToken cancellationToken)
        {
            var key = await VersionedListKeyAsync(userId, view, cancellationToken);
            var notes = await GetCachedAsync(key, async () => (await load()).ToList(), cancellationToken);
            return notes is null ? Array.Empty<Note>() : notes;
        }

        private static void ValidateTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
                throw new ArgumentException("Note title is required.");
        }
    }
}
