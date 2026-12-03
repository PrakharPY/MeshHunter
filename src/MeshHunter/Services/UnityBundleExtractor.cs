namespace MeshHunter.Services;

public readonly record struct UnityBundleExtractionSummary(
    string Format,
    string PlayerVersion,
    string EngineVersion,
    int EntryCount,
    int ExtractedCount);

public static class UnityBundleExtractor
{
    public static bool TryExtract(
        string path,
        string destination,
        out UnityBundleExtractionSummary summary)
    {
        summary = default;
        using (var probe = File.OpenRead(path))
        {
            Span<byte> signature = stackalloc byte[9];
            var read = probe.Read(signature);
            if (read < signature.Length || !UnityBundleReader.HasBundleSignature(signature))
                return false;
        }

        var bundle = UnityBundleReader.Read(path);
        Directory.CreateDirectory(destination);
        for (var index = 0; index < bundle.Files.Count; index++)
        {
            var entry = bundle.Files[index];
            File.WriteAllBytes(Path.Combine(destination, entry.Name), entry.Data);
        }

        summary = new(
            $"{bundle.Signature} v{bundle.FormatVersion}",
            bundle.PlayerVersion,
            bundle.EngineVersion,
            bundle.Files.Count,
            bundle.Files.Count);
        return true;
    }
}
