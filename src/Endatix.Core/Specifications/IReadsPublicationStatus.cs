namespace Endatix.Core.Specifications;

/// <summary>
/// Marks a <see cref="UseCases.Forms.FormDto"/> projection whose forms also carry their live number, draft state and
/// <see cref="UseCases.Forms.FormDto.PublicationState"/>. The forms repository adds them in one query, with no query per form.
/// </summary>
public interface IReadsPublicationStatus;
