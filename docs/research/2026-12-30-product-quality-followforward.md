# Lumine product quality follow-forward (2026-12-30 JST)

Baseline: exact review candidate `766ec3219b909b8689404672bd63c0dee5b0ce2c`.
This is a research and implementation plan, not release acceptance.

## Goals and guardrails

- Preserve the local-first creative archive and all existing operations; no feature loss, source-file overwrite, implicit cloud account, uncontrolled worker/cache increases, or weakened acceptance gates.
- Use recent primary sources, then compare changes against pinned same-runner baselines. Latest is a candidate, not a reason for automatic adoption.
- Product quality is measured across ordinary browsing, 20 MB-class source images, actual first raster, input responsiveness, NativeAOT, reliability and accessible interaction.
- Keep the prior review package usable while independent experiments proceed. Do not use hosted/headless results as physical acceptance.

## UI and interaction

Use the existing Lumine design system and product principles as the starting point. Apply the [Apple macOS design guidance](https://developer.apple.com/design/human-interface-guidelines/designing-for-macos), [layout](https://developer.apple.com/design/human-interface-guidelines/layout), [toolbars](https://developer.apple.com/design/human-interface-guidelines/toolbars) and [search](https://developer.apple.com/design/human-interface-guidelines/search-fields) principles without copying Apple's artwork or replacing native Windows keyboard and window behavior. Review current actual synthetic visual-regression screenshots before changing styling. Measure small/large windows, 100–200% scaling, light/dark themes, keyboard and UI Automation, Japanese layout, error/recovery and context preservation. Keep images dominant, common actions discoverable and complex options progressively disclosed. Avoid decorative blur/animation that causes raster or resource regressions.

## Dependency and AI evaluation

- .NET 10.0.405 / LTS at the time of research. Preserve NativeAOT; .NET 11 is a separate migration candidate, not an automatic upgrade. See [official .NET download](https://dotnet.microsoft.com/download/dotnet/10.0).
- Avalonia 12.1.3 -> 12.2.2: [official release](https://github.com/AvaloniaUI/Avalonia/releases/tag/12.2.2) includes Windows rendering/scrollbar and accessibility changes. Separate pinned Windows comparison is required; no adoption solely from a green build.
- Research stable local AI inference options (ONNX Runtime, Windows ML, hardware-specific backends, CPU fallback), model license/availability, multilingual Japanese/English retrieval, image embeddings, tags/OCR, and cancellation/foreground isolation. [Windows ML overview](https://learn.microsoft.com/windows/ai/new-windows-ml/overview) and [supported EPs](https://learn.microsoft.com/windows/ai/new-windows-ml/supported-execution-providers) document version/hardware prerequisites. Experimental APIs are not production dependencies. Existing README product gate precedes integrated AI deployment; research and isolated evaluation can proceed now, no unapproved model download, account/cloud requirement or background automatic analysis.

## Explicit new feature: derivative image export

The owner requested selected area mosaic, adjustable strength, and watermarking; save **new files only** with independent persistent mosaic and watermark destination folders. Treat this as focused export tooling rather than a full destructive editor.

- A contextual command for a single image opens a dedicated dialog. Original image and metadata stay untouched. Separate operation modes and separate folder settings. No implicit creation/reset of user paths; explicit folder selection, clear, unavailable path feedback.
- Mosaic: multiple editable regions, pixel-block size slider and numeric entry (2–512 source pixels), undo/clear, preview; show small/large block values in source pixel units. Do not offer partial opacity as a privacy guarantee. Rectangular selection is the first supported region type, not an arbitrary brush claim.
- Watermark: text or image overlay, adjustable size, position and opacity; preview same geometry and source-over semantics as the flattened derivative.
- First output format: flattened 8-bit sRGB PNG at original oriented dimensions with alpha, no hidden original layer or inherited EXIF/generation thumbnails. Explicitly disclose this format, color policy, and metadata removal. Reject unsupported multi-frame/high-bit source types rather than silently exporting only one frame or reducing precision. Preserve source bytes, no overwrites even on collision, retry with a fresh unique path, atomic same-directory publication only after a successful fully encoded image. A failed/cancelled operation must not leave final output or overwrite originals.
- Use existing stable source guard and bounded full-resolution decoder, bounded explicit user-started work outside gallery scheduling, cancellation and source revision/identity checks. No background modifications.
- Verify actual PNG decoded pixels outside/inside selection, alpha and orientation, text/image watermark geometry, collision/same-source guards, existing output byte preservation, cancellation, corrupt/stale input, folder persistence across restart, accessibility, 20 MB-class sources, native Windows AOT, and existing full product tests before release.

## Queued source promotion (isolated Windows evidence, Dec 30)

- Correctness issue: when a speculative source enters the Image queue and a visible Foreground tile joins it, the previous Viewer promotion signal only bypasses its own admission semaphore. The same source can remain in the Background queue behind subsequently requested Foreground tiles.
- The production change forwards a separate priority signal to capable providers. Under the existing source queue lock it moves only the matching completion identity, preserves older Foreground FIFO, existing fairness and shared permits, and never cancels or duplicates a native decode. Original source revision/metadata repair and batch persistence routes remain unchanged.
- [Exact source witness](https://github.com/Kataage/Lumine/actions/runs/52745999334): 8/8 eligible real synthetic source trials, a queued target retained Background priority and was overtaken by all eight later Foreground requests. [Counterbalanced Windows comparison](https://github.com/Kataage/Lumine/actions/runs/52748279365): 16 baseline and 16 candidate eligible trials, mean target worker-queue 179.60 -> 39.19 ms, median 174.85 -> 35.06 ms, eight later overtakes -> zero in every trial, 11 source requests in every trial. Mean overall drain 206.46 -> 211.46 ms; this is an ordering improvement, not a claim of higher total throughput.
- [Mounted comparison](https://github.com/Kataage/Lumine/actions/runs/52748685085): 96 identical synthetic ~20 MB solid PNG files, six matched pairs, zero wrong/unknown cells, 28/28 fresh frames each, fixed route total blank samples 60 -> 37 (pairs 36->12, 12->12, 12->13), density change zero in both arms; first newly visible blank counts 29 -> 28. Equal warm descriptor misses/hits in each pair. These are Windows hosted headless Skia, not a physical display or a representative art library. Small mixed timing/resource variation is retained rather than described as a universal display-speed improvement.
- Existing strict Image/Viewer/App smoke acceptance passed, and the actual App provider / SQLite cold-path comparison remains an independent diagnostic. Integrated product gates and owner verification still apply.

## Native library servicing investigation

The official [NetVips.Native.win-x64 8.18.8 package](https://www.nuget.org/packages/NetVips.Native.win-x64/8.18.8) was verified. Exact A/B/B/A synthetic 20 MB PNG benchmark output pixels and full-resolution format/production-policy output digests matched. The first batch averaged 624.44 -> 557.20 ms; a second matched phase test averaged 603.11 -> 633.52 ms. A mounted fixed-density route improved in two pairs and worsened in one. Hold the dependency change for more evidence; no general speed claim or intentional downgrade. [Upstream 8.19](https://www.libvips.org/2026/11/01/What's-new-in-8.19.html) has additional native functionality, but a corresponding current supported Windows .NET NuGet package was not confirmed. Do not replace a working managed distribution with an unqualified native binary. [Vips thumbnail source API](https://www.libvips.org/API/8.17/ctor.Image.thumbnail.html) already exploits shrink-on-load; using existing-image thumbnail instead can lose this optimization. [DirectStorage compression format](https://learn.microsoft.com/en-us/windows/win32/dstorage/dstorage/ne-dstorage-dstorage_compression_format) does not make PNG/JPEG files GPU-decodable by default.
