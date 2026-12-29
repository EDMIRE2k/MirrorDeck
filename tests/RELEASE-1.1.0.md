# MirrorDeck 1.1.0: Windows release verification

Test machine: Windows 11, NVIDIA GeForce RTX 5070 Ti, primary display
2560x1440 at 240 Hz. The tests ran locally using generated video and
controlled test windows. No physical capture card or microphone was opened.
The camera filter was exercised directly without installing it.

## What the numbers mean

The pacing harness samples the preview's counters roughly every two seconds.
The means below are time-weighted. "Drops" is the change in the preview drop
counter during the sample, excluding startup, resizing and model loading.
These are submitted frames, not proof of every display refresh, perceived
latency or glass-to-glass delay. Capture may coalesce frames upstream.

| Source and processing | Seconds | Input FPS | Submitted FPS | Lowest sample | Drops |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1080p60 generated, bilinear, fullscreen | 29.99 | 60.03 | 59.96 | 59.12 | 2 |
| 1080p60 generated, 1x native NR, fullscreen | 30.01 | 59.99 | 59.92 | 58.80 | 2 |
| 60 FPS test window, HDR effects | 26.00 | 59.80 | 59.80 | 59.11 | 0 |
| 120 FPS target window, HDR effects, first release run | 18.00 | 57.26 | 57.21 | 40.51 | 0 |
| 120 FPS target window, HDR effects, instrumented repeat | 32.01 | 59.71 | 59.74 | 58.48 | 0 |

The 60 FPS source produced 59.97 FPS. The faster source produced 114.27
and 119.26 FPS respectively. Both tests had a 60 FPS limit. The first fast
run slowed during its final seconds; the higher-rate case is variable.
The repeat counted dropped intermediate changes at the limiter and zero
backpressure drops. These tests cannot establish the cause of the initial
dip, nor guarantee a locked frame rate for a game, driver or physical card.

The window test uses a 640x360 moving gradient in a real Direct3D window
on the primary display, 60 FPS capture limit, direct FP16 GPU transfer, live
HDR edits and a 960x540 preview. It also switches to buffered mode and a
30 FPS limit, then checks that closing the source closes the preview.
The separate run with the D3D12 debug layer enabled generated only
60.65 FPS for a 120 FPS target and delivered 39.34 FPS to the preview
(39.40 submitted). Do not use the debug layer as a performance baseline.

## Other checks

- 296 regression checks, including layout, keyboard navigation, appearance,
  search and data round trips. Rendered WPF tests use fixture devices and
  solid fallback backgrounds, not a screenshot of live capture.
- 30 packaged application checks including playback, live controls,
  fullscreen, manual close, restart, settings persistence and shutdown.
  Seven packaged job checks cover pause/resume, cancel, retry, MP4 and PNG.
- Direct transfer tests include 4K, resize, slot retirement, fallback and
  HDR reconstruction. HDR tests exercise PQ/HLG range and tone mapping.
- 75 DLSS scaling checks. Model M, medium estimated motion, 1080p to 4K:
  4.31 ms median, 4.85 ms p95 for the harness's wait/upload/GPU/present
  measurement. Separate native NR initialization and live slider checks,
  ten temporal GPU shader cases and XeSS dispatch tests passed.
- Picture processing, effect order, comparison, protection masks,
  playback, seek, recording and replay tests passed. Recorded samples
  were decoded to verify output image, audio track and duration.
  The short recording test reported three dropped recording frames;
  that does not measure preview FPS.
- Standalone updater exercised in a disposable folder with spaces in its
  path. Backup, settings preservation, in-place replacement and restart of a
  harmless test application passed.

## Repeating the pacing runs

In a release-built pacing test directory with the matching preview shaders
and native runtime files, run these PowerShell commands one at a time:

```powershell
.\MirrorDeck.PacingTests.exe --isolated --gpu --live-channel --1080p --primary --steady 30
.\MirrorDeck.PacingTests.exe --isolated --gpu --live-channel --1080p --nr-smoke --nr-native-size --primary --steady 30
.\MirrorDeck.PacingTests.exe --wgc --windowed --primary --live-channel --source-primary --produce 60 --close-source --require-direct --hdr-smoke --hdr-effects --steady 26
.\MirrorDeck.PacingTests.exe --wgc --windowed --primary --live-channel --source-primary --produce 120 --close-source --require-direct --hdr-smoke --hdr-effects --steady 32
```

The isolated runs start a synthetic source, not the user's camera. For the
window tests enable HDR on the primary monitor, keep the two generated
windows visible on that desktop and do not minimize them. Compare source
production, limiter skips, input, submitted FPS and preview drops separately.
Do not count duplicate frames as additional captured detail.

## Before wider rollout

Test physical UVC and PCIe formats (including P010), real game motion and
audio routing. Measure prolonged recording alongside a busy game. Verify
AMD FSR on supported AMD hardware, Intel hardware paths, high-contrast
themes and third-party camera consumers on the intended systems. The RTX
machine validated FSR selection and fallback, not AMD driver execution.
No console pairing, vendor certification, live GitHub release or end-to-end
latency measurement is implied by this report.
