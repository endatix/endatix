namespace Endatix.Core.Specifications;

/// <summary>
/// Marks a <see cref="UseCases.Forms.FormDto"/> projection whose forms also carry their live number and draft state.
/// The forms repository adds them in one query, with no query per form.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public interface IReadsPublicationStatus;
