# MPMike

A fast, lightweight, cross-platform image viewer built with [Avalonia UI](https://avaloniaui.net/) and C#.

Open images or whole folders, browse them in a thumbnail sidebar, zoom around the mouse pointer, pan by dragging, and drop files straight onto the window.

## Features

- **Thumbnail sidebar** with lazy loading: thumbnails are decoded only for visible items, in the background, and freed when they scroll out of view, so large folders stay light on memory.
- **Drag and drop** files or folders onto the window (folders are scanned recursively).
- **Grab to pan**: drag the image with the left mouse button (toggle with the *Grab* button). The middle mouse button always pans.
- **Zoom** with the mouse wheel (centered on the pointer), toolbar buttons or keyboard. Includes *Fit to window* and *100%*.
- **Recents**: the last 12 opened images are remembered; picking one opens its folder with that image selected.
- **Open folder** to load every supported image in a directory tree.
- **Non-blocking loading**: large images are decoded off the UI thread, and stale loads are discarded when you switch quickly.
- Resizable sidebar, status bar (file name, pixel size, position, zoom) and a dark purple theme.

## Supported formats

`.png` `.jpg` `.jpeg` `.bmp` `.gif` `.webp`

SVG is not supported, because Avalonia's `Bitmap` cannot decode it.

## Controls

| Action | How |
| --- | --- |
| Open images | `Open` button or `Ctrl+O` |
| Open a folder | `Folder` button |
| Previous / next image | `Left` / `Right` arrow |
| Zoom in / out | Mouse wheel, `+` / `-`, or the toolbar buttons |
| Fit to window | `0`, `Fit` button, or double-click when zoomed |
| Actual size (100%) | `1`, `100%` button, or double-click when fitted |
| Pan | Drag with the left mouse button (*Grab* on) or the middle mouse button |
| Open by drag and drop | Drop files or folders anywhere on the window |

## Requirements

- [.NET SDK](https://dotnet.microsoft.com/download) matching the target framework in `MPMike.csproj`
- Avalonia 11.3 or newer. The drag and drop code uses the `DataTransfer` API (`e.DataTransfer`, `DataFormat.File`).

## Build and run

```bash
dotnet restore
dotnet run
```

## Command line

After `install.sh` the command is `mciv` (during development use `dotnet run -- <arguments>`).

```bash
mciv photo.png                # one image (its folder is loaded in the sidebar)
mciv a.png b.jpg c.webp       # several images, the first one is shown
mciv '*'                      # every supported image in the current folder
mciv '*.png'                  # all PNG files
mciv '{*.png,*.jpg,*.webp}'   # any number of extensions
mciv '*.{png,jpg}'            # same idea with the braces after the dot
mciv ~/Pictures               # a folder (only when it is the sole argument)
```

Quote patterns so the app expands them instead of the shell (zsh would fail with "no matches found").
Unquoted `mciv *` and `mciv {*.png,*.jpg}` also work, because the shell expands them first; folders
inside that expansion are ignored. Wildcards apply to file names only and matching is case-insensitive.
Non-image files are always skipped.

## Install on Linux (image viewer integration)

```bash
bash install.sh              # publish, create the launcher and set MPMike as default for images
bash install.sh --uninstall  # remove everything
```

This copies the app to `~/.local/opt/mpmike`, creates `~/.local/share/applications/mpmike.desktop`
and registers MPMike for PNG, JPEG, BMP, GIF and WebP. Place a square `mpmike.png` next to
`install.sh` before installing to give it an icon. Opening an image from the file manager loads its
whole folder with that image selected.

## Project structure

```
MPMike/
├── MainWindow.axaml      # UI: toolbar, sidebar, viewer, status bar, drop overlay, styles
├── MainWindow.axaml.cs   # Logic: loading, zoom, pan, drag and drop, shortcuts, recents, ThumbItem
└── MPMike.csproj
```

`ThumbItem` (at the bottom of `MainWindow.axaml.cs`) is the sidebar item model. It handles lazy thumbnail decoding with a concurrency limit and cancellation.

## Data stored on disk

Recent files are saved as JSON in:

```
<ApplicationData>/MPMike/recents.json
```

(`%APPDATA%` on Windows, `~/.config` on most Linux distributions.) Deleting the file clears the list.

## Behavior notes

- Opening files, opening a folder or dropping items **replaces** the current list. Cancelling the file dialog keeps what is already loaded.
- The *Recents* entries open the whole folder of the chosen image (non-recursive).
- *Fit* never upscales small images; it only shrinks images that are larger than the window.
- Above 300% zoom, pixels are drawn crisp instead of smoothed.

## Ideas for the future

- Remember window size and sidebar width
- Slideshow mode
- Rotate and flip
- SVG support through a dedicated renderer

## License

No license has been chosen yet. Add a `LICENSE` file before publishing.