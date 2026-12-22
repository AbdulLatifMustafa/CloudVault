namespace CloudVault.Domain.ValueObjects;

/// <summary>
/// Opaque logical file identifier issued by the control plane.
/// Physical storage identifiers are never exposed to desktop clients.
/// </summary>
public readonly record struct InternalFileId(Guid Value)
{
    public static InternalFileId Parse(string raw)
    {
        if (!Guid.TryParse(raw, out var parsed) || parsed == Guid.Empty)
        {
            throw new FormatException($"Invalid InternalFileId: '{raw}'.");
        }

        return new InternalFileId(parsed);
    }

    public override string ToString() => Value.ToString("D");
}
