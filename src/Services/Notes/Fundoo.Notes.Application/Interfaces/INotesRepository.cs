using Fundoo.Notes.Domain.Entity;

namespace Fundoo.Notes.Application.Interfaces
{
    public interface INotesRepository
    {
        Task<Note?> GetByIdAsync(Guid noteId, Guid userId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Note>> GetAllAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Note>> GetActiveAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Note>> GetArchivedAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Note>> GetTrashedAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<Note> CreateAsync(Note note, CancellationToken cancellationToken = default);
        Task<Fundoo.Notes.Application.Models.NoteMutationResult> UpdateAsync(Note note, Guid userId, long expectedVersion, CancellationToken cancellationToken = default);
        Task<Fundoo.Notes.Application.Models.NoteMutationResult> SetStatusAsync(Guid noteId, Guid userId, long expectedVersion, bool? isArchived, bool? isTrashed, CancellationToken cancellationToken = default);
        Task<Fundoo.Notes.Application.Models.NoteMutationResult> DeleteAsync(Guid noteId, Guid userId, long expectedVersion, CancellationToken cancellationToken = default);
        Task<Fundoo.Notes.Application.Models.NoteMutationResult> AddCollaboratorAsync(Guid noteId, Guid ownerId, Guid collaboratorUserId, long expectedVersion, CancellationToken cancellationToken = default);
        Task<Fundoo.Notes.Application.Models.NoteMutationResult> RemoveCollaboratorAsync(Guid noteId, Guid ownerId, Guid collaboratorUserId, long expectedVersion, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Guid>> GetCollaboratorUserIdsAsync(Guid noteId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Guid>?> GetCollaboratorsAsync(Guid noteId, Guid userId, CancellationToken cancellationToken = default);
    }
}
