using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace MPMike;

public partial class MainWindow : Window
{
    // ------------------------------------------------------------------ constants

    /// <summary>File extensions the viewer accepts (Avalonia's Bitmap cannot decode SVG).</summary>
    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };

    private const double MinZoom = 0.02;
    private const double MaxZoom = 16.0;
    private const double ZoomFactor = 1.2;   // multiplicative steps feel smoother than additive ones
    private const int MaxRecents = 12;

    // Cursors are created once and reused instead of being allocated on every change.
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor PanningCursor = new(StandardCursorType.SizeAll);

    private static readonly string RecentsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MPMike", "recents.json");

    // ------------------------------------------------------------------ state

    private ThumbItem[] _items = Array.Empty<ThumbItem>();
    private Bitmap? _currentBitmap;
    private string? _shownPath;            // image currently shown (or being loaded), avoids decoding it twice
    private int _loadVersion;                // incremented on every load so stale loads can be discarded

    private double _zoom = 1.0;              // 1.0 = 100% (one image pixel per device-independent pixel)
    private bool _fitMode = true;            // while true the image is re-fitted when the window resizes

    private bool _isPanning;
    private Point _panStart;
    private Vector _panOffsetStart;

    private readonly List<string> _recents = new();

    // ------------------------------------------------------------------ setup

    public MainWindow()
    {
        InitializeComponent();
        LoadRecents();
        WireEvents();
        UpdateStatus();
    }

    private void WireEvents()
    {
        // Toolbar
        btnOpen.Click += async (_, _) => await OpenFilesAsync();
        btnFolder.Click += async (_, _) => await OpenFolderAsync();
        btnRecents.Click += (_, _) => ShowRecents();
        btnZoomIn.Click += (_, _) => SetZoom(_zoom * ZoomFactor);
        btnZoomOut.Click += (_, _) => SetZoom(_zoom / ZoomFactor);
        btnFit.Click += (_, _) => FitToWindow();
        btnActual.Click += (_, _) => SetZoom(1.0);
        btnGrab.IsCheckedChanged += (_, _) => UpdateCursor();

        // Thumbnail list: thumbnails are decoded only for realized (visible) containers
        ThumbList.SelectionChanged += OnSelectionChanged;
        ThumbList.ContainerPrepared += OnContainerPrepared;
        ThumbList.ContainerClearing += OnContainerClearing;

        // Viewer: pan, wheel zoom, double click, re-fit on resize
        MainScroll.PointerPressed += OnPanPressed;
        MainScroll.PointerMoved += OnPanMoved;
        MainScroll.PointerReleased += OnPanReleased;
        MainScroll.PointerCaptureLost += (_, _) => EndPan();
        MainScroll.PointerWheelChanged += OnWheel;
        MainScroll.DoubleTapped += OnDoubleTapped;
        MainScroll.ScrollChanged += (_, _) => UpdateCursor();
        MainScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty && _fitMode) FitToWindow();
        };

        // Drag and drop (files and folders dropped from the file manager)
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // Tunnel so shortcuts work no matter which control has focus
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);

        // Files passed by the OS ("Open with", double-click, command line)
        Opened += async (_, _) => await OpenFromArgsAsync();

        Closed += (_, _) => Cleanup();
    }

    // ------------------------------------------------------------------ opening images

    private async Task OpenFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose Images",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Images")
                {
                    Patterns = SupportedExtensions.Select(x => "*" + x).ToArray(),
                    MimeTypes = new[] { "image/*" },
                    AppleUniformTypeIdentifiers = new[] { "public.image" }
                }
            }
        });

        // Cancelled dialog: keep whatever is currently loaded
        if (files.Count == 0) return;

        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        await LoadPathsAsync(paths);
    }

    private async Task OpenFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose Folder",
            AllowMultiple = false
        });

        if (folders.Count == 0) return;
        await LoadPathsAsync(await ResolvePathsAsync(folders));
    }

    /// <summary>
    /// Turns files and folders into a flat list of supported image paths.
    /// Folders are searched recursively. File system work runs off the UI thread.
    /// </summary>
    private static Task<List<string>> ResolvePathsAsync(IEnumerable<IStorageItem> items)
    {
        // Resolve local paths on the calling thread; the storage items may not be safe to touch later.
        var localPaths = items.Select(i => i.TryGetLocalPath()).OfType<string>().ToList();

        return Task.Run(() =>
        {
            var result = new List<string>();
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };

            foreach (var path in localPaths)
            {
                if (Directory.Exists(path))
                {
                    result.AddRange(Directory
                        .EnumerateFiles(path, "*", options)
                        .Where(IsSupported)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                }
                else if (IsSupported(path))
                {
                    result.Add(path);
                }
            }

            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        });
    }

    private static bool IsSupported(string path) => SupportedExtensions.Contains(Path.GetExtension(path));

    // ------------------------------------------------------------------ command line patterns

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly char[] WildcardChars = { '*', '?' };

    /// <summary>
    /// Turns command line arguments into image paths. Supported arguments:
    /// a single file, several files, a folder (only when it is the sole argument),
    /// wildcards (<c>*</c>, <c>*.png</c>, <c>photo_??.jpg</c>) and brace lists
    /// (<c>{*.png,*.jpg,*.webp}</c>, <c>*.{png,jpg}</c>) with any number of items.
    /// The shell usually expands unquoted wildcards itself; quoted ones reach us as text and are expanded here.
    /// Wildcards apply to file names only, matching is case-insensitive and non-image files are ignored.
    /// </summary>
    private static (List<string> Files, bool SingleFile) ResolveArgs(string[] args)
    {
        var result = new List<string>();
        var singleFile = false;

        foreach (var raw in args)
        {
            // "\," is how a comma is escaped in the shell to stop it from splitting {a,b} itself.
            var arg = raw.Replace("\\,", ",");
            if (arg.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                arg = new Uri(arg).LocalPath;

            // A real file always wins (even if its name contains * or {).
            if (File.Exists(arg))
            {
                if (IsSupported(arg))
                {
                    result.Add(Path.GetFullPath(arg));
                    singleFile = args.Length == 1;
                }
                continue;
            }

            // Folders are only expanded when passed alone, so "mciv *" does not pull in sub folders.
            if (Directory.Exists(arg))
            {
                if (args.Length == 1) result.AddRange(ImagesIn(arg));
                continue;
            }

            foreach (var pattern in ExpandBraces(arg))
            {
                if (File.Exists(pattern))
                {
                    if (IsSupported(pattern)) result.Add(Path.GetFullPath(pattern));
                }
                else if (pattern.IndexOfAny(WildcardChars) >= 0)
                {
                    result.AddRange(ExpandWildcards(pattern));
                }
            }
        }

        var files = result.Distinct(PathComparer).ToList();
        return (files, singleFile && files.Count == 1);
    }

    private static IEnumerable<string> ImagesIn(string dir)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true };
        return Directory.EnumerateFiles(dir, "*", options)
            .Where(IsSupported)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(Path.GetFullPath);
    }

    /// <summary>Expands one wildcard pattern (file name part only) inside its folder.</summary>
    private static IEnumerable<string> ExpandWildcards(string pattern)
    {
        var dir = Path.GetDirectoryName(pattern);
        if (string.IsNullOrEmpty(dir)) dir = Directory.GetCurrentDirectory();

        var namePattern = Path.GetFileName(pattern);
        if (namePattern.Length == 0 || !Directory.Exists(dir)) return Array.Empty<string>();

        var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true };
        return Directory.EnumerateFiles(dir, namePattern, options)
            .Where(IsSupported)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(Path.GetFullPath);
    }

    /// <summary>
    /// Shell-style brace expansion: "{*.png,*.jpg}" -> "*.png", "*.jpg"; "a/*.{png,gif}" -> "a/*.png", "a/*.gif".
    /// Supports any number of items and nested groups. Unbalanced braces are treated as plain text.
    /// </summary>
    private static IEnumerable<string> ExpandBraces(string text)
    {
        var open = text.IndexOf('{');
        if (open < 0)
        {
            yield return text;
            yield break;
        }

        // Find the matching closing brace
        var depth = 0;
        var close = -1;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}' && --depth == 0)
            {
                close = i;
                break;
            }
        }

        if (close < 0)
        {
            yield return text;
            yield break;
        }

        var prefix = text[..open];
        var suffix = text[(close + 1)..];
        var body = text[(open + 1)..close];

        // Split the body on top-level commas only
        var parts = new List<string>();
        depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '{') depth++;
            else if (body[i] == '}') depth--;
            else if (body[i] == ',' && depth == 0)
            {
                parts.Add(body[start..i].Trim());
                start = i + 1;
            }
        }
        parts.Add(body[start..].Trim());

        foreach (var part in parts)
            foreach (var expanded in ExpandBraces(prefix + part + suffix))
                yield return expanded;
    }

    /// <summary>
    /// Opens the image files passed on the command line (this is how the OS hands over a file
    /// when the user double-clicks an image or chooses "Open with"). One file loads its whole
    /// folder with that file selected, like a regular image viewer; several files load as a set.
    /// </summary>
    private async Task OpenFromArgsAsync()
    {
        var args = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Args;
        if (args is null || args.Length == 0) return;

        try
        {
            // Wildcards, brace lists and folders are expanded off the UI thread.
            var (files, singleFile) = await Task.Run(() => ResolveArgs(args));

            if (files.Count == 0)
            {
                StatusFile.Text = $"No images found for: {string.Join(' ', args)}";
                return;
            }

            if (singleFile)
            {
                // One image: show it right away, then build the sidebar from its folder in the background.
                await ShowImageAsync(files[0]);
                await LoadFolderOfAsync(files[0]);
            }
            else
            {
                // A set (several files, a pattern or a folder): the first image is selected and shown.
                await LoadPathsAsync(files);
            }
        }
        catch (Exception ex)
        {
            StatusFile.Text = $"Could not open arguments: {ex.Message}";
        }
    }

    /// <summary>Replaces the current image list and selects the first image (or <paramref name="select"/>).</summary>
    private Task LoadPathsAsync(List<string> paths, string? select = null)
    {
        if (paths.Count == 0)
        {
            StatusFile.Text = "No supported images found.";
            return Task.CompletedTask;
        }

        RememberRecent(select ?? paths[0]);

        ReleaseItems();
        _items = paths.Select(p => new ThumbItem(p)).ToArray();
        ThumbList.ItemsSource = _items;

        var index = select is null
            ? 0
            : Math.Max(0, Array.FindIndex(_items, i => string.Equals(i.FilePath, select, StringComparison.OrdinalIgnoreCase)));

        ThumbList.SelectedIndex = index;   // triggers OnSelectionChanged -> ShowImageAsync
        ThumbList.ScrollIntoView(index);
        UpdateStatus();
        return Task.CompletedTask;
    }

    /// <summary>Loads every image in the same folder as <paramref name="filePath"/> and selects that file.</summary>
    private async Task LoadFolderOfAsync(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (dir is null || !Directory.Exists(dir)) return;

        var paths = await Task.Run(() => Directory
            .EnumerateFiles(dir)
            .Where(IsSupported)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList());

        await LoadPathsAsync(paths, filePath);
    }

    private void ReleaseItems()
    {
        foreach (var item in _items) item.ReleaseThumbnail();
        _items = Array.Empty<ThumbItem>();
    }

    // ------------------------------------------------------------------ thumbnails (lazy)

    private void OnContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        // A container was realized (scrolled into view): decode its thumbnail now.
        if (e.Index >= 0 && e.Index < _items.Length)
            _items[e.Index].RequestThumbnail();
    }

    private void OnContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        // A container was recycled (scrolled away): free its bitmap to keep memory flat.
        if (e.Container.DataContext is ThumbItem item)
            item.ReleaseThumbnail();
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Skip if this image is already on screen (e.g. opened directly before the folder list was built).
        if (ThumbList.SelectedItem is ThumbItem item
            && !string.Equals(item.FilePath, _shownPath, StringComparison.OrdinalIgnoreCase))
            _ = ShowImageAsync(item.FilePath);

        UpdateStatus();
    }

    // ------------------------------------------------------------------ main image

    private async Task ShowImageAsync(string path)
    {
        var version = ++_loadVersion;
        _shownPath = path;
        StatusFile.Text = $"Loading {Path.GetFileName(path)}...";

        Bitmap bitmap;
        try
        {
            // Decode on a background thread so large images never freeze the UI.
            bitmap = await Task.Run(() => new Bitmap(path));
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                _shownPath = null;   // allow retrying this image later
                StatusFile.Text = $"Cannot open {Path.GetFileName(path)}: {ex.Message}";
            }
            return;
        }

        // The user already picked another image while this one was decoding.
        if (version != _loadVersion)
        {
            bitmap.Dispose();
            return;
        }

        var old = _currentBitmap;
        _currentBitmap = bitmap;
        ImageContent.Source = bitmap;
        old?.Dispose();                       // release the previous bitmap's native memory right away

        EmptyState.IsVisible = false;
        Title = $"{Path.GetFileName(path)} - MPMike";
        StatusFile.Text = $"{Path.GetFileName(path)}  -  {bitmap.PixelSize.Width} x {bitmap.PixelSize.Height}";

        FitToWindow();
    }

    // ------------------------------------------------------------------ zoom

    /// <summary>Manual zoom. Leaves "fit" mode and keeps the point under <paramref name="anchor"/> stable.</summary>
    private void SetZoom(double value, Point? anchor = null)
    {
        _fitMode = false;
        ChangeZoom(value, anchor);
    }

    private void ChangeZoom(double value, Point? anchor)
    {
        if (_currentBitmap is null) return;

        var newZoom = Math.Clamp(value, MinZoom, MaxZoom);
        var viewport = MainScroll.Viewport;
        var a = anchor ?? new Point(viewport.Width / 2, viewport.Height / 2);
        var size = _currentBitmap.Size;

        // When the image is smaller than the viewport it is centered; account for that margin.
        double OldMargin(double view, double image) => Math.Max(0, (view - image * _zoom) / 2);
        var oldMx = OldMargin(viewport.Width, size.Width);
        var oldMy = OldMargin(viewport.Height, size.Height);
        var newMx = Math.Max(0, (viewport.Width - size.Width * newZoom) / 2);
        var newMy = Math.Max(0, (viewport.Height - size.Height * newZoom) / 2);

        // Image-space coordinate currently under the anchor
        var offset = MainScroll.Offset;
        var ix = (offset.X + a.X - oldMx) / _zoom;
        var iy = (offset.Y + a.Y - oldMy) / _zoom;

        _zoom = newZoom;
        ApplyZoom();
        MainScroll.UpdateLayout();   // extent must be updated before the offset can be set

        MainScroll.Offset = new Vector(ix * newZoom + newMx - a.X, iy * newZoom + newMy - a.Y);
        UpdateStatus();
    }

    /// <summary>Scales the image by giving it a real size (layout-based, so scrollbars stay correct).</summary>
    private void ApplyZoom()
    {
        if (_currentBitmap is null) return;

        var size = _currentBitmap.Size;
        ImageContent.Width = size.Width * _zoom;
        ImageContent.Height = size.Height * _zoom;

        // Smooth when shrinking, crisp pixels when zoomed far in.
        RenderOptions.SetBitmapInterpolationMode(
            ImageContent,
            _zoom >= 3 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
    }

    private void FitToWindow()
    {
        if (_currentBitmap is null) return;

        _fitMode = true;
        var area = MainScroll.Bounds.Size;
        if (area.Width < 8 || area.Height < 8) return;   // layout not ready yet; re-fit happens on resize

        var size = _currentBitmap.Size;
        var scale = Math.Min((area.Width - 2) / size.Width, (area.Height - 2) / size.Height);

        _zoom = Math.Clamp(Math.Min(scale, 1.0), MinZoom, MaxZoom);   // never upscale small images in "fit"
        ApplyZoom();
        MainScroll.Offset = new Vector(0, 0);
        UpdateStatus();
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_currentBitmap is null || e.Delta.Y == 0) return;

        // Wheel zooms around the mouse pointer (hold nothing, just scroll).
        var factor = e.Delta.Y > 0 ? ZoomFactor : 1 / ZoomFactor;
        SetZoom(_zoom * factor, e.GetPosition(MainScroll));
        e.Handled = true;
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_currentBitmap is null) return;

        if (_fitMode) SetZoom(1.0, e.GetPosition(MainScroll));
        else FitToWindow();
    }

    // ------------------------------------------------------------------ grab (pan)

    private void OnPanPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_currentBitmap is null) return;

        // Do not start a pan when the user is pressing a scrollbar.
        if (e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<ScrollBar>().Any()) return;

        var props = e.GetCurrentPoint(MainScroll).Properties;
        var leftPan = props.IsLeftButtonPressed && btnGrab.IsChecked == true;
        if (!leftPan && !props.IsMiddleButtonPressed) return;

        _isPanning = true;
        _panStart = e.GetPosition(MainScroll);
        _panOffsetStart = MainScroll.Offset;
        e.Pointer.Capture(MainScroll);   // keep receiving moves even outside the control
        UpdateCursor();
        e.Handled = true;
    }

    private void OnPanMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning) return;

        var p = e.GetPosition(MainScroll);
        MainScroll.Offset = new Vector(
            _panOffsetStart.X - (p.X - _panStart.X),
            _panOffsetStart.Y - (p.Y - _panStart.Y));
    }

    private void OnPanReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Captured == MainScroll) e.Pointer.Capture(null);
        EndPan();
    }

    private void EndPan()
    {
        if (!_isPanning) return;
        _isPanning = false;
        UpdateCursor();
    }

    private void UpdateCursor()
    {
        var canPan = _currentBitmap is not null
                     && btnGrab.IsChecked == true
                     && (MainScroll.Extent.Width > MainScroll.Viewport.Width + 0.5
                         || MainScroll.Extent.Height > MainScroll.Viewport.Height + 0.5);

        MainScroll.Cursor = _isPanning ? PanningCursor : canPan ? HandCursor : ArrowCursor;
    }

    // ------------------------------------------------------------------ drag and drop

    // Newer Avalonia versions replaced e.Data / DataFormats with e.DataTransfer / DataFormat.
    private static bool HasFiles(DragEventArgs e) => e.DataTransfer.Contains(DataFormat.File);

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (HasFiles(e)) DropOverlay.IsVisible = true;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var ok = HasFiles(e);
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.IsVisible = ok;   // also set here so the overlay never flickers between child controls
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => DropOverlay.IsVisible = false;

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;

        // Materialize now: the data object is only valid during the drop event.
        var items = e.DataTransfer.TryGetFiles()?.ToList();
        if (items is null || items.Count == 0) return;
        e.Handled = true;

        try
        {
            await LoadPathsAsync(await ResolvePathsAsync(items));
        }
        catch (Exception ex)
        {
            StatusFile.Text = $"Drop failed: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------ keyboard

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        switch (e.Key)
        {
            case Key.O when ctrl: _ = OpenFilesAsync(); break;
            case Key.Left: Step(-1); break;
            case Key.Right: Step(1); break;
            case Key.Add:
            case Key.OemPlus: SetZoom(_zoom * ZoomFactor); break;
            case Key.Subtract:
            case Key.OemMinus: SetZoom(_zoom / ZoomFactor); break;
            case Key.D0:
            case Key.NumPad0: FitToWindow(); break;
            case Key.D1:
            case Key.NumPad1: SetZoom(1.0); break;
            default: return;
        }

        e.Handled = true;
    }

    /// <summary>Selects the previous/next image.</summary>
    private void Step(int delta)
    {
        if (_items.Length == 0) return;

        var index = Math.Clamp(ThumbList.SelectedIndex + delta, 0, _items.Length - 1);
        ThumbList.SelectedIndex = index;
        ThumbList.ScrollIntoView(index);
    }

    // ------------------------------------------------------------------ recents

    private void LoadRecents()
    {
        try
        {
            if (!File.Exists(RecentsFile)) return;
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(RecentsFile));
            if (list is not null) _recents.AddRange(list.Take(MaxRecents));
        }
        catch
        {
            // A corrupt recents file must never prevent the app from starting.
        }
    }

    private void RememberRecent(string path)
    {
        _recents.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _recents.Insert(0, path);
        if (_recents.Count > MaxRecents) _recents.RemoveRange(MaxRecents, _recents.Count - MaxRecents);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecentsFile)!);
            File.WriteAllText(RecentsFile, JsonSerializer.Serialize(_recents));
        }
        catch
        {
            // Not being able to persist recents is not fatal.
        }
    }

    private void ShowRecents()
    {
        var flyout = new MenuFlyout();
        var existing = _recents.Where(File.Exists).ToList();

        if (existing.Count == 0)
            flyout.Items.Add(new MenuItem { Header = "No recent files", IsEnabled = false });

        foreach (var path in existing)
        {
            var item = new MenuItem { Header = Path.GetFileName(path) };
            ToolTip.SetTip(item, path);
            item.Click += async (_, _) => await LoadFolderOfAsync(path);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(btnRecents);
    }

    // ------------------------------------------------------------------ status / cleanup

    private void UpdateStatus()
    {
        ZoomText.Text = $"{_zoom * 100:0}%";
        StatusIndex.Text = _items.Length == 0 || ThumbList.SelectedIndex < 0
            ? string.Empty
            : $"{ThumbList.SelectedIndex + 1} / {_items.Length}";
    }

    private void Cleanup()
    {
        ReleaseItems();
        _currentBitmap?.Dispose();
        _currentBitmap = null;
    }
}

/// <summary>
/// One entry in the sidebar. The thumbnail is decoded lazily (only when the item becomes visible),
/// on a background thread, with limited parallelism, and freed again when the item scrolls away.
/// </summary>
public sealed class ThumbItem : INotifyPropertyChanged
{
    private const int DecodeWidth = 400;   // enough for a sharp thumbnail even when the sidebar is widened

    // Limits how many images are decoded at the same time.
    private static readonly SemaphoreSlim Gate = new(Math.Max(2, Environment.ProcessorCount));

    private Bitmap? _thumbnail;
    private CancellationTokenSource? _cts;

    public ThumbItem(string filePath)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
    }

    public string FilePath { get; }
    public string FileName { get; }

    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Starts decoding the thumbnail if it is not loaded or loading yet.</summary>
    public void RequestThumbnail() => _ = LoadThumbnailAsync();

    /// <summary>Cancels any pending decode and frees the bitmap.</summary>
    public void ReleaseThumbnail()
    {
        _cts?.Cancel();
        _cts = null;

        var old = _thumbnail;
        if (old is null) return;

        Thumbnail = null;
        old.Dispose();
    }

    private async Task LoadThumbnailAsync()
    {
        if (_thumbnail is not null || _cts is not null) return;

        var cts = _cts = new CancellationTokenSource();
        var token = cts.Token;

        try
        {
            await Gate.WaitAsync(token);

            Bitmap bitmap;
            try
            {
                // Decoding straight to a small width avoids ever holding the full-size image in memory.
                bitmap = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    using var stream = File.OpenRead(FilePath);
                    return Bitmap.DecodeToWidth(stream, DecodeWidth);
                }, token);
            }
            finally
            {
                Gate.Release();
            }

            if (token.IsCancellationRequested)
            {
                bitmap.Dispose();
                return;
            }

            Thumbnail = bitmap;
        }
        catch (OperationCanceledException)
        {
            // Item scrolled out of view before it was decoded: nothing to do.
        }
        catch
        {
            // Unreadable or corrupt file: keep the placeholder background.
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
        }
    }
}