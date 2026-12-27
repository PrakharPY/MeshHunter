using System.IO.Compression;
using System.IO;
using MeshHunter.Models;

namespace MeshHunter.Services;

public sealed class AssetAnalyzer
{
    private static readonly HashSet<string> TextureExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".dds", ".tga", ".bmp", ".tif", ".tiff", ".ktx", ".ktx2", ".webp"
    };

    private static readonly HashSet<string> UnsupportedMeshExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".fbx", ".dae", ".p3d"
    };

    public IReadOnlyList<AssetEntry> Analyze(
        IEnumerable<string> inputs,
        string workspace,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<AssetEntry>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GatherFiles(input, results, workspace, visited, 0, progress, cancellationToken);
        }
        return results;
    }

    private static void GatherFiles(
        string path,
        List<AssetEntry> results,
        string workspace,
        HashSet<string> visited,
        int depth,
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return;
        var fullPath = Path.GetFullPath(path);
        if (!visited.Add(fullPath)) return;

        if (Directory.Exists(fullPath))
        {
            foreach (var file in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
                GatherFiles(file, results, workspace, visited, depth + 1, progress, cancellationToken);
            return;
        }
        if (!File.Exists(fullPath)) return;

        var extension = Path.GetExtension(fullPath);
        var gameExtractRoot = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
        progress?.Invoke($"Analyzing format: {Path.GetFileName(fullPath)}");
        cancellationToken.ThrowIfCancellationRequested();
        if (depth < 3 &&
            HasUnityBundleSignature(fullPath) &&
            UnityBundleExtractor.TryExtract(fullPath, gameExtractRoot, out var unitySummary))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Archive,
                $"Unity {unitySummary.Format}",
                "Unity bundle found",
                $"Unity player {unitySummary.PlayerVersion}; engine {unitySummary.EngineVersion}. " +
                $"Extracted {unitySummary.ExtractedCount} of {unitySummary.EntryCount} bundle entries for scanning."));
            GatherExtractedFiles(gameExtractRoot, results, workspace, visited, depth, progress, cancellationToken);
        }
        else if (!UnrealAssetExtractor.IsCandidatePath(fullPath) &&
                 UnitySerializedAssetReader.TryExtract(fullPath, gameExtractRoot, out var serializedSummary))
        {
            var description =
                $"Unity serialized file v{serializedSummary.SerializedFileVersion}, engine {serializedSummary.EngineVersion}; " +
                $"{serializedSummary.ObjectCount} objects, {serializedSummary.MeshCount} meshes, " +
                $"{serializedSummary.TextureCount} textures. Extracted {serializedSummary.ExtractedMeshCount} meshes and " +
                $"{serializedSummary.ExtractedTextureCount} textures; " +
                $"{serializedSummary.UnsupportedTextureCount} texture formats are unsupported.";
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                serializedSummary.ExtractedMeshCount + serializedSummary.ExtractedTextureCount > 0
                    ? AssetKind.Archive
                    : AssetKind.Other,
                $"Unity serialized assets ({serializedSummary.EngineVersion})",
                serializedSummary.ExtractedMeshCount + serializedSummary.ExtractedTextureCount > 0
                    ? "Unity assets extracted"
                    : "Unity serialized assets found",
                description));
            GatherExtractedFiles(gameExtractRoot, results, workspace, visited, depth, progress, cancellationToken);
        }
        else if (depth < 3 &&
                 UnrealAssetExtractor.TryExtract(fullPath, gameExtractRoot, out var unrealSummary))
        {
            var extractedCount = unrealSummary.MeshCount + unrealSummary.TextureCount;
            var hasFailure = unrealSummary.Error is not null;
            var status = extractedCount > 0
                ? "Unreal assets extracted"
                : hasFailure
                    ? "Unreal package contents unavailable"
                    : "Unreal package parsed; no supported mesh or texture exports";
            var details =
                $"CUE4Parse library version table: UE4.0–UE5.6; this file has not been validated against a real game sample. " +
                $"Found {unrealSummary.PackageCount} mounted package(s), extracted {unrealSummary.MeshCount} mesh(es) and " +
                $"{unrealSummary.TextureCount} texture(s), skipped {unrealSummary.SkippedCount} unsupported or invalid export(s).";
            if (Path.GetExtension(fullPath).Equals(".umap", StringComparison.OrdinalIgnoreCase))
                details += " A .umap is a scene/object-reference package, not a mesh file; external referenced packages are not resolved from this map alone.";
            if (hasFailure)
                details += $" {unrealSummary.Error}";

            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                extractedCount > 0 ? AssetKind.Archive : AssetKind.Other,
                $"{unrealSummary.Format} (CUE4Parse)",
                status,
                details));
            MarkUnrealPackagesVisited(fullPath, visited, cancellationToken);
            if (extractedCount > 0)
                GatherExtractedFiles(gameExtractRoot, results, workspace, visited, depth, progress, cancellationToken);
        }
        else if (IsUnitySplitAsset(fullPath, out var splitBasePath))
        {
            var hasBaseFile = File.Exists(splitBasePath);
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Other,
                "Unity split asset data",
                hasBaseFile ? "Base asset metadata required" : "Companion split data required",
                hasBaseFile
                    ? $"This is an external data chunk. Analyze its companion {Path.GetFileName(splitBasePath)} to resolve object metadata and references."
                    : $"This split data chunk cannot be parsed alone. Provide the complete consecutive .split0 through .splitN set; when .split0 contains the serialized-file header, a separate {Path.GetFileName(splitBasePath)} file is not required."));
        }
        else if ((extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) || HasSignature(fullPath, 0x50, 0x4B, 0x03, 0x04)) && depth < 3)
        {
            var isBdaeBundle = extension.Equals(".bdae", StringComparison.OrdinalIgnoreCase);
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Archive,
                isBdaeBundle ? "Asphalt 7 BDAE package" : "ZIP",
                "Archive found",
                isBdaeBundle
                    ? "ZIP-compatible BDAE package found. Its BRES scene is extracted; this sample's version 851 metadata does not match the published version 779 layout, so geometry is not decoded."
                    : "Standard ZIP archive. Its contents are extracted and scanned."));
            var extractRoot = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
            progress?.Invoke($"Extracting ZIP archive: {Path.GetFileName(fullPath)}");
            ExtractZip(fullPath, extractRoot, results, workspace, visited, depth + 1, progress, cancellationToken);
        }
        else if ((extension.Equals(".gz", StringComparison.OrdinalIgnoreCase) || HasSignature(fullPath, 0x1F, 0x8B)) && depth < 3)
        {
            results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Archive, "GZIP", "Compressed file found", "GZIP-compressed content is decompressed and scanned."));
            progress?.Invoke($"Decompressing GZIP file: {Path.GetFileName(fullPath)}");
            var outputPath = DecompressGzip(fullPath, workspace, cancellationToken);
            GatherFiles(outputPath, results, workspace, visited, depth + 1, progress, cancellationToken);
        }
        else if ((extension.Equals(".zlib", StringComparison.OrdinalIgnoreCase) || HasZlibHeader(fullPath)) && depth < 3)
        {
            results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Archive, "ZLIB", "Compressed file found", "ZLIB-compressed content is decompressed and scanned."));
            progress?.Invoke($"Decompressing ZLIB file: {Path.GetFileName(fullPath)}");
            var outputPath = DecompressZlib(fullPath, workspace, cancellationToken);
            GatherFiles(outputPath, results, workspace, visited, depth + 1, progress, cancellationToken);
        }
        else if (depth < 3 && HasSignature(fullPath, 0x50, 0x4C, 0x5A, 0x50) &&
                 GameArchiveExtractor.TryExtractRagingThunderPlzp(fullPath, gameExtractRoot, out var plzpSummary))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Archive,
                plzpSummary.Format,
                "Compressed payload found",
                "Raging Thunder 2 PLZP payload was decompressed and its model or texture contents are scanned."));
            GatherExtractedFiles(gameExtractRoot, results, workspace, visited, depth, progress, cancellationToken);
        }
        else if (extension.Equals(".bar", StringComparison.OrdinalIgnoreCase) && depth < 3 &&
                 GameArchiveExtractor.TryExtractAsphaltBar(fullPath, gameExtractRoot, out var asphaltSummary))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Archive,
                asphaltSummary.Format,
                "Archive found",
                $"Extracted {asphaltSummary.ExtractedCount} of {asphaltSummary.EntryCount} entries; {asphaltSummary.SkippedCount} entries use an unsupported encoding."));
            GatherExtractedFiles(gameExtractRoot, results, workspace, visited, depth, progress, cancellationToken);
        }
        else if (depth < 3 && HasSignature(fullPath, 0x46, 0x55, 0x46, 0x53) &&
                 GameArchiveExtractor.TryExtractRagingThunderVfs(fullPath, gameExtractRoot, out var vfsSummary))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Archive,
                vfsSummary.Format,
                "Archive found",
                $"Extracted {vfsSummary.ExtractedCount} of {vfsSummary.EntryCount} entries; discovered meshes and textures are scanned recursively."));
            GatherExtractedFiles(gameExtractRoot, results, workspace, visited, depth, progress, cancellationToken);
        }
        else if (extension.Length == 0 && depth < 3 &&
                 EmbeddedImageExtractor.TryExtract(fullPath, gameExtractRoot, out var embeddedImageCount))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Archive,
                "Embedded PNG/JPEG collection",
                "Texture collection found",
                $"Extracted {embeddedImageCount} structurally validated embedded images; other proprietary texture records are not decoded."));
            GatherExtractedFiles(gameExtractRoot, results, workspace, visited, depth, progress, cancellationToken);
        }
        else if ((extension.Equals(".piff", StringComparison.OrdinalIgnoreCase) ||
                  HasSignature(fullPath, 0x50, 0x49, 0x46, 0x46)) &&
                 PiffMeshReader.TryRead(fullPath, out _))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Mesh,
                "PIFF",
                "Preview/export supported",
                "PIFF 3D object mesh detected. Select it to preview or export."));
        }
        else if (HasSignature(fullPath, 0x4D, 0x3C, 0x2B, 0x1A) &&
                 RagingThunderPxcMeshReader.TryRead(fullPath, out _))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Mesh,
                "Raging Thunder 2 PXC",
                "Preview/export supported",
                "Polarbit PXC version 19 scene model detected. Select it to choose a model, preview it, or export it."));
        }
        else if (extension.Equals(".bdae", StringComparison.OrdinalIgnoreCase) &&
                 HasSignature(fullPath, 0x42, 0x52, 0x45, 0x53))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Other,
                "Asphalt 7 BDAE scene (BRES)",
                "Detected; mesh decoder unavailable",
                "The supplied v851 BRES scene has 32-bit file offsets and metadata tables that do not match the published v779 parser's 64-bit-offset record layout; mesh, index, and material record boundaries could not be validated."));
        }
        else if (extension.Equals(".m3g", StringComparison.OrdinalIgnoreCase) &&
                 NfsNoLimitsM3gReader.TryRead(fullPath, out _))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Mesh,
                "NFS No Limits M3G",
                "Preview/export supported",
                "Compressed IM3M3G scene with validated vertex arrays, vertex buffers, triangle strips, and UV coordinates detected. Select it to preview or export."));
        }
        else if (extension.Equals(".m3g", StringComparison.OrdinalIgnoreCase) &&
                 NfsNoLimitsM3gReader.IsValidContainer(fullPath))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Other,
                "NFS No Limits compressed M3G",
                "Detected; mesh decoder unavailable",
                "Validated the length-prefixed gzip wrapper and M3G scene signature, but its object records did not form a supported mesh graph."));
        }
        else if (extension.Equals(".sba", StringComparison.OrdinalIgnoreCase) &&
                 HasSignature(fullPath, 0x53, 0x42, 0x49, 0x4E))
        {
            var embeddedRoot = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
            if (EmbeddedImageExtractor.TryExtract(fullPath, embeddedRoot, out var imageCount))
            {
                var previewPath = Directory.EnumerateFiles(embeddedRoot)
                    .OrderByDescending(path => new FileInfo(path).Length)
                    .First();
                results.Add(new AssetEntry(
                    Path.GetFileName(fullPath),
                    fullPath,
                    AssetKind.Texture,
                    "NFS No Limits SBA",
                    "Texture preview/export supported",
                    $"SBIN v3 texture container with {imageCount} structurally validated embedded PNG images. The largest embedded image is shown on selection; texture export preserves the original SBA file.")
                {
                    PreviewPath = previewPath
                });
            }
            else
            {
                results.Add(new(
                    Path.GetFileName(fullPath),
                    fullPath,
                    AssetKind.Other,
                    "NFS No Limits SBA",
                    "Detected; image payload unsupported",
                    "SBIN texture container recognized, but no set of at least two structurally validated embedded PNG/JPEG images was found."));
            }
        }
        else if (extension.Equals(".bin", StringComparison.OrdinalIgnoreCase) &&
                 IsNfsNoLimitsBin(fullPath))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Other,
                "NFS No Limits BIN (FORM/MSTR)",
                "Metadata detected; not a mesh",
                "The supplied companion is a FORM/MSTR resource containing ROOT, RLC0, and STRT animation/event data (including LIGHTS, PURSUIT, CHASE, and ROADBLOCK); it contains no mesh geometry and is not required to read the self-contained compressed M3G scene."));
        }
        else if (extension.Equals(".obj", StringComparison.OrdinalIgnoreCase))
        {
            if (AsphaltMeshReader.TryRead(fullPath, out _))
                results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Mesh, "Asphalt 4 binary OBJ", "Preview/export supported", "Asphalt 4 binary OBJ mesh detected. Select it to preview or export."));
            else if (ObjMeshReader.TryRead(fullPath, out _))
                results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Mesh, "OBJ", "Preview/export supported", "Wavefront OBJ mesh detected. Select it to preview, orbit, and export."));
            else
                results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Other, "OBJ (unparsed)", "Detected; importer not installed", "The file is not a valid Wavefront OBJ mesh supported by this build."));
        }
        else if (extension.Equals(".gltf", StringComparison.OrdinalIgnoreCase) ||
                 extension.Equals(".glb", StringComparison.OrdinalIgnoreCase))
        {
            if (GltfMeshReader.TryRead(fullPath, out var gltfMesh, out var gltfError))
            {
                var format = extension.Equals(".glb", StringComparison.OrdinalIgnoreCase)
                    ? "glTF 2.0 binary"
                    : "glTF 2.0 JSON";
                var animationSummary = gltfMesh.Animations.Count == 0
                    ? " No node-transform animation clips were found."
                    : $" {gltfMesh.Animations.Count} animation clip(s) are available for viewport playback and glTF/GLB export.";
                results.Add(new(
                    Path.GetFileName(fullPath),
                    fullPath,
                    AssetKind.Mesh,
                    format,
                    "Preview/export supported",
                    "glTF 2.0 triangle mesh detected. Preview and export preserve supported mesh groups, materials, UV coordinates, and node transforms." +
                    animationSummary +
                    " JSON glTF supports one local or base64 buffer."));
            }
            else
            {
                results.Add(new(
                    Path.GetFileName(fullPath),
                    fullPath,
                    AssetKind.Other,
                    extension.TrimStart('.').ToUpperInvariant(),
                    "Detected; unsupported or malformed glTF",
                    $"The glTF 2.0 mesh or animation is malformed or unsupported: {gltfError}"));
            }
        }
        else if (extension.Equals(".stl", StringComparison.OrdinalIgnoreCase))
        {
            if (StlMeshReader.TryRead(fullPath, out _))
                results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Mesh, "STL", "Preview/export supported", "ASCII and binary STL triangle geometry detected. STL does not carry standard UV coordinates, material assignments, or named submeshes."));
            else
                results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Other, "STL", "Detected; malformed or unsupported STL", "The file is not a valid ASCII or binary STL triangle mesh supported by this build."));
        }
        else if (extension.Equals(".ply", StringComparison.OrdinalIgnoreCase))
        {
            if (PlyMeshReader.TryRead(fullPath, out _))
                results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Mesh, "PLY", "Preview/export supported", "ASCII and binary PLY triangle geometry detected. Supported vertex UVs and face material_index groups are preserved."));
            else
                results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Other, "PLY", "Detected; malformed or unsupported PLY", "The file does not use a supported PLY 1.0 ASCII or binary vertex/face layout."));
        }
        else if (extension.Equals(".prm", StringComparison.OrdinalIgnoreCase) || extension.Equals(".i-p", StringComparison.OrdinalIgnoreCase))
        {
            var format = extension.Equals(".prm", StringComparison.OrdinalIgnoreCase) ? "Re-Volt PRM" : "Re-Volt intermediate PRM";
            results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Mesh, format, "Preview/export supported", "Re-Volt polygon mesh detected. Select it to preview or export."));
        }
        else if (TextureExtensions.Contains(extension))
        {
            var description = extension.Equals(".tga", StringComparison.OrdinalIgnoreCase)
                ? "TGA texture detected. Standard uncompressed and RLE true-color or grayscale images can be previewed; original-file export is preserved."
                : extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
                    ? "WebP texture detected. It can be previewed through the bundled SkiaSharp decoder; original-file export is preserved."
                    : "Texture file detected. Select it to preview when the image format is supported by WPF.";
            results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Texture, extension.TrimStart('.').ToUpperInvariant(), "Texture found", description));
        }
        else if (DetectTextureFormat(fullPath) is { } detectedTextureFormat)
        {
            results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Texture, detectedTextureFormat, "Texture found", "Texture file detected by its binary signature. Select it to preview when the image format is supported by WPF."));
        }
        else if (UnsupportedMeshExtensions.Contains(extension))
        {
            results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Other, extension.TrimStart('.').ToUpperInvariant(), "Detected; importer not installed", "This standard model format is recognized but is not yet importable by this build."));
        }
        else if (HasSignature(fullPath, 0x4B, 0x41, 0x50, 0x47))
        {
            results.Add(new(
                Path.GetFileName(fullPath),
                fullPath,
                AssetKind.Other,
                "Fastlane KAPG",
                "Detected; importer not installed",
                "KAPG container signature detected, but its payload encoding is not decoded by this build."));
        }
        else if (RevoltPrmReader.TryRead(fullPath, out _))
        {
            results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Mesh, "Re-Volt PRM (detected)", "Preview/export supported", "Re-Volt polygon mesh detected by its binary structure. Select it to preview or export."));
        }
        else if (ObjMeshReader.TryRead(fullPath, out _))
        {
            results.Add(new(Path.GetFileName(fullPath), fullPath, AssetKind.Mesh, "OBJ (detected)", "Preview/export supported", "Wavefront OBJ mesh detected by its text structure. Select it to preview or export."));
        }
    }

    private static void GatherExtractedFiles(
        string extractRoot,
        List<AssetEntry> results,
        string workspace,
        HashSet<string> visited,
        int depth,
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(extractRoot, "*", SearchOption.AllDirectories))
            GatherFiles(file, results, workspace, visited, depth + 1, progress, cancellationToken);
    }

    private static void MarkUnrealPackagesVisited(string path, HashSet<string> visited, CancellationToken cancellationToken)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(path));
        if (root is null || !Directory.Exists(root))
            return;

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (UnrealAssetExtractor.IsCandidatePath(file))
                visited.Add(Path.GetFullPath(file));
        }
    }

    private static void ExtractZip(
        string archivePath,
        string destination,
        List<AssetEntry> results,
        string workspace,
        HashSet<string> visited,
        int depth,
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > 20000) throw new InvalidDataException("Archive contains too many entries (limit: 20,000).");
        long totalExpanded = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;
            totalExpanded += entry.Length;
            if (totalExpanded > 2L * 1024 * 1024 * 1024) throw new InvalidDataException("Archive expands beyond the 2 GiB safety limit.");

            var targetPath = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
            if (!targetPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsafe ZIP entry detected: {entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, overwrite: true);
            GatherFiles(targetPath, results, workspace, visited, depth, progress, cancellationToken);
        }
    }

    private static string DecompressGzip(string compressedPath, string workspace, CancellationToken cancellationToken)
    {
        var sourceName = Path.GetFileName(compressedPath);
        var uncompressedName = Path.GetExtension(sourceName).Equals(".gz", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(sourceName)
            : sourceName;
        var outputExtension = Path.GetExtension(uncompressedName);
        var destination = Path.Combine(workspace, Guid.NewGuid().ToString("N") + outputExtension);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        using var source = File.OpenRead(compressedPath);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var output = File.Create(destination);
        CopyWithExpansionLimit(gzip, output, cancellationToken);
        return destination;
    }

    private static string DecompressZlib(string compressedPath, string workspace, CancellationToken cancellationToken)
    {
        var sourceName = Path.GetFileName(compressedPath);
        var outputExtension = Path.GetExtension(sourceName).Equals(".zlib", StringComparison.OrdinalIgnoreCase)
            ? Path.GetExtension(Path.GetFileNameWithoutExtension(sourceName))
            : Path.GetExtension(sourceName);
        var destination = Path.Combine(workspace, Guid.NewGuid().ToString("N") + outputExtension);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        using var source = File.OpenRead(compressedPath);
        using var zlib = new ZLibStream(source, CompressionMode.Decompress);
        using var output = File.Create(destination);
        CopyWithExpansionLimit(zlib, output, cancellationToken);
        return destination;
    }

    private static void CopyWithExpansionLimit(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long expanded = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            expanded += read;
            if (expanded > 2L * 1024 * 1024 * 1024)
                throw new InvalidDataException("Compressed file expands beyond the 2 GiB safety limit.");
            destination.Write(buffer, 0, read);
        }
    }

    private static bool HasSignature(string path, params byte[] signature)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length < signature.Length) return false;
        Span<byte> actual = stackalloc byte[signature.Length];
        return ReadPrefix(stream, actual) == actual.Length && actual.SequenceEqual(signature);
    }

    private static bool HasUnityBundleSignature(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[9];
        return stream.Read(signature) == signature.Length &&
               UnityBundleReader.HasBundleSignature(signature);
    }

    private static bool IsUnitySplitAsset(string path, out string basePath)
    {
        var name = Path.GetFileName(path);
        var marker = name.LastIndexOf(".split", StringComparison.OrdinalIgnoreCase);
        if (marker < 0 ||
            !int.TryParse(name.AsSpan(marker + ".split".Length), out _))
        {
            basePath = "";
            return false;
        }

        basePath = Path.Combine(Path.GetDirectoryName(path)!, name[..marker]);
        return true;
    }

    private static bool IsNfsNoLimitsBin(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        if (ReadPrefix(stream, header) != header.Length ||
            !header[..4].SequenceEqual("FORM"u8) ||
            !header[8..].SequenceEqual("MSTR"u8))
            return false;

        var declaredLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        return declaredLength == stream.Length - 8;
    }

    private static bool HasZlibHeader(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[2];
        if (ReadPrefix(stream, header) != header.Length) return false;
        var compressionMethod = header[0] & 0x0F;
        var windowSize = header[0] >> 4;
        var headerValue = (header[0] << 8) | header[1];
        return compressionMethod == 8 && windowSize <= 7 && headerValue % 31 == 0;
    }

    private static string? DetectTextureFormat(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        var read = ReadPrefix(stream, header);
        var bytes = header[..read];

        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "PNG";
        if (bytes.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return "JPEG";
        if (bytes.StartsWith("DDS "u8)) return "DDS";
        if (bytes.StartsWith("BM"u8)) return "BMP";
        if (bytes.StartsWith("II*\0"u8) || bytes.StartsWith("MM\0*"u8)) return "TIFF";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)) return "WEBP";
        if (bytes.StartsWith(new byte[] { 0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB })) return "KTX2";
        if (bytes.StartsWith(new byte[] { 0xAB, 0x4B, 0x54, 0x58, 0x20, 0x31, 0x31, 0xBB })) return "KTX";
        return null;
    }

    private static int ReadPrefix(Stream stream, Span<byte> buffer)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = stream.Read(buffer[totalRead..]);
            if (read == 0) break;
            totalRead += read;
        }
        return totalRead;
    }
}
