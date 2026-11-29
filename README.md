# MeshHunter

MeshHunter is a Windows-only WPF starter application for scanning game asset files, previewing supported meshes, and exporting models.

## Current features

- File menu with Import, Export, and Exit; high-contrast View filters for All, Mesh, Texture, and Others; Help > About includes usage guidance and the experimental-use disclaimer
- MeshHunter v0.3.0 is shown in the window title; an original target-inspired icon is used for the window and Windows executable
- Import files or scan a folder; Analyze lists discovered assets in the left pane
- ZIP extraction with path traversal protection, nested archive scanning, and entry/expanded-size limits
- ZIP, GZIP, and ZLIB signature/extension detection with decompression limits
- Raging Thunder FUFS and standalone PLZP extraction, including compressed `.bin` payloads; PIFF meshes, Polarbit PXC v19 scene models, and discovered PNG/DDS textures are scanned
- PXC v19 models inside a scene file are listed in a model dropdown for individual preview and export
- Preserve source object/submesh groups and material assignments in OBJ/MTL and grouped glTF/GLB exports; display supported groups separately in the mesh preview
- Asphalt 4 BAR ZLIB entry extraction, binary `.obj` mesh import, and structurally validated PNG/JPEG recovery from extensionless image collections
- Asphalt 7 ZIP-compatible `.bdae` package detection and extraction; the supplied version 851 BRES scene is not yet decoded because its record layout does not match the published version 779 parser
- Need for Speed No Limits length-prefixed gzip/M3G scene import, including vertex arrays, triangle strips, and texture coordinates; the sampled FORM/MSTR `.bin` companion contains animation/event metadata rather than mesh data
- Need for Speed No Limits SBIN `.sba` texture detection with validated embedded PNG preview; exporting the selected SBA preserves the original container
- PIFF, Re-Volt `.prm`, and intermediate `.i-p` mesh import, including structural detection when the file extension is unknown
- OBJ mesh preview with mouse-drag orbit and mouse-wheel zoom
- Preview selected textures, including standard uncompressed/RLE TGA true-color and grayscale images, and WPF-supported image formats
- Preserve UV coordinates from Wavefront OBJ, Asphalt binary OBJ, Re-Volt PRM, Raging Thunder PXC, and supported NFS No Limits M3G imports through OBJ, glTF 2.0 (`.gltf` + `.bin`), and binary glTF (`.glb`) export; formats without source group/material metadata receive one explicit default group/material
- Detect common texture extensions

## Run on Windows

Requirements: Windows 10/11, .NET 8 SDK, and Visual Studio 2022 with the .NET desktop development workload.

```powershell
dotnet restore
dotnet test
dotnet run --project src/MeshHunter/MeshHunter.csproj
```

## Scope

This milestone intentionally excludes Unity and Unreal Engine package analysis, and does not claim support for encrypted archives or arbitrary proprietary game containers. PIFF and Re-Volt `.prm`/`.i-p` meshes are parsed and previewable; Wavefront OBJ and Asphalt 4 binary `.obj` meshes are also supported. OBJ object/group names and MTL material data, Asphalt binary-OBJ material index groups, Raging Thunder PXC scene/draw groups and texture assignments, and NFS M3G named scene groups and appearance materials are preserved through OBJ/MTL and separate named glTF/GLB meshes and materials. PIFF and Re-Volt inputs do not expose reliable source material or submesh names in the supported layouts and therefore use one explicit default group/material. UV coordinates are preserved for OBJ, Asphalt binary OBJ, Re-Volt PRM, Raging Thunder PXC v19, and the supported NFS No Limits M3G layout. Raging Thunder 1 PIFF geometry and PNG textures are extracted; Raging Thunder 2 PXC v19 scene models and DDS/PNG textures are extracted from FUFS archives. Asphalt 4 BAR entries are unpacked only when their ZLIB encoding validates; its proprietary `.p` and `.RLE` assets remain unsupported. Asphalt 7 `.bdae` ZIP-compatible packages and their BRES scene payloads are detected/extracted, but the supplied v851 geometry, indices, and materials remain unsupported: its 60-byte 32-bit-offset header and metadata tables do not match the published v779 parser's non-beta 80-byte 64-bit-offset record layout. The sampled Need for Speed No Limits `.m3g` files import mesh geometry, UVs, 242 car groups/17 materials and 13 wheel groups/3 materials from their gzip-wrapped IM3M3G object graphs; the paired FORM/MSTR `.bin` sample contains animation/event metadata and is not required for mesh extraction. SBIN `.sba` texture containers are previewed from validated embedded PNG images and exported unchanged. Standard uncompressed/RLE TGA true-color and grayscale images can be previewed; other texture formats preview when WPF supports them. Fastlane Street Racing KAPG files and Ridge Racer Accelerated `.dat` samples are detected as unsupported or remain unidentified because their model/texture payload formats are unresolved. FBX import, STL, PLY, DAE, and Midtown Madness `.p3d` are not yet supported; glTF and GLB are export-only. Re-Volt PRM files contain mesh geometry and texture references, not embedded texture images; common standalone texture files are detected and can be exported unchanged.

The `IAssetFormatPlugin` and `IModelExporter` interfaces provide extension points for adding readers and exporters incrementally. ZIP, GZIP, ZLIB, the validated Asphalt BAR subset, and the sampled Raging Thunder FUFS variants are the supported container/compression formats at this stage.
