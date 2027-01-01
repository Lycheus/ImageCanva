# Image Canvas

A fast, portable image viewer for Windows with a zoomable canvas like the ComfyUI workspace. Drop in any number of images and they are joined side by side or on top of each other.

- One small `.exe`, nothing to install. Runs on 64-bit Windows 10 and 11.
- Drawn with Direct3D 11 in step with the display. Decoding, scaling and uploading happen on background threads.
- Files start loading while you are still dragging them over the window. Large folders appear in groups as their headers are read.
- The viewer keeps an overview of the collection and gives the fitted image first choice of full-resolution detail. If a very large image needs a reduced decode, its label shows the available resolution.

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
| Choose scaling filters | Toolbar "Scaling" or right-click → Scaling |
| Next / previous enlargement filter | `U` / `Shift`+`U` |
| Next / previous reduction filter | `D` / `Shift`+`D` |
| Previous / next image | Arrow keys |
| Remove an image | `Del`, or the × on its label |
| Hide the toolbar / full screen | `Tab` / `F11` |

Right-click for sorting, moving and removing.

## Scaling

Choose enlargement and reduction independently. Both start on Automatic. You can compare filters without moving the canvas, including when "Match size" enlarges one image and shrinks another. Filters run on the GPU while drawing and leave the files unchanged. At 1:1 with native detail loaded, the viewer preserves the original pixels.

### Enlargement

| Filter | Result |
|---|---|
| Automatic | Smooth, turning into crisp pixels between 200% and 400% |
| Nearest | Crisp pixel blocks at any zoom, with smoothed edges so that they stay even. For inspecting pixels and pixel art |
| Bilinear | Soft edges |
| Mitchell–Netravali | Balanced cubic filter with less ringing than Bicubic |
| Bicubic | Sharp Catmull–Rom interpolation |
| Lanczos | Three lobes for fine detail. Can show halos along hard edges |
| Lanczos Anti-Ringing | Limits Lanczos to nearby color values to reduce halos |

### Reduction

| Filter | Result |
|---|---|
| Automatic | Four samples for crisp detail while zooming out |
| Trilinear | Fast, softer blend between prefiltered sizes |
| Area averaging | Weights pixels by how much of each output pixel they cover |

The filters operate on the texture currently available. Temporary enlarged previews use a simple filter until detail arrives. Area averaging is exact down to 50%. Below that it blends two prefiltered levels, which keeps the work per pixel bounded and the sharpness even while zooming. At extreme reductions it caps the footprint at 64 texture pixels per axis.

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
| `src/Bench.cs` | Built-in load and frame timing reports |

## Testing

Run `test.cmd` for the workspace, filter selection, scheduling, upload pacing and import checks. Run `test.cmd --device` to also exercise real Direct3D texture uploads, a PNG decode and rendered pixel checks for scaling and tile seams. Both use the same Windows compiler as the viewer. The tests compile separately and stay out of the portable executable.

## Measuring

```
ImageCanvas.exe --bench 8 report.txt <folder>
ImageCanvas.exe --bench-load load.txt [hover=300] <files or folder>
ImageCanvas.exe --bench 8 filters.txt --up=Mitchell --down=Area <folder>
```

The first reports frame times while zooming and panning during loading. A late frame takes more than 1.5 times the run's median interval. The second measures readiness before drawing, successful presentation, requested detail and fade completion after a drop. A small native image may need only a preview texture. The visible native count tells you how many images are using source pixels.

Both benchmarks accept optional filter names before the files and after any `hover=` option. For `--up=` use `Auto`, `Nearest`, `Bilinear`, `Mitchell`, `Bicubic`, `Lanczos` or `LanczosLimited`. For `--down=` use `Auto`, `Trilinear` or `Area`. The report records both selections.

Run with the screen unlocked. Compare repeated runs on the same display and files. Texture reservations include previews, mip levels, tile overlap and queued work. Decode reservations cover application pixel buffers. Driver overhead, codec internals and pooled tile scratch are separate. The viewer trims scratch buffers after idle or Clear.

Exit code 0 indicates a completed run. Check the report for individual file failures. Invalid input, no usable images or a timeout return 2. Unexpected errors return 1.
