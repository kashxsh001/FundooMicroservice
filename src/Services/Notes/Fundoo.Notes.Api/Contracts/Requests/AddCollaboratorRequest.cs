using System.ComponentModel.DataAnnotations;

namespace Fundoo.Notes.Api.Contracts.Requests;

public sealed class AddCollaboratorRequest
{
    [Required]
    public Guid CollaboratorUserId { get; set; }

    [Range(1, long.MaxValue)]
    public long Version { get; set; }
}
