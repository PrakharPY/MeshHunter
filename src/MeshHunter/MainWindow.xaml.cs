using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MeshHunter.Models;
using MeshHunter.Services;
using FolderBrowserDialog = System.Windows.Forms.FolderBrowserDialog;
using MessageBox = System.Windows.MessageBox;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Point = System.Windows.Point;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using Color = System.Windows.Media.Color;

namespace MeshHunter;

public partial class MainWindow : Window
{
    private IReadOnlyList<AssetEntry> _assets = Array.Empty<AssetEntry>();
    private ICollectionView _assetView;
    private readonly List<string> _inputs = new();
    private readonly AssetAnalyzer _analyzer = new();
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "MeshHunter", Guid.NewGuid().ToString("N"));
    private readonly DispatcherTimer _searchDebounceTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _animationTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _animationClock = new();
    private CancellationTokenSource? _analysisCancellation;
    private Point _lastMousePosition;
    private bool _isOrbiting;
    private double _orbitYaw = 0.7;
    private double _orbitPitch = 0.45;
    private double _cameraDistance = 4;
    private Point3D _modelCenter = new(0, 0, 0);
    private string? _selectedPxcPath;
    private bool _updatingPxcModels;
    private string _assetFilter = "All";
    private string _assetSearchQuery = string.Empty;
    private ObjMesh? _previewMesh;
    private MeshAnimationClip? _activeAnimation;
    private MatrixTransform3D[] _nodeTransforms = [];
    private double _animationStartTime;
    private float _animationElapsed;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"MeshHunter v{ApplicationVersion} — Asset Inspector";
        _assetView = CollectionViewSource.GetDefaultView(_assets);
        _assetView.Filter = IsVisibleAsset;
        AssetList.ItemsSource = _assetView;
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RefreshAssetView();
        };
        _animationTimer.Tick += AnimationTimer_Tick;
        Directory.CreateDirectory(_workspace);
        Closed += (_, _) =>
        {
            _analysisCancellation?.Cancel();
            _searchDebounceTimer.Stop();
            StopAnimationPlayback();
            try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true); }
            catch { /* Temporary-file cleanup is best effort. */ }
        };
    }

    private static string ApplicationVersion =>
        typeof(MainWindow).Assembly.GetName().Version?.ToString(3)
        ?? throw new InvalidOperationException("The application version is not available.");

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var message = $"""
            MeshHunter v{ApplicationVersion}

            Usage:
            1. Import game files with File > Import, or choose a folder to scan.
            2. Select Analyze to find supported assets.
            3. Select a mesh or texture to preview it. Use File > Export or right-click assets to export supported files.

            Created by Prakhar Kumar Yadav

            This application is for experimental purposes only and not for commercial use.
            """;
        MessageBox.Show(this, message, $"About MeshHunter v{ApplicationVersion}", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Import game files or archives", Filter = "All files|*.*", Multiselect = true };
        if (dialog.ShowDialog(this) == true) AddInputs(dialog.FileNames);
    }

    private void ImportFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new FolderBrowserDialog { Description = "Choose a folder to scan", ShowNewFolderButton = false, UseDescriptionForTitle = true };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) AddInputs(new[] { dialog.SelectedPath });
    }

    private void AddInputs(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
            if (!_inputs.Contains(path, StringComparer.OrdinalIgnoreCase)) _inputs.Add(path);
        SourceText.Text = _inputs.Count == 0 ? "No input selected" : string.Join(Environment.NewLine, _inputs);
        StatusText.Text = $"{_inputs.Count} input location(s) ready to analyze.";
        ActivityText.Text = $"{_inputs.Count} input location(s) ready to analyze.";
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (_inputs.Count == 0) { Import_Click(sender, e); if (_inputs.Count == 0) return; }
        var inputs = _inputs.ToArray();
        using var cancellation = new CancellationTokenSource();
        _analysisCancellation = cancellation;
        SetAnalysisRunning(true);
        StatusText.Text = "Analyzing files…";
        ActivityText.Text = "Analyzing input locations…";
        try
        {
            IProgress<string> progress = new Progress<string>(message =>
            {
                ActivityText.Text = message;
                StatusText.Text = message;
            });
            var lastProgressAt = 0L;
            var hasReportedProgress = false;
            var results = await Task.Run(() => _analyzer.Analyze(inputs, _workspace, message =>
            {
                var now = Stopwatch.GetTimestamp();
                if (!hasReportedProgress || Stopwatch.GetElapsedTime(lastProgressAt, now) >= TimeSpan.FromMilliseconds(150))
                {
                    hasReportedProgress = true;
                    lastProgressAt = now;
                    progress.Report(message);
                }
            }, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            ActivityText.Text = "Loading discovered assets…";
            AssetList.SelectedItems.Clear();
            _assets = results;
            _assetView = CollectionViewSource.GetDefaultView(_assets);
            _assetView.Filter = IsVisibleAsset;
            AssetList.ItemsSource = _assetView;
            UpdateAssetCount();
            DetailsText.Text = $"Analysis complete. Found {_assets.Count} recognized asset(s): {_assets.Count(a => a.Kind == AssetKind.Mesh)} mesh(es), {_assets.Count(a => a.Kind == AssetKind.Texture)} texture(s), {_assets.Count(a => a.Kind == AssetKind.Other)} other or unavailable asset(s).";
            StatusText.Text = $"Analysis complete — {_assets.Count} asset(s) found.";
            ActivityText.Text = $"Loaded {_assets.Count} asset(s).";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText.Text = "Analysis canceled.";
            ActivityText.Text = "Analysis canceled. Existing discovered assets were kept.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Analysis failed.";
            ActivityText.Text = $"Analysis failed: {ex.Message}";
            MessageBox.Show(this, ex.Message, "MeshHunter analysis error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _analysisCancellation = null;
            SetAnalysisRunning(false);
        }
    }

    private void CancelAnalysis_Click(object sender, RoutedEventArgs e)
    {
        _analysisCancellation?.Cancel();
        CancelAnalysisButton.IsEnabled = false;
        StatusText.Text = "Canceling analysis…";
        ActivityText.Text = "Canceling analysis…";
    }

    private void SetAnalysisRunning(bool isRunning)
    {
        AnalyzeButton.IsEnabled = !isRunning;
        CancelAnalysisButton.IsEnabled = isRunning;
        ImportMenuItem.IsEnabled = !isRunning;
        ImportFilesButton.IsEnabled = !isRunning;
        ImportFolderButton.IsEnabled = !isRunning;
        AnalysisProgressBar.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AssetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selection = AssetList.SelectedItems.Cast<AssetEntry>().ToArray();
        if (selection.Length == 0)
        {
            ClearPxcModels();
            DetailsText.Clear();
            MeshVisual.Content = null;
            ResetAnimationControls();
            TextureVisual.Source = null;
            TextureVisual.Visibility = Visibility.Collapsed;
            MeshViewport.Visibility = Visibility.Visible;
            ActivityText.Text = "No assets selected.";
            return;
        }

        var meshes = selection.Where(asset => asset.Kind == AssetKind.Mesh).ToArray();
        ClearPxcModels();
        if (selection.Length == 1)
        {
            var asset = selection[0];
            DetailsText.Text = $"Name: {asset.Name}\nType: {asset.Kind}\nFormat: {asset.Format}\nStatus: {asset.Status}\nPath: {asset.Path}\n\n{asset.Description}";
            if (asset.Format == "Raging Thunder 2 PXC")
                ShowPxcModels(asset);
        }
        else
        {
            DetailsText.Text = $"{selection.Length} assets selected\n{meshes.Length} mesh(es), {selection.Count(asset => asset.Kind == AssetKind.Texture)} texture(s)\n\nRight-click the selection to export supported meshes and textures.";
        }

        if (meshes.Length == 0)
        {
            ResetAnimationControls();
            MeshVisual.Content = null;
            MeshViewport.Visibility = Visibility.Collapsed;
            if (selection.FirstOrDefault(asset => asset.Kind == AssetKind.Texture) is { } texture)
            {
                try
                {
                    ShowTexture(texture);
                    ActivityText.Text = $"Previewing texture: {texture.Name}";
                }
                catch (Exception ex)
                {
                    TextureVisual.Source = null;
                    ActivityText.Text = $"Could not preview texture: {ex.Message}";
                }
            }
            else
            {
                TextureVisual.Source = null;
                TextureVisual.Visibility = Visibility.Collapsed;
                ActivityText.Text = "Selection contains no previewable meshes or textures.";
            }
            return;
        }

        TextureVisual.Source = null;
        TextureVisual.Visibility = Visibility.Collapsed;
        MeshViewport.Visibility = Visibility.Visible;
        try
        {
            var asset = meshes[0];
            ActivityText.Text = $"Loading mesh preview: {asset.Name}";
            var mesh = GetSelectedMesh(asset);
            ShowMesh(mesh);
            ActivityText.Text = selection.Length == 1
                ? $"Loaded mesh: {asset.Name} ({mesh.GetEffectiveGroups().Count} groups)"
                : $"Loaded preview of {asset.Name}; {mesh.GetEffectiveGroups().Count} groups, {meshes.Length} mesh(es) selected.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not preview mesh: {ex.Message}";
            ActivityText.Text = $"Could not load mesh: {ex.Message}";
        }
    }

    private void AssetFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string filter }) return;
        _assetFilter = filter;
        foreach (var item in ViewMenu.Items.OfType<MenuItem>())
            item.IsChecked = string.Equals(item.Tag as string, filter, StringComparison.Ordinal);
        RefreshAssetView();
    }

    private void AssetSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _assetSearchQuery = AssetSearchBox.Text.Trim();
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void RefreshAssetView()
    {
        _assetView.Refresh();
        RemoveHiddenSelectedAssets();
        UpdateAssetCount();
    }

    private void RemoveHiddenSelectedAssets()
    {
        foreach (var asset in AssetList.SelectedItems.Cast<AssetEntry>().ToArray())
            if (!IsVisibleAsset(asset)) AssetList.SelectedItems.Remove(asset);
    }

    private void UpdateAssetCount()
    {
        var visibleCount = AssetList.Items.Count;
        AssetCountText.Text = visibleCount == _assets.Count
            ? $"{_assets.Count} assets"
            : $"{visibleCount} of {_assets.Count} assets";
    }

    private bool IsVisibleAsset(object item)
    {
        if (item is not AssetEntry asset) return false;
        var matchesKind = _assetFilter switch
        {
            "Mesh" => asset.Kind == AssetKind.Mesh,
            "Texture" => asset.Kind == AssetKind.Texture,
            "Others" => asset.Kind is not (AssetKind.Mesh or AssetKind.Texture),
            _ => true
        };
        if (!matchesKind) return false;

        return _assetSearchQuery.Length == 0 ||
               asset.Name.Contains(_assetSearchQuery, StringComparison.OrdinalIgnoreCase) ||
               asset.Format.Contains(_assetSearchQuery, StringComparison.OrdinalIgnoreCase) ||
               asset.Path.Contains(_assetSearchQuery, StringComparison.OrdinalIgnoreCase) ||
               asset.Status.Contains(_assetSearchQuery, StringComparison.OrdinalIgnoreCase);
    }

    private void ShowPxcModels(AssetEntry asset)
    {
        var models = RagingThunderPxcMeshReader.ReadModels(asset.Path);
        _selectedPxcPath = asset.Path;
        if (models.Count == 0) return;

        _updatingPxcModels = true;
        PxcModelSelector.ItemsSource = models;
        PxcModelSelector.SelectedIndex = 0;
        PxcModelSelector.Visibility = Visibility.Visible;
        ExportPxcModelButton.Visibility = Visibility.Visible;
        _updatingPxcModels = false;
        DetailsText.Text += $"\n\nModels in this file: {models.Count}. Choose a model from the dropdown to preview or export it.";
    }

    private void ClearPxcModels()
    {
        _updatingPxcModels = true;
        PxcModelSelector.ItemsSource = null;
        PxcModelSelector.SelectedIndex = -1;
        PxcModelSelector.Visibility = Visibility.Collapsed;
        ExportPxcModelButton.Visibility = Visibility.Collapsed;
        _selectedPxcPath = null;
        _updatingPxcModels = false;
    }

    private ObjMesh GetSelectedMesh(AssetEntry asset)
    {
        if (_selectedPxcPath is not null &&
            string.Equals(_selectedPxcPath, asset.Path, StringComparison.OrdinalIgnoreCase) &&
            PxcModelSelector.SelectedItem is RagingThunderPxcModel model)
            return model.Mesh;
        return MeshFormatReader.Read(asset.Path);
    }

    private void PxcModelSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingPxcModels || PxcModelSelector.SelectedItem is not RagingThunderPxcModel model)
            return;
        ShowMesh(model.Mesh);
        ActivityText.Text = $"Previewing model: {model.Name}";
    }

    private void ExportPxcModel_Click(object sender, RoutedEventArgs e)
    {
        if (PxcModelSelector.SelectedItem is not RagingThunderPxcModel model) return;
        var dialog = new SaveFileDialog
        {
            Title = "Export selected Raging Thunder model",
            FileName = GetSafeFileBaseName(model.Name) + ".obj",
            DefaultExt = ".obj",
            Filter = "Wavefront OBJ (*.obj)|*.obj|glTF JSON (*.gltf)|*.gltf|Binary glTF (*.glb)|*.glb",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();
            if (extension is not (".obj" or ".gltf" or ".glb")) extension = ".obj";
            var outputPath = Path.GetExtension(dialog.FileName).Equals(extension, StringComparison.OrdinalIgnoreCase)
                ? dialog.FileName
                : Path.ChangeExtension(dialog.FileName, extension);
            ExportMesh(model.Mesh, outputPath);
            StatusText.Text = $"Exported {outputPath}";
            ActivityText.Text = $"Exported model {model.Name} to {outputPath}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Export failed.";
            ActivityText.Text = $"Export failed: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void AssetList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(AssetList, source) is not ListBoxItem item ||
            item.IsSelected)
            return;

        AssetList.SelectedItems.Clear();
        item.IsSelected = true;
    }

    private void ShowMesh(ObjMesh mesh)
    {
        StopAnimationPlayback();
        _previewMesh = mesh;
        _activeAnimation = null;
        _animationElapsed = 0;
        _nodeTransforms = [];
        TextureVisual.Source = null;
        TextureVisual.Visibility = Visibility.Collapsed;
        MeshViewport.Visibility = Visibility.Visible;
        var modelGroup = new Model3DGroup();
        var nodeGroups = mesh.Nodes.Select(_ => new Model3DGroup()).ToArray();
        if (nodeGroups.Length > 0)
        {
            var localTransforms = MeshAnimationSampler.SampleLocalTransforms(mesh, null, 0);
            _nodeTransforms = nodeGroups.Select((_, index) =>
                new MatrixTransform3D(ToMediaMatrix(localTransforms[index]))).ToArray();
            for (var index = 0; index < nodeGroups.Length; index++)
            {
                nodeGroups[index].Transform = _nodeTransforms[index];
                var parent = mesh.Nodes[index].ParentIndex;
                if (parent is { } parentIndex)
                {
                    if (parentIndex < 0 || parentIndex >= nodeGroups.Length || parentIndex == index)
                        throw new InvalidDataException("Mesh hierarchy contains an invalid parent node.");
                    nodeGroups[parentIndex].Children.Add(nodeGroups[index]);
                }
                else if (mesh.SceneRoots.Count == 0 || mesh.SceneRoots.Contains(index))
                {
                    modelGroup.Children.Add(nodeGroups[index]);
                }
            }
        }

        foreach (var group in mesh.GetEffectiveGroups())
        {
            if (group.FirstIndex < 0 ||
                group.IndexCount <= 0 ||
                group.IndexCount % 3 != 0 ||
                (long)group.FirstIndex + group.IndexCount > mesh.Triangles.Count)
            {
                throw new InvalidDataException("Mesh group index range is outside its triangle array.");
            }

            var geometry = new MeshGeometry3D();
            var vertexMap = new Dictionary<int, int>();
            for (var i = group.FirstIndex; i < group.FirstIndex + group.IndexCount; i++)
            {
                var vertex = mesh.Triangles[i];
                if (vertex < 0 || vertex >= mesh.Vertices.Count)
                    throw new InvalidDataException("Mesh contains an invalid triangle index.");
                if (!vertexMap.TryGetValue(vertex, out var mapped))
                {
                    mapped = geometry.Positions.Count;
                    vertexMap.Add(vertex, mapped);
                    var (x, y, z) = mesh.Vertices[vertex];
                    geometry.Positions.Add(new Point3D(x, y, z));
                }
                geometry.TriangleIndices.Add(mapped);
            }
            geometry.Freeze();

            var color = mesh.GetMaterial(group.MaterialName).BaseColorFactor;
            var brush = new SolidColorBrush(Color.FromArgb(
                ToColorByte(color.A),
                ToColorByte(color.R),
                ToColorByte(color.G),
                ToColorByte(color.B)));
            brush.Freeze();
            var material = new DiffuseMaterial(brush);
            material.Freeze();
            var geometryModel = new GeometryModel3D(geometry, material) { BackMaterial = material };
            if (group.NodeIndex is { } nodeIndex)
            {
                if (nodeIndex < 0 || nodeIndex >= nodeGroups.Length)
                    throw new InvalidDataException("Mesh group references a node outside its hierarchy.");
                nodeGroups[nodeIndex].Children.Add(geometryModel);
            }
            else
            {
                modelGroup.Children.Add(geometryModel);
            }
        }
        if (modelGroup.Children.Count == 0)
            throw new InvalidDataException("Mesh contains no renderable groups.");
        if (nodeGroups.Length == 0)
            modelGroup.Freeze();
        MeshVisual.Content = modelGroup;

        var bounds = modelGroup.Bounds;
        _modelCenter = new Point3D(bounds.X + bounds.SizeX / 2, bounds.Y + bounds.SizeY / 2, bounds.Z + bounds.SizeZ / 2);
        var radius = Math.Sqrt(bounds.SizeX * bounds.SizeX + bounds.SizeY * bounds.SizeY + bounds.SizeZ * bounds.SizeZ) / 2;
        _cameraDistance = Math.Max(radius * 2.8, 1);
        _orbitYaw = 0.7;
        _orbitPitch = 0.45;
        UpdateCamera();
        ConfigureAnimationControls(mesh);
    }

    private void ConfigureAnimationControls(ObjMesh mesh)
    {
        AnimationClipSelector.ItemsSource = null;
        _activeAnimation = null;
        AnimationControls.Visibility = mesh.Animations.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (mesh.Animations.Count == 0)
        {
            AnimationTimeSlider.Maximum = 1;
            AnimationTimeSlider.Value = 0;
            AnimationTimeText.Text = "0.00 s";
            AnimationPlayButton.Content = "Play";
            return;
        }

        AnimationClipSelector.ItemsSource = mesh.Animations;
        AnimationClipSelector.SelectedIndex = 0;
    }

    private void ResetAnimationControls()
    {
        StopAnimationPlayback();
        _previewMesh = null;
        _activeAnimation = null;
        _nodeTransforms = [];
        AnimationClipSelector.ItemsSource = null;
        AnimationControls.Visibility = Visibility.Collapsed;
        AnimationTimeSlider.Minimum = 0;
        AnimationTimeSlider.Maximum = 1;
        AnimationTimeSlider.Value = 0;
        AnimationTimeText.Text = "0.00 s";
        AnimationPlayButton.Content = "Play";
    }

    private void AnimationClipSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AnimationClipSelector.SelectedItem is not MeshAnimationClip clip)
            return;
        StopAnimationPlayback();
        _activeAnimation = clip;
        _animationElapsed = 0;
        AnimationTimeSlider.Minimum = 0;
        AnimationTimeSlider.Maximum = Math.Max(clip.Duration, 0);
        AnimationTimeSlider.Value = 0;
        AnimationPlayButton.IsEnabled = clip.Duration > 0;
        AnimationPlayButton.Content = "Play";
        AnimationTimeText.Text = $"0.00 / {clip.Duration:0.00} s";
        ApplyAnimationAt(0);
    }

    private void AnimationTimeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_activeAnimation is null || _previewMesh is null)
            return;
        _animationElapsed = (float)AnimationTimeSlider.Value;
        AnimationTimeText.Text = $"{_animationElapsed:0.00} / {_activeAnimation.Duration:0.00} s";
        ApplyAnimationAt(_animationElapsed);
    }

    private void AnimationPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeAnimation is not { Duration: > 0 } clip)
            return;
        if (_animationTimer.IsEnabled)
        {
            StopAnimationPlayback();
            return;
        }

        _animationStartTime = _animationElapsed;
        _animationClock.Restart();
        _animationTimer.Start();
        AnimationPlayButton.Content = "Pause";
    }

    private void AnimationTimer_Tick(object? sender, EventArgs e)
    {
        if (_activeAnimation is not { Duration: > 0 } clip)
        {
            StopAnimationPlayback();
            return;
        }

        var duration = clip.Duration;
        var time = (_animationStartTime + _animationClock.Elapsed.TotalSeconds) % duration;
        AnimationTimeSlider.Value = time;
    }

    private void StopAnimationPlayback()
    {
        _animationTimer.Stop();
        _animationClock.Stop();
        AnimationPlayButton.Content = "Play";
    }

    private void ApplyAnimationAt(float time)
    {
        if (_previewMesh is null || _activeAnimation is null ||
            _nodeTransforms.Length != _previewMesh.Nodes.Count)
            return;
        var localTransforms = MeshAnimationSampler.SampleLocalTransforms(_previewMesh, _activeAnimation, time);
        for (var index = 0; index < localTransforms.Length; index++)
            _nodeTransforms[index].Matrix = ToMediaMatrix(localTransforms[index]);
    }

    private static Matrix3D ToMediaMatrix(System.Numerics.Matrix4x4 matrix) => new(
        matrix.M11, matrix.M12, matrix.M13, matrix.M14,
        matrix.M21, matrix.M22, matrix.M23, matrix.M24,
        matrix.M31, matrix.M32, matrix.M33, matrix.M34,
        matrix.M41, matrix.M42, matrix.M43, matrix.M44);

    private static byte ToColorByte(double component)
    {
        if (!double.IsFinite(component))
            throw new InvalidDataException("Mesh material contains a non-finite color component.");
        return (byte)Math.Round(Math.Clamp(component, 0, 1) * byte.MaxValue);
    }

    private void ShowTexture(AssetEntry asset)
    {
        var path = asset.PreviewPath ?? asset.Path;
        BitmapSource bitmap;
        if (Path.GetExtension(path).Equals(".tga", StringComparison.OrdinalIgnoreCase))
        {
            var decoded = TgaTextureReader.Read(path);
            bitmap = BitmapSource.Create(
                decoded.Width,
                decoded.Height,
                96,
                96,
                PixelFormats.Bgra32,
                null,
                decoded.BgraPixels,
                decoded.Width * 4);
        }
        else if (Path.GetExtension(path).Equals(".webp", StringComparison.OrdinalIgnoreCase))
        {
            var decoded = WebpTextureReader.Read(path);
            bitmap = BitmapSource.Create(
                decoded.Width,
                decoded.Height,
                96,
                96,
                PixelFormats.Bgra32,
                null,
                decoded.BgraPixels,
                decoded.Width * 4);
        }
        else
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            image.UriSource = new Uri(Path.GetFullPath(path));
            image.EndInit();
            bitmap = image;
        }

        bitmap.Freeze();
        TextureVisual.Source = bitmap;
        TextureVisual.Visibility = Visibility.Visible;
        MeshViewport.Visibility = Visibility.Collapsed;
    }

    private void UpdateCamera()
    {
        if (MeshViewport.Camera is not PerspectiveCamera camera) return;
        var horizontal = _cameraDistance * Math.Cos(_orbitPitch);
        camera.Position = new Point3D(
            _modelCenter.X + horizontal * Math.Sin(_orbitYaw),
            _modelCenter.Y + _cameraDistance * Math.Sin(_orbitPitch),
            _modelCenter.Z + horizontal * Math.Cos(_orbitYaw));
        camera.LookDirection = _modelCenter - camera.Position;
        camera.UpDirection = new Vector3D(0, 1, 0);
    }

    private void MeshViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isOrbiting = true;
        _lastMousePosition = e.GetPosition(MeshViewport);
        MeshViewport.CaptureMouse();
        e.Handled = true;
    }

    private void MeshViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isOrbiting = false;
        MeshViewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void MeshViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isOrbiting) return;
        var position = e.GetPosition(MeshViewport);
        var delta = position - _lastMousePosition;
        _lastMousePosition = position;
        _orbitYaw += delta.X * 0.01;
        _orbitPitch = Math.Clamp(_orbitPitch - delta.Y * 0.01, -1.45, 1.45);
        UpdateCamera();
    }

    private void MeshViewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _cameraDistance = Math.Clamp(_cameraDistance * (e.Delta > 0 ? 0.85 : 1.18), 0.05, 1_000_000);
        UpdateCamera();
        e.Handled = true;
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (AssetList.SelectedItem is not AssetEntry { Kind: AssetKind.Mesh } asset)
        {
            MessageBox.Show(this, "Select a supported mesh before exporting.", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Title = "Export mesh",
            FileName = Path.GetFileNameWithoutExtension(asset.Name) + ".obj",
            DefaultExt = ".obj",
            Filter = "Wavefront OBJ (*.obj)|*.obj|glTF JSON (*.gltf)|*.gltf|Binary glTF (*.glb)|*.glb",
            FilterIndex = 1,
            AddExtension = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var extension = dialog.FilterIndex switch
            {
                2 => ".gltf",
                3 => ".glb",
                _ => ".obj"
            };
            var outputPath = Path.GetExtension(dialog.FileName).Equals(extension, StringComparison.OrdinalIgnoreCase)
                ? dialog.FileName
                : Path.ChangeExtension(dialog.FileName, extension);
            var mesh = GetSelectedMesh(asset);
            var dropsAnimation = mesh.Animations.Count > 0 &&
                                 Path.GetExtension(outputPath).Equals(".obj", StringComparison.OrdinalIgnoreCase);
            ExportMesh(
                Path.GetExtension(outputPath).Equals(".obj", StringComparison.OrdinalIgnoreCase) && mesh.Nodes.Count > 0
                    ? MeshAnimationSampler.BakeRestPose(mesh)
                    : mesh,
                outputPath);
            StatusText.Text = $"Exported {outputPath}";
            ActivityText.Text = dropsAnimation
                ? $"Exported a static OBJ for {asset.Name}; OBJ does not preserve animation. Export as glTF or GLB to retain its clips."
                : $"Exported {asset.Name} to {outputPath}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Export failed.";
            ActivityText.Text = $"Export failed: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportSelectedMeshes_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string extension } ||
            extension is not (".obj" or ".gltf" or ".glb"))
            return;

        var selected = AssetList.SelectedItems.Cast<AssetEntry>()
            .Where(asset => asset.Kind == AssetKind.Mesh)
            .ToArray();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, "Select at least one supported mesh.", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new FolderBrowserDialog
        {
            Description = $"Choose a folder for the selected {extension} mesh export(s)",
            ShowNewFolderButton = true,
            UseDescriptionForTitle = true
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        try
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var omittedAnimations = false;
            foreach (var asset in selected)
            {
                var outputName = GetUniqueMeshFileName(Path.GetFileNameWithoutExtension(asset.Name), extension, dialog.SelectedPath, usedNames);
                var outputPath = Path.Combine(dialog.SelectedPath, outputName);
                var mesh = MeshFormatReader.Read(asset.Path);
                omittedAnimations |= extension == ".obj" && mesh.Animations.Count > 0;
                ExportMesh(
                    extension == ".obj" && mesh.Nodes.Count > 0
                        ? MeshAnimationSampler.BakeRestPose(mesh)
                        : mesh,
                    outputPath);
            }

            StatusText.Text = $"Exported {selected.Length} mesh(es) as {extension}.";
            ActivityText.Text = omittedAnimations
                ? $"Exported {selected.Length} mesh(es) as OBJ to {dialog.SelectedPath}; OBJ does not preserve animation. Export as glTF or GLB to retain clips."
                : $"Exported {selected.Length} selected mesh(es) as {extension} to {dialog.SelectedPath}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Export failed.";
            ActivityText.Text = $"Export failed: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportSelectedTextures_Click(object sender, RoutedEventArgs e)
    {
        var selected = AssetList.SelectedItems.Cast<AssetEntry>()
            .Where(asset => asset.Kind == AssetKind.Texture)
            .ToArray();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, "Select at least one texture.", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new FolderBrowserDialog
        {
            Description = "Choose a folder for the selected textures",
            ShowNewFolderButton = true,
            UseDescriptionForTitle = true
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        try
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in selected)
            {
                var extension = Path.GetExtension(asset.Path);
                if (string.IsNullOrEmpty(extension))
                    extension = GetTextureExtension(asset.Format);
                var outputName = GetUniqueFileName(Path.GetFileNameWithoutExtension(asset.Name), extension, dialog.SelectedPath, usedNames);
                File.Copy(asset.Path, Path.Combine(dialog.SelectedPath, outputName));
            }

            StatusText.Text = $"Exported {selected.Length} texture(s).";
            ActivityText.Text = $"Exported {selected.Length} selected texture(s) to {dialog.SelectedPath}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Export failed.";
            ActivityText.Text = $"Export failed: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void ExportMesh(ObjMesh mesh, string outputPath)
    {
        switch (Path.GetExtension(outputPath).ToLowerInvariant())
        {
            case ".obj":
                new ObjExporter().Export(mesh, outputPath);
                break;
            case ".gltf":
            case ".glb":
                new GltfExporter().Export(mesh, outputPath);
                break;
            default:
                throw new NotSupportedException("Choose OBJ, glTF, or GLB as the export format.");
        }
    }

    private static string GetUniqueMeshFileName(string name, string extension, string directory, HashSet<string> usedNames)
    {
        var baseName = GetSafeFileBaseName(name);
        var sidecarExtension = extension.ToLowerInvariant() switch
        {
            ".gltf" => ".bin",
            ".obj" => ".mtl",
            _ => null
        };
        for (var suffix = 1; ; suffix++)
        {
            var candidate = suffix == 1 ? baseName + extension : $"{baseName} ({suffix}){extension}";
            var sidecarName = sidecarExtension is null ? null : Path.ChangeExtension(candidate, sidecarExtension);
            if (usedNames.Contains(candidate) || File.Exists(Path.Combine(directory, candidate)) ||
                sidecarName is not null &&
                (usedNames.Contains(sidecarName) || File.Exists(Path.Combine(directory, sidecarName))))
                continue;

            usedNames.Add(candidate);
            if (sidecarName is not null)
                usedNames.Add(sidecarName);
            return candidate;
        }
    }

    private static string GetUniqueFileName(string name, string extension, string directory, HashSet<string> usedNames)
    {
        var baseName = GetSafeFileBaseName(name);
        var candidate = baseName + extension;
        var suffix = 2;
        while (!usedNames.Add(candidate) || File.Exists(Path.Combine(directory, candidate)))
            candidate = $"{baseName} ({suffix++}){extension}";
        return candidate;
    }

    private static string GetSafeFileBaseName(string name)
    {
        var baseName = string.Join("_", name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(baseName) ? "asset" : baseName;
    }

    private static string GetTextureExtension(string format) => format.ToUpperInvariant() switch
    {
        "JPEG" => ".jpg",
        "TIFF" => ".tif",
        "WEBP" => ".webp",
        "KTX2" => ".ktx2",
        "PNG" => ".png",
        "DDS" => ".dds",
        "BMP" => ".bmp",
        "KTX" => ".ktx",
        _ => ".texture"
    };

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
}
