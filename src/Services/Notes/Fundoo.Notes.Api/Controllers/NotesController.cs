using Fundoo.Notes.Api.Contracts.Requests;
using Fundoo.Notes.Api.Contracts.Response;
using Fundoo.Notes.Application.Interfaces;
using Fundoo.Notes.Domain.Entity;
using Fundoo.Notes.Application.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Fundoo.Notes.Api.Controllers
{
    [ApiController]
    [Route("api/notes")]
    [Authorize]
    public class NotesController : ControllerBase
    {
        private readonly INotesService _notesService;
        private readonly ILabelsService _labelsService;

        public NotesController(INotesService notesService, ILabelsService labelsService)
        {
            _notesService = notesService;
            _labelsService = labelsService;
        }

        [HttpGet]
        public async Task<IActionResult> GetActiveNotes(CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))return Unauthorized(new { message = "Invalid user token." });

            var notes = await _notesService.GetActiveAsync(userId, cancellationToken);

            return Ok(new
            {
                isSuccess = true,
                message = "Active notes retrieved successfully.",
                data = notes.Select(MapToResponse).ToList()
            });
        }

        [HttpGet("archived")]
        public async Task<IActionResult> GetArchivedNotes(CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });

            var notes = await _notesService.GetArchivedAsync(userId, cancellationToken);

            return Ok(new
            {
                isSuccess = true,
                message = "Archived notes retrieved successfully.",
                data = notes.Select(MapToResponse).ToList()
            });
        }

        [HttpGet("trash")]
        public async Task<IActionResult> GetTrashedNotes(CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });

            var notes = await _notesService.GetTrashedAsync(userId, cancellationToken);

            return Ok(new
            {
                isSuccess = true,
                message = "Trashed notes retrieved successfully.",
                data = notes.Select(MapToResponse).ToList()
            });
        }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetNoteById(Guid id, CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });

            var note = await _notesService.GetByIdAsync(id, userId, cancellationToken);
            if (note is null)
                return NotFound(new { message = "Note not found." });

            return Ok(new
            {
                isSuccess = true,
                message = "Note retrieved successfully.",
                data = MapToResponse(note)
            });
        }

        [HttpPost]
        public async Task<IActionResult> CreateNote([FromBody] CreateNoteRequest request,
            CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });

            var note = new Note
            {
                UserId = userId,
                Title = request.Title.Trim(),
                Content = request.Content ?? string.Empty,
                Color = request.Color,
                IsPinned = request.IsPinned
            };

            try
            {
                var created = await _notesService.CreateAsync(note, cancellationToken);

                return CreatedAtAction(
                    nameof(GetNoteById),
                    new { id = created.Id },
                    new
                    {
                        isSuccess = true,
                        message = "Note created successfully.",
                        data = MapToResponse(created)
                    });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> UpdateNote(Guid id, [FromBody] UpdateNoteRequest request,
            CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });

            var note = new Note
            {
                Id = id,
                UserId = userId,
                Title = request.Title.Trim(),
                Content = request.Content ?? string.Empty,
                Color = request.Color,
                IsPinned = request.IsPinned
            };

            try
            {
                var result = await _notesService.UpdateAsync(note, userId, request.Version, cancellationToken);
                return await MutationResponse(result, id, userId, request.Version, "Note updated successfully.", cancellationToken);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpPut("{id:guid}/archive")]
        public Task<IActionResult> ArchiveNote(Guid id, [FromQuery] long? expectedVersion, CancellationToken cancellationToken)
            => ChangeArchiveStatus(id, expectedVersion, true, cancellationToken);

        [HttpPut("{id:guid}/unarchive")]
        public Task<IActionResult> UnarchiveNote(Guid id, [FromQuery] long? expectedVersion, CancellationToken cancellationToken)
            => ChangeArchiveStatus(id, expectedVersion, false, cancellationToken);

        [HttpPut("{id:guid}/trash")]
        public Task<IActionResult> TrashNote(Guid id, [FromQuery] long? expectedVersion, CancellationToken cancellationToken)
            => ChangeTrashStatus(id, expectedVersion, true, cancellationToken);

        [HttpPut("{id:guid}/restore")]
        public Task<IActionResult> RestoreNote(Guid id, [FromQuery] long? expectedVersion, CancellationToken cancellationToken)
            => ChangeTrashStatus(id, expectedVersion, false, cancellationToken);

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> DeleteNote(Guid id, [FromQuery] long? expectedVersion, CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });

            if (expectedVersion is null or < 1)
                return BadRequest(new { message = "expectedVersion query parameter is required." });
            var result = await _notesService.DeleteAsync(id, userId, expectedVersion.Value, cancellationToken);
            return await MutationResponse(result, id, userId, expectedVersion.Value, "Note permanently deleted.", cancellationToken);
        }

        [HttpPut("{noteId:guid}/labels/{labelId:guid}")]
        public async Task<IActionResult> AttachLabel(Guid noteId, Guid labelId, [FromQuery] long? expectedVersion, CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });

            if (expectedVersion is null or < 1)
                return BadRequest(new { message = "expectedVersion query parameter is required." });
            var result = await _labelsService.AttachToNoteAsync(noteId, labelId, userId, expectedVersion.Value, cancellationToken);
            return await MutationResponse(result, noteId, userId, expectedVersion.Value, "Label attached to note successfully.", cancellationToken);
        }

        [HttpDelete("{noteId:guid}/labels/{labelId:guid}")]
        public async Task<IActionResult> DetachLabel(Guid noteId, Guid labelId, [FromQuery] long? expectedVersion, CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });

            if (expectedVersion is null or < 1)
                return BadRequest(new { message = "expectedVersion query parameter is required." });
            var result = await _labelsService.DetachFromNoteAsync(noteId, labelId, userId, expectedVersion.Value, cancellationToken);
            return await MutationResponse(result, noteId, userId, expectedVersion.Value, "Label removed from note successfully.", cancellationToken);
        }

        [HttpGet("{id:guid}/collaborators")]
        public async Task<IActionResult> GetCollaborators(Guid id, CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized(new { message = "Invalid user token." });
            var collaborators = await _notesService.GetCollaboratorsAsync(id, userId, cancellationToken);
            return collaborators is null
                ? NotFound(new { message = "Note not found." })
                : Ok(new { isSuccess = true, data = collaborators });
        }

        [HttpPost("{id:guid}/collaborators")]
        public async Task<IActionResult> AddCollaborator(Guid id, [FromBody] AddCollaboratorRequest request, CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized(new { message = "Invalid user token." });
            if (request.CollaboratorUserId == Guid.Empty) return BadRequest(new { message = "collaboratorUserId must be a valid user ID." });
            if (request.CollaboratorUserId == userId) return BadRequest(new { message = "The owner is already a collaborator." });
            var result = await _notesService.AddCollaboratorAsync(id, userId, request.CollaboratorUserId, request.Version, cancellationToken);
            return await MutationResponse(result, id, userId, request.Version, "Collaborator added successfully.", cancellationToken);
        }

        [HttpDelete("{id:guid}/collaborators/{collaboratorUserId:guid}")]
        public async Task<IActionResult> RemoveCollaborator(Guid id, Guid collaboratorUserId,
            [FromQuery] long? expectedVersion, CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized(new { message = "Invalid user token." });
            if (expectedVersion is null or < 1) return BadRequest(new { message = "expectedVersion query parameter is required." });
            var result = await _notesService.RemoveCollaboratorAsync(id, userId, collaboratorUserId, expectedVersion.Value, cancellationToken);
            return await MutationResponse(result, id, userId, expectedVersion.Value, "Collaborator removed successfully.", cancellationToken);
        }

        private async Task<IActionResult> ChangeArchiveStatus(Guid id, long? expectedVersion, bool isArchived,
            CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });
            if (expectedVersion is null or < 1) return BadRequest(new { message = "expectedVersion query parameter is required." });
            var result = await _notesService.SetArchivedAsync(id, userId, expectedVersion.Value, isArchived, cancellationToken);
            return await MutationResponse(result, id, userId, expectedVersion.Value,
                isArchived ? "Note archived successfully." : "Note unarchived successfully.", cancellationToken);
        }

        private async Task<IActionResult> ChangeTrashStatus(Guid id, long? expectedVersion, bool isTrashed,
            CancellationToken cancellationToken)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized(new { message = "Invalid user token." });
            if (expectedVersion is null or < 1) return BadRequest(new { message = "expectedVersion query parameter is required." });
            var result = await _notesService.SetTrashedAsync(id, userId, expectedVersion.Value, isTrashed, cancellationToken);
            return await MutationResponse(result, id, userId, expectedVersion.Value,
                isTrashed ? "Note moved to trash successfully." : "Note restored successfully.", cancellationToken);
        }

        private async Task<IActionResult> MutationResponse(NoteMutationResult result, Guid noteId, Guid userId,
            long expectedVersion, string successMessage, CancellationToken cancellationToken)
        {
            if (result.Status == NoteMutationStatus.NotFound)
                return NotFound(new { isSuccess = false, message = "Note not found or you do not have access." });
            if (result.Status == NoteMutationStatus.Conflict)
            {
                var latest = result.CurrentNote ?? await _notesService.GetByIdAsync(noteId, userId, cancellationToken);
                return Conflict(new
                {
                    isSuccess = false,
                    message = "The note changed after you loaded it, or its current state does not allow this action. Reload the latest version and try again.",
                    expectedVersion,
                    currentVersion = result.CurrentVersion ?? latest?.Version,
                    currentNote = latest is null ? null : MapToResponse(latest)
                });
            }
            return Ok(new { isSuccess = true, message = successMessage, version = result.CurrentVersion });
        }

        // Reads the user id ("sub") from the JWT.
        private bool TryGetUserId(out Guid userId)
        {
            var claim = User.FindFirst("sub") ?? User.FindFirst(ClaimTypes.NameIdentifier);
            return Guid.TryParse(claim?.Value, out userId);
        }

        private static NoteResponse MapToResponse(Note note) => new NoteResponse
        {
            Id = note.Id,
            UserId = note.UserId,
            Title = note.Title,
            Content = note.Content,
            Color = note.Color,
            IsPinned = note.IsPinned,
            IsArchived = note.IsArchived,
            IsTrashed = note.IsTrashed,
            CreatedAtUtc = note.CreatedAtUtc,
            UpdatedAtUtc = note.UpdatedAtUtc,
            Version = note.Version,
            Labels = note.NoteLabels
                .Where(nl => nl.Label != null)
                .Select(nl => new NoteLabelResponse { Id = nl.Label.Id, Name = nl.Label.Name })
                .ToList()
        };
    }
}
