using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Endatix.Modules.Reporting.Features.FormSchema.FlattenedFormDefinition;

/// <summary>Compares the nodes of one document by their position in it.</summary>
/// <remarks>
/// <see cref="JsonElement"/> does not override <see cref="object.GetHashCode"/>: every node of a document gets
/// its document's hash, so a dictionary keyed by node with the default comparer becomes a linear scan.
/// Two nodes of one document never start at the same byte, so the start offset identifies a node.
/// </remarks>
internal sealed class JsonNodeIdentity(JsonElement root) : IEqualityComparer<JsonElement>
{
    public bool Equals(JsonElement x, JsonElement y) => Offset(x) == Offset(y);

    public int GetHashCode(JsonElement obj) => Offset(obj).GetHashCode();

    private nint Offset(JsonElement node) => Unsafe.ByteOffset(
        ref MemoryMarshal.GetReference(JsonMarshal.GetRawUtf8Value(root)),
        ref MemoryMarshal.GetReference(JsonMarshal.GetRawUtf8Value(node)));
}
