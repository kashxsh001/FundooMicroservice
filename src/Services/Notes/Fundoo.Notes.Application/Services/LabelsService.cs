using Fundoo.Notes.Application.Interfaces;
using Fundoo.Notes.Domain.Entity;
using Fundoo.Notes.Application.Models;

namespace Fundoo.Notes.Application.Services
{
    public class LabelsService : ILabelsService
    {
        private readonly ILabelsRepository _labelsRepository;
        private readonly INotesRepository _notesRepository;
        private readonly IUserNotesCache _userNotesCache;

        public LabelsService(ILabelsRepository labelsRepository, INotesRepository notesRepository, IUserNotesCache userNotesCache)
        {
            _labelsRepository = labelsRepository;
            _notesRepository = notesRepository;
            _userNotesCache = userNotesCache;
        }

        public async Task<Label> CreateAsync(Guid userId, string name, CancellationToken cancellationToken = default)
        {
            ValidateName(name);

            var label = new Label
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Name = name.Trim()
            };

            var created = await _labelsRepository.CreateAsync(label, cancellationToken);
            await _userNotesCache.InvalidateAsync(userId, cancellationToken);
            return created;
        }

        public Task<IReadOnlyList<Label>> GetAllAsync(Guid userId, CancellationToken cancellationToken = default)
            => _labelsRepository.GetAllAsync(userId, cancellationToken);

        public async Task<bool> UpdateAsync(Guid labelId, Guid userId, string name,
            CancellationToken cancellationToken = default)
        {
            ValidateName(name);
            var updated = await _labelsRepository.UpdateAsync(labelId, userId, name.Trim(), cancellationToken);
            if (updated) await _userNotesCache.InvalidateAsync(userId, cancellationToken);
            return updated;
        }

        public async Task<bool> DeleteAsync(Guid labelId, Guid userId, CancellationToken cancellationToken = default)
        {
            var deleted = await _labelsRepository.DeleteAsync(labelId, userId, cancellationToken);
            if (deleted) await _userNotesCache.InvalidateAsync(userId, cancellationToken);
            return deleted;
        }

        public async Task<NoteMutationResult> AttachToNoteAsync(Guid noteId, Guid labelId, Guid userId, long expectedVersion,
            CancellationToken cancellationToken = default)
        {
            var result = await _labelsRepository.AttachToNoteAsync(noteId, labelId, userId, expectedVersion, cancellationToken);
            if (result.Status == NoteMutationStatus.Applied && result.CurrentVersion != expectedVersion)
                await InvalidateNoteAudienceAsync(noteId, userId, cancellationToken);
            return result;
        }

        public async Task<NoteMutationResult> DetachFromNoteAsync(Guid noteId, Guid labelId, Guid userId, long expectedVersion,
            CancellationToken cancellationToken = default)
        {
            var result = await _labelsRepository.DetachFromNoteAsync(noteId, labelId, userId, expectedVersion, cancellationToken);
            if (result.Status == NoteMutationStatus.Applied && result.CurrentVersion != expectedVersion)
                await InvalidateNoteAudienceAsync(noteId, userId, cancellationToken);
            return result;
        }

        private async Task InvalidateNoteAudienceAsync(Guid noteId, Guid actorId, CancellationToken cancellationToken)
        {
            var userIds = (await _notesRepository.GetCollaboratorUserIdsAsync(noteId, cancellationToken)).Append(actorId).Distinct();
            foreach (var userId in userIds)
                await _userNotesCache.InvalidateAsync(userId, cancellationToken);
        }

        private static void ValidateName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Label name is required.");

            if (name.Trim().Length > 100)
                throw new ArgumentException("Label name cannot exceed 100 characters.");
        }
    }
}
