using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Meshes;
using CUE4Parse_Conversion.Textures;
using SkiaSharp;

namespace MeshHunter.Services;

public readonly record struct UnrealExtractionSummary(
    string Format,
    int PackageCount,
    int MeshCount,
    int TextureCount,
    int SkippedCount,
    string? Error);

public static class UnrealAssetExtractor
{
    private const int MaxPackageFiles = 20_000;
    private const int MaxPackageExports = 20_000;
    private const int MaxProcessedExports = 100_000;
    private const int MaxExtractedAssets = 5_000;
    private const long MaxContainerBytes = 8L * 1024 * 1024 * 1024;
    private const long MaxPackageBytes = 512L * 1024 * 1024;
    private const long MaxSingleOutputBytes = 256L * 1024 * 1024;
    private const long MaxTotalOutputBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxTextureDimension = 16_384;
    private const long MaxTexturePixels = 64L * 1024 * 1024;
    private static readonly HashSet<string> UnrealExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pak", ".utoc", ".ucas", ".uasset", ".uexp", ".ubulk", ".umap"
    };

    public static EGame MaxSupportedEngineVersion => EGame.GAME_UE5_6;

    public static bool IsCandidatePath(string path) =>
        UnrealExtensions.Contains(Path.GetExtension(path));

    public static bool TryExtract(string path, string destination, out UnrealExtractionSummary summary)
    {
        summary = default;
        if (!IsCandidatePath(path))
            return false;

        var format = GetFormat(path);
        try
        {
            Directory.CreateDirectory(destination);
            var root = Directory.Exists(path)
                ? Path.GetFullPath(path)
                : Path.GetDirectoryName(Path.GetFullPath(path))!;
            var candidateFiles = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(file => UnrealExtensions.Contains(Path.GetExtension(file)))
                .Take(MaxPackageFiles + 1)
                .ToArray();
            if (candidateFiles.Length > MaxPackageFiles)
            {
                summary = new(format, 0, 0, 0, candidateFiles.Length,
                    $"The selected Unreal location contains more than {MaxPackageFiles:N0} package/container files; import was stopped by the file-count limit.");
                return true;
            }

            foreach (var containerPath in candidateFiles.Where(file =>
                         Path.GetExtension(file).Equals(".pak", StringComparison.OrdinalIgnoreCase) ||
                         Path.GetExtension(file).Equals(".utoc", StringComparison.OrdinalIgnoreCase)))
            {
                if (new FileInfo(containerPath).Length > MaxContainerBytes)
                {
                    summary = new(format, 0, 0, 0, 1,
                        $"Container '{Path.GetFileName(containerPath)}' exceeds the 8 GiB input limit.");
                    return true;
                }
            }

            var hasProjectFile = Directory.EnumerateFiles(root, "*.uproject", SearchOption.TopDirectoryOnly)
                .Any();
            using var provider = new DefaultFileProvider(
                root,
                SearchOption.AllDirectories,
                versions: new VersionContainer(MaxSupportedEngineVersion),
                pathComparer: StringComparer.OrdinalIgnoreCase);
            provider.Initialize();
            if (hasProjectFile)
            {
                foreach (var containerPath in candidateFiles.Where(file =>
                             Path.GetExtension(file).Equals(".pak", StringComparison.OrdinalIgnoreCase) ||
                             Path.GetExtension(file).Equals(".utoc", StringComparison.OrdinalIgnoreCase)))
                {
                    provider.RegisterVfs(containerPath);
                }
            }
            provider.PostMount();
            provider.LoadVirtualPaths();

            var packages = provider.Files.Values
                .Where(file => file.IsUePackage)
                .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                .Take(MaxPackageFiles + 1)
                .ToArray();
            if (packages.Length > MaxPackageFiles)
            {
                summary = new(format, packages.Length, 0, 0, packages.Length,
                    $"The selected Unreal location contains more than {MaxPackageFiles:N0} packages; import was stopped by the package-count limit.");
                return true;
            }
            if (packages.Length == 0)
            {
                summary = new(format, 0, 0, 0, 0,
                    "No readable Unreal package files were mounted. Check that companion .uexp/.ubulk/.ucas files are present and that the package is not encrypted.");
                return true;
            }

            var meshCount = 0;
            var textureCount = 0;
            var skippedCount = 0;
            long totalOutputBytes = 0;
            var errors = new List<string>();
            var outputIndex = 0;
            var processedExportCount = 0;
            var options = new ExporterOptions
            {
                MeshFormat = EMeshFormat.Gltf2,
                LodFormat = ELodFormat.FirstLod,
                ExportMaterials = true
            };

            foreach (var package in packages)
            {
                try
                {
                    var sourceBytes = GetPackageSourceBytes(provider, package);
                    if (sourceBytes > MaxPackageBytes)
                    {
                        skippedCount++;
                        AddError(errors,
                            $"{package.Path}: package and sidecar data exceed the 512 MiB input limit.");
                        continue;
                    }

                    var parsedPackage = provider.LoadPackage(package);
                    if (parsedPackage.ExportsLazy.Length > MaxPackageExports)
                    {
                        skippedCount++;
                        AddError(errors,
                            $"{package.Path}: package exceeds the {MaxPackageExports:N0}-export limit.");
                        continue;
                    }
                    foreach (var export in parsedPackage.GetExports())
                    {
                        if (processedExportCount >= MaxProcessedExports)
                        {
                            errors.Add($"The {MaxProcessedExports:N0}-export scan limit was reached.");
                            break;
                        }
                        processedExportCount++;
                        if (meshCount + textureCount >= MaxExtractedAssets)
                        {
                            errors.Add($"The {MaxExtractedAssets:N0}-asset extraction limit was reached.");
                            break;
                        }

                        try
                        {
                            if (export is UStaticMesh staticMesh)
                            {
                                var extractedMeshes = ExportMesh(
                                    new MeshExporter(staticMesh, options),
                                    package.Path,
                                    export.Name.ToString(),
                                    destination,
                                    ref outputIndex,
                                    ref totalOutputBytes);
                                meshCount += extractedMeshes;
                                if (extractedMeshes == 0)
                                    skippedCount++;
                            }
                            else if (export is USkeletalMesh skeletalMesh)
                            {
                                var extractedMeshes = ExportMesh(
                                    new MeshExporter(skeletalMesh, options),
                                    package.Path,
                                    export.Name.ToString(),
                                    destination,
                                    ref outputIndex,
                                    ref totalOutputBytes);
                                meshCount += extractedMeshes;
                                if (extractedMeshes == 0)
                                    skippedCount++;
                            }
                            else if (export is UTexture2D texture)
                            {
                                if (ExportTexture(
                                        texture,
                                        package.Path,
                                        destination,
                                        ref outputIndex,
                                        ref totalOutputBytes))
                                {
                                    textureCount++;
                                }
                                else
                                {
                                    skippedCount++;
                                }
                            }
                            else
                            {
                                skippedCount++;
                            }
                        }
                        catch (Exception exception) when (IsRecoverable(exception))
                        {
                            skippedCount++;
                            AddError(errors, $"{package.Path}: {exception.Message}");
                        }
                    }
                }
                catch (Exception exception) when (IsRecoverable(exception))
                {
                    skippedCount++;
                    AddError(errors, $"{package.Path}: {exception.Message}");
                }

                if (meshCount + textureCount >= MaxExtractedAssets ||
                    processedExportCount >= MaxProcessedExports)
                    break;
            }

            var error = errors.Count == 0 ? null : string.Join(" ", errors);
            summary = new(format, packages.Length, meshCount, textureCount, skippedCount, error);
            return true;
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            summary = new(format, 0, 0, 0, 1,
                $"Unreal package decoding stopped: {exception.Message}");
            return true;
        }
    }

    private static int ExportMesh(
        MeshExporter exporter,
        string packagePath,
        string objectName,
        string destination,
        ref int outputIndex,
        ref long totalOutputBytes)
    {
        var exported = 0;
        foreach (var mesh in exporter.MeshLods)
        {
            if (mesh.FileData.LongLength > MaxSingleOutputBytes ||
                totalOutputBytes + mesh.FileData.LongLength > MaxTotalOutputBytes)
            {
                throw new InvalidDataException("Decoded Unreal mesh exceeds the output-size safety limit.");
            }

            var outputName = CreateOutputName(packagePath, objectName, outputIndex++, ".glb");
            File.WriteAllBytes(Path.Combine(destination, outputName), mesh.FileData);
            totalOutputBytes += mesh.FileData.LongLength;
            exported++;
        }
        return exported;
    }

    private static bool ExportTexture(
        UTexture2D texture,
        string packagePath,
        string destination,
        ref int outputIndex,
        ref long totalOutputBytes)
    {
        var mip = texture.GetFirstMip();
        if (mip is null || mip.SizeX <= 0 || mip.SizeY <= 0 ||
            mip.SizeX > MaxTextureDimension || mip.SizeY > MaxTextureDimension ||
            (long)mip.SizeX * mip.SizeY > MaxTexturePixels)
        {
            throw new InvalidDataException("Unreal texture mip is missing or exceeds the 16,384-pixel dimension limit.");
        }

        using var bitmap = texture.Decode(mip, ETexturePlatform.DesktopMobile);
        if (bitmap is null)
            return false;
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        if (png is null || png.Size <= 0 ||
            png.Size > MaxSingleOutputBytes ||
            totalOutputBytes + png.Size > MaxTotalOutputBytes)
        {
            throw new InvalidDataException("Decoded Unreal texture exceeds the output-size safety limit.");
        }

        var outputName = CreateOutputName(packagePath, texture.Name.ToString(), outputIndex++, ".png");
        using (var stream = File.Create(Path.Combine(destination, outputName)))
            png.SaveTo(stream);
        totalOutputBytes += png.Size;
        return true;
    }

    private static string CreateOutputName(string packagePath, string objectName, int index, string extension)
    {
        var packageName = Path.GetFileNameWithoutExtension(packagePath);
        return $"{Sanitize(packageName)}_{Sanitize(objectName)}_{index:D5}{extension}";
    }

    private static string Sanitize(string value)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var safe = new string(value.Select(character =>
            invalidCharacters.Contains(character) || character is '/' or '\\' ? '_' : character).ToArray());
        return string.IsNullOrWhiteSpace(safe) ? "UnrealAsset" : safe;
    }

    private static string GetFormat(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".pak" => "Unreal PAK",
            ".utoc" or ".ucas" => "Unreal IoStore",
            ".uasset" or ".uexp" or ".ubulk" => "Unreal package",
            ".umap" => "Unreal map package",
            _ => "Unreal asset"
        };
    }

    private static long GetPackageSourceBytes(IFileProvider provider, GameFile package)
    {
        var total = package.Size;
        foreach (var extension in new[] { "uexp", "ubulk", "uptnl" })
        {
            if (provider.Files.TryGetValue($"{package.PathWithoutExtension}.{extension}", out var companion))
                total = checked(total + companion.Size);
        }
        return total;
    }

    private static bool IsRecoverable(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    private static void AddError(List<string> errors, string message)
    {
        if (errors.Count < 5)
            errors.Add(message);
    }
}
