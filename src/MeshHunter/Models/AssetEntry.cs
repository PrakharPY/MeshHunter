namespace MeshHunter.Models;

public enum AssetKind
{
    Mesh,
    Texture,
    GamePackage,
    Archive,
    Other
}

public sealed record AssetEntry(
    string Name,
    string Path,
    AssetKind Kind,
    string Format,
    string Status,
    string Description)
{
    public string? PreviewPath { get; init; }

    public override string ToString() => $"[{Kind}] {Name} — {Status}";
}
