# Image Canvas

A fast, portable image viewer for Windows with a zoomable canvas like the ComfyUI workspace. Drop in any number of images and they are joined side by side or on top of each other.

- One small `.exe`, nothing to install. Runs on 64-bit Windows 10 and 11.
- Drawn with Direct3D 11 in step with the display. Decoding, scaling and uploading happen on background threads.
- Files start loading while you are still dragging them over the window, so they are usually there the moment you let go.

## Build

Run `build.cmd`. It uses the C# compiler that is part of Windows, so no tools are needed. The result is `ImageCanvas.exe`.

## Controls

| Action | How |
|---|---|
| Zoom at the pointer | Mouse wheel |
| Move the canvas | Drag with the left or middle button |
| Add images | Drop files or a folder, `Ctrl+O`, or paste files with `Ctrl+V` |
| Horizontal / vertical | Toolbar, or `H` / `V` |
| Same height or width for all | Toolbar "Match size", or `M` |
| Gap between images | Toolbar, or `G` |
| Reorder | Drag an image's name label, or `Ctrl`+drag the image |
| Fit all / fit one / 100% | `F` / double-click / `1` |
| Previous / next image | Arrow keys |
| Remove an image | `Del`, or the × on its label |
| Hide the toolbar / full screen | `Tab` / `F11` |

Right-click for sorting, moving and removing.

## Formats

JPEG, PNG, BMP, GIF (first frame), TIFF (first page) and ICO always work. WebP, HEIC, AVIF and camera RAW work when Windows has the matching codec. Embedded colour profiles are converted to sRGB.

## Source

| File | Content |
|---|---|
| `src/App.cs` | Window, input, layout, view and the frame loop |
| `src/Renderer.cs` | Direct3D 11 renderer and shaders |
| `src/Images.cs` | Decoding, tiles and the background loader |
| `src/Ui.cs` | Toolbar, labels and messages |
| `src/Native.cs` | Win32 and COM declarations |

## Measuring

```
ImageCanvas.exe --bench 8 report.txt <folder>
ImageCanvas.exe --bench-load report.txt [hover=300] <files or folder>
```

The first reports frame times while zooming and panning during loading, the second how long images take to appear after a drop. Run them with the screen unlocked; Windows slows drawing down on a locked PC.
