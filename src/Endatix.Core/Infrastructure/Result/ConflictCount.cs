namespace Endatix.Core.Infrastructure.Result;

/// <summary>
/// How many things a 409 ran into, for a caller that acts on the number instead of reading it from the message.
/// The problem body gets <paramref name="ErrorCode"/> as <c>errorCode</c> and <paramref name="Count"/> under
/// <paramref name="Field"/>.
/// </summary>
public sealed record ConflictCount(string ErrorCode, string Field, int Count);
