# MeshHunter

MeshHunter is a Windows-only WPF starter application for scanning game asset files, previewing supported meshes, and exporting models.

## Current features

- File menu with Import, Export, and Exit; high-contrast View filters for All, Mesh, Texture, and Others; Help > About includes usage guidance and the experimental-use disclaimer
- The current MeshHunter version is shown in the window title; an original target-inspired icon is used for the window and Windows executable
- Import files or scan a folder; Analyze shows progress and can be canceled while scanning between files and during bounded decompression
- Search discovered assets by name, format, path, or status; filter by asset kind and see visible/total result counts
- Recycled list virtualization keeps large discovered-asset lists lighter to render and scroll
- ZIP extraction with path traversal protection, nested archive scanning, and entry/expanded-size limits
- ZIP, GZIP, and ZLIB signature/extension detection with decompression limits
- Raging Thunder FUFS and standalone PLZP extraction, including compressed `.bin` payloads; PIFF meshes, Polarbit PXC v19 scene models, and discovered PNG/DDS textures are scanned
- PXC v19 models inside a scene file are listed in a model dropdown for individual preview and export
- Preserve source object/submesh groups and material assignments in OBJ/MTL and grouped glTF/GLB exports; display supported groups separately in the mesh preview
- Asphalt 4 BAR ZLIB entry extraction, binary `.obj` mesh import, and structurally validated PNG/JPEG recovery from extensionless image collections
- Asphalt 7 ZIP-compatible `.bdae` package detection and extraction; the supplied version 851 BRES scene is not yet decoded because its record layout does not match the published version 779 parser
- Unreal Engine PAK, IoStore `.utoc`/`.ucas`, and loose `.uasset`/`.uexp`/`.ubulk`/`.umap` package import through CUE4Parse; supported static/skeletal mesh exports are converted to GLB for preview and the existing OBJ/MTL/GLB export paths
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

This milestone does not claim support for encrypted archives or arbitrary proprietary game containers. PIFF and Re-Volt `.prm`/`.i-p` meshes are parsed and previewable; Wavefront OBJ and Asphalt 4 binary `.obj` meshes are also supported. OBJ object/group names and MTL material data, Asphalt binary-OBJ material index groups, Raging Thunder PXC scene/draw groups and texture assignments, and NFS M3G named scene groups and appearance materials are preserved through OBJ/MTL and separate named glTF/GLB meshes and materials. PIFF and Re-Volt inputs do not expose reliable source material or submesh names in the supported layouts and therefore use one explicit default group/material. UV coordinates are preserved for OBJ, Asphalt binary OBJ, Re-Volt PRM, Raging Thunder PXC v19, and the supported NFS No Limits M3G layout. Raging Thunder 1 PIFF geometry and PNG textures are extracted; Raging Thunder 2 PXC v19 scene models and DDS/PNG textures are extracted from FUFS archives. Asphalt 4 BAR entries are unpacked only when their ZLIB encoding validates; its proprietary `.p` and `.RLE` assets remain unsupported. Asphalt 7 `.bdae` ZIP-compatible packages and their BRES scene payloads are detected/extracted, but the supplied v851 geometry, indices, and materials remain unsupported: its 60-byte 32-bit-offset header and metadata tables do not match the published v779 parser's non-beta 80-byte 64-bit-offset record layout. The sampled Need for Speed No Limits `.m3g` files import mesh geometry, UVs, 242 car groups/17 materials and 13 wheel groups/3 materials from their gzip-wrapped IM3M3G object graphs; the paired FORM/MSTR `.bin` sample contains animation/event metadata and is not required for mesh extraction. SBIN `.sba` texture containers are previewed from validated embedded PNG images and exported unchanged. Standard uncompressed/RLE TGA true-color and grayscale images can be previewed; other texture formats preview when WPF supports them. Fastlane Street Racing KAPG files and Ridge Racer Accelerated `.dat` samples are detected as unsupported or remain unidentified because their model/texture payload formats are unresolved. FBX import, STL, PLY, DAE, and Midtown Madness `.p3d` are not yet supported; glTF JSON import is not implemented, while binary GLB import is limited to glTF 2.0 triangle primitives with one embedded buffer, float positions/UVs, integer triangle indices, and no scene-node transforms. Re-Volt PRM files contain mesh geometry and texture references, not embedded texture images; common standalone texture files are detected and can be exported unchanged.

### Unreal compatibility (library-backed; not sample-verified)

The app uses CUE4Parse 1.2.2 and CUE4Parse-Conversion 1.2.1, both Apache-2.0 and compatible with the project's .NET 8 target. CUE4Parse is an actively maintained C# Unreal package/archive parser used by FModel; it has no Unreal Editor or user-installed executable requirement. Its selected version table spans UE4 and UE5 through UE5.6; the importer chooses the UE5.6 version container. The newer dated CUE4Parse releases currently target .NET 10, so they are not included in this .NET 8 app. The parser packages add a sizeable dependency set for archive codecs, cryptography, image/mesh conversion, and native integration.

PAK and IoStore containers are mounted together with neighboring containers and loose package sidecars. `.uasset` and `.umap` packages are parsed with available `.uexp`, `.ubulk`, and `.uptnl` companions. Static and skeletal mesh exports use the first LOD and convert to binary glTF; the GLB reader carries triangle groups, section/material names, and UV channel 0 into MeshHunter's OBJ/MTL and GLB exporters. The conversion library does not carry Unreal material graphs or texture assignments through this path; decodable `UTexture2D` first mips are emitted separately as PNG. Other Unreal object types, non-2D texture forms, and unsupported mesh payloads are skipped and counted. A `.umap` is a scene/object-reference package, not a mesh file; this importer does not resolve its external references by itself.

This repository has no Unreal game samples, so there is no real PAK/IoStore/package extraction or engine-version sample test yet. A package being recognized or mounted is not proof that its meshes or textures decode. Encrypted containers without keys, missing companions or mappings, malformed packages, unsupported codecs, and unsupported export types are reported as unavailable/skipped; there is no key-entry UI. Import limits include 20,000 package/container files and exports per package, 100,000 exports scanned per import, 8 GiB per PAK/UTOC, 512 MiB of source bytes per package including sidecars, 5,000 exported assets, 256 MiB per exported mesh/texture, 2 GiB total exported data, and 16,384-pixel texture dimensions with a 64-million-pixel cap. These bounds constrain mounted inputs, package payloads, and generated outputs; they do not prove safety for every parser codec or game-specific payload. Real sample files with engine/game version details are required before claiming sample-verified coverage.

### Unity compatibility (sample-verified)

| Input family | Sample versions verified | Sample-backed result |
|---|---|---|
| Serialized files and extensionless files | Unity 4.6.1p5 / 4.6.3f1, serialized format 9 | Old files without embedded type trees use bundled Mesh/Texture2D layouts. The provided game-data folder yielded 360 OBJ mesh rows and 148 PNG texture rows. |
| Serialized files inside UnityWeb bundles | Unity 5.2.1p3, serialized format 15; UnityWeb bundle v3 | Compressed `.dat` samples produced individual OBJ/PNG rows. |
| Serialized files inside UnityFS bundles | Unity 2017.4.40f1, serialized format 17; UnityFS bundle v6 | `.Low.*` samples produced individual OBJ/PNG rows; the model sample yielded 17 meshes and 13 textures. |
| Numbered split serialized files | Unity 4.6.3f1, serialized format 9 | Complete `sharedassets0.split0–2` and `sharedassets1.split0–25` sets were combined; they yielded the Game HUD texture and 31 meshes/9 textures respectively. |

These are the engine and serialized-file versions exercised by supplied samples, not a claim that every engine release sharing a format number is compatible. The serialized-file header/parser currently accepts format numbers 9–21, but only 9, 15, and 17 have sample-backed extraction tests; format versions 10–14, 16, and 18–21 remain unverified. Unity 4.6 no-type-tree fallback layouts are scoped to the observed 4.6.1p5/4.6.3f1 Mesh and Texture2D schemas. Unity bundle support is limited to UnityWeb/UnityRaw v3 and UnityFS v6; UnityWeb v3 and UnityFS v6 are the bundle versions covered by the provided tests. Later UnityFS generations, other bundle signatures/versions, and unobserved compression variants are not claimed as supported.

The bounded decompression implementation handles raw UnityRaw v3 content and UnityFS block methods 0 (uncompressed), 1 (LZMA), and 2/3 (LZ4 block variants). The provided UnityWeb and UnityFS samples exercise the paths in the sample suite; this does not establish support for all game-specific or future codecs. Texture decoding is limited to the implemented formats Alpha8 (1), RGB24 (3), RGBA32 (4), ARGB32 (5), RGB565 (7), RGBA4444 (13), ETC1 (34), and ETC2 RGBA (47); the Romanian Racing 2 folder exercised the first seven formats except ETC2 RGBA. Supported Mesh geometry preserves available vertex positions, UVs, and submesh groups. Complete numbered splits are assembled when `.split0` contains the serialized header and every required consecutive chunk is present; referenced sidecar data still needs its companion resource files.

The newly supplied `sharedassets0.assets.split0`–`split2` set declares and provides the full 2,181,248-byte Unity 4.6 serialized file; its `Game HUD` Texture2D is exported. The newly supplied `sharedassets1.assets.split0`–`split25` chunks likewise match their declared 26,568,548-byte file and export 31 meshes plus 9 textures; the companion `.resS` was present, though these texture payloads are inline. By contrast, the earlier `sharedassets0.assets.split0`–`split4` set is a different Unity v17 file declaring 75,716,316 bytes and is incomplete (5,242,880 bytes supplied). `sharedassets3.assets.resS` has no matching `sharedassets3.assets` index or split metadata in the supplied set, so it cannot be mapped to objects. Extensionless Unity 4.6 samples and `level0`–`level8` are serialized v9 files; together the listed hash/scene samples yielded 19 mesh entries and one texture. The supplied `sharedassets2.assets` contains only preload metadata.

UnityWeb LZMA streams, UnityFS LZMA data blocks/LZ4-compressed block info, and the sampled serialized-file payloads are decoded with bounded input and expansion sizes. Serialized files are accepted only for formats 9–21; tests cover formats 9, 15, and 17. This is not universal or latest-Unity coverage: other bundle versions/codecs, external resource layouts, texture formats, and Unity-specific object classes such as the sampled Substance payloads may remain unsupported. `.unity` scenes are handled only when they are serialized files containing supported embedded objects; referenced external assets still need their companion files. Partial `.splitN` sets cannot be decoded. The bundled Unity 4.6 class layouts were referenced from UnityPy 1.23.0 (MIT-licensed); UnityPy is not a runtime dependency. Supplied game files remain external test inputs. `AssetRipper.TextureDecoder` and `SharpCompress` are MIT-licensed dependencies.

The `IAssetFormatPlugin` and `IModelExporter` interfaces provide extension points for adding readers and exporters incrementally. ZIP, GZIP, ZLIB, the sampled UnityWeb/UnityFS variants, the validated Asphalt BAR subset, the sampled Raging Thunder FUFS variants, and library-backed Unreal PAK/IoStore packages are the supported container formats at this stage; Unreal extraction remains unverified against game samples.
