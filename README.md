# MirrorDeck 1.1.0

MirrorDeck mirrors a capture card, desktop or window into a separate Windows
preview. The same picture controls work with local media. Processing runs on
this PC. You do not need Veyra or ReShade.

## First session

1. Extract the entire Windows x64 ZIP into a new writable folder. Leave
   `MirrorDeck.portable` and `PreviewHost` in place. Open `MirrorDeck.App.exe`.
2. In **Capture + Audio**, choose a source type, source and format or rate. A
   new installation can open the first available video device automatically.
   Use **Start preview** if the preview is stopped. Closing the preview keeps
   it closed. Restart reopens the current source; closing settings exits both.
3. For a card, enable monitoring and choose **Match source**. Check the level
   meter. **Test output** checks the selected speakers, not the input. If the
   meter stays quiet, choose the card's audio endpoint rather than a microphone,
   try stereo PCM on the console, and close competing capture programs.
4. Use **Image** for scaling and cleanup, **Compare** for before and after,
   **Color** for grading, and **Display** for sizing and frame pacing. Most
   picture edits apply live. Format and HDR capture changes reopen the device.
5. In **Profiles**, enter a name and choose **Save current**. **Apply look**
   changes the picture without replacing the source, audio or window. **Load
   all** restores the full configuration except PC-specific options such
   as the processing GPU and OBS compatibility.
6. To share a picture setup, use **Export look**. The `.mdlook` file does
   not include devices or audio. You can include the actual LUTs only if
   you have permission to share them. Choose **Open look** to try a look
   and **Undo look** to go back. Save it as a profile to recall it by name.

**Ctrl+K** finds a setting and scrolls it into view. Appearance offers dark,
light and system themes, four interface sizes, background, tint, accent and
transition speed. Windows transparency and accessibility settings take precedence.
Under **Advanced**, choose the opening page and whether to start a capture,
restore a local media queue, or start with no preview.

## Choose a source

| Source | What it does |
| --- | --- |
| Video Devices | Opens a camera or capture card. Auto format picks from the driver's advertised modes. HDMI passthrough and actual capture rates can differ. |
| Desktop | Mirrors a whole display. Keep the preview on another display to avoid feedback. |
| Window | Captures an individual visible window or game. Restore minimized windows. Protected content is unsupported. |
| Remote | Lists supported remote-play client windows already open on this PC. Sign in, connect and control the host through the client. MirrorDeck does not pair consoles, relay controllers, or collect account credentials. Other clients can use Window. |
| Media | Open or drop local videos, images and M3U playlists. Enter direct HTTP(S) media addresses in Stream URL. Codec support depends on Windows. This is not a web page downloader. |

For Desktop, Window and Remote, **Capture limit** defaults to 60 fps. Try
30 for slower content or 120 on a fast display. **Native** follows changes
delivered by Windows, with no additional limit. These are ceilings, not
guarantees: a static window may send no frames. The compatibility capture
path is limited to 60 fps. MirrorDeck follows the source dimensions. Closing
a window being captured by Windows Graphics Capture stops the preview.

In Window and Remote the list refreshes when you return to Capture + Audio
from another app. Use the rescan arrow for a manual refresh. **Show client**
brings the selected remote-play app forward. **Client setup guides** are
web links, not a streaming service inside MirrorDeck.

Desktop and window audio already plays through Windows. Monitoring a separate
input is optional. For recording, select the player or captured app's audio
where available. Sound from other tabs and windows of that app may also be
included. There is no system-wide recording switch.

## Adjust the picture in fullscreen

Move near the bottom of the preview to reveal the controls. Choose the sliders
icon or press **Home** for quick picture. Use the arrows beside a saved look's
name to compare looks. Change the mix and active filter's sharpness or NR
intensity, without reopening the preview. In HDR, adjust paper white instead.
Escape dismisses the panel first, then leaves fullscreen. An existing ReShade
proxy retains Home; the sliders icon or a reassigned key is still available.
In an SDR DirectX 12 preview, temporarily bypass individual active stages
to see which one changes the picture. Closing the panel restores the stages.
Stage controls hide during recording, replay buffering or camera output.
**Display > Show brief preview confirmations** controls shortcut and
screenshot feedback. These messages are separate from the video, so they
do not appear in MirrorDeck recordings, screenshots or camera output.

- Choose **Split** and drag its divider to compare the same frame. For a
  moving scene, freeze first. **Original** shows the source, **Enhanced**
  brings processing back. The comparison view can appear in captured output.
- Hold **Ctrl** and use the mouse wheel over the picture to zoom around that
  point. Drag to pan. Use **Compare > Reset view** to return to normal.
- **Protect area** restores original pixels inside a region. Use a preset
  for subtitles or a HUD, or select **Draw on preview** and drag either way.
  Right-click or press Escape to cancel. **Soft edge** feathers the boundary.
  With neural layers in a chain, **Protect from neural layers only** keeps
  scaling, cleanup and grading active inside that area.
- For low-resolution games, compare the line-art and sharp bilinear filters.
  For video, start with a single scaler. A larger target increases work; it
  cannot recover detail the source did not capture. Use display or window
  sizing to follow the current viewport, or choose a fixed upscale target.
- Model initialization can take a few seconds. The renderer can show spatial
  scaling during warmup. **Advanced** reports the active path and fallback.
  NR intensity 0 keeps the resources available for comparisons. Repeat
  passes are optional. Detail gain amplifies an existing result; it is not
  another inference. Aggressive gain or repeated passes can clip or flicker.
- **Color** contains quick grades, channel and tonal adjustments, and three
  color wheels. Double-click a wheel or press Home while it has focus to reset.
  Expand **Tone curve and channel mixer** to drag the five controls or use
  their sliders. The solid line shows the resulting tone curve. Left and
  Right select points, Up and Down adjust them, and Home resets one point.
  The reset arrow by the graph affects only the curve.
  Import a 3D `.cube` look (2 to 65 points per channel; 0 to 1 domain). Pick
  **None** to stop using it. A missing active look is bypassed in preview;
  reimport or disable it before export. Keep the `luts` folder with profiles.

## Optional chain

Use **Chain > Use current settings** as a starting point. Editing a draft
does not replace standard processing until **Use effect chain** is enabled.
List and Graph keep separate arrangements. Start with one clean or scale
layer; select a layer to change its settings. Use the arrows or drag to
reorder. Undo reverses structural edits. In Graph:

1. Maintain a single route from Source to Preview. Insert a layer onto a
   wire, connect via the ports or use **Connect at the end**.
2. Park an unused node with **Disconnect** or Alt-drag. A parked copy does
   not run. Right-click a node for its actions. Only connected, enabled
   layers affect the picture. Branching and cycles are not supported.
3. Pan on blank space or with the middle button. Wheel to zoom. Press F
   with the graph focused to fit. A route supports up to eight stages,
   one scaler and at most four neural layers.
4. **Bypass effects** temporarily bypasses processing. Turning the chain
   off returns to the normal Image and Color settings. Save a named profile
   before experimenting with a new arrangement.

## Play, record and export

**Media.** Add local files, double-click a queue item or press Enter to play
it. Space pauses; Left and Right seek five seconds. Double-click video to
toggle fullscreen. Choose an audio or subtitle track, or attach an SRT,
WebVTT, ASS or SSA file. A matching local subtitle filename is picked up
automatically. Use the external delay if timing is off. **Switch to capture**
returns to the selected device. An imported playlist asks before adding
network streams; choose No for local items only.

**Record.** Start a DirectX 12 preview, choose a folder and encoder, and
start recording. Pause excludes the paused interval. Alternatively, start the
replay buffer and choose **Save replay** after enough time has elapsed. Audio
is opt-in; check the chosen route and mute/volume first. Player and window
audio capture require a supported Windows build. Stop recording or sharing
before changing sources. Wait for saving to finish before moving files.
Recordings default to `Videos\MirrorDeck`; PNGs go to `Pictures\MirrorDeck`.

With HDR input the HDR preview stays intact. Recordings, replays, screenshots
and camera output use a tone-mapped SDR copy, **not** an HDR recording.
Adjust paper white to control the mapping.

**Virtual camera.** On Record, choose **Install camera** and confirm. Start
sharing, then select MirrorDeck Camera in a compatible 64-bit DirectShow
app. This is a per-user, local, video-only output. Audio is separate. Stop
sharing when finished. Choose **Remove camera** before deleting the portable.
Preview controls, the recording indicator and external player captions are
not part of the rendered video texture.

**Export.** Add local videos or images on the Export page or send a selection from
Media. Edit each job's output size, frame rate, streams and trim. Enter
seconds, `m:ss` or `h:mm:ss` (for example `1:23.5`). When previewing that
file, use **Set start here** and **Set end here** to mark the current time.
Duplicate a job to export another range or compare two looks.
Each job captures its own picture settings. **Use current look** updates
the selected job. Check the folder and encoder, reorder if needed and
start the queue. Pause, cancel or retry without overwriting the original.
Each job can have a different output folder. Images export as PNG, first
frame only, with transparent areas composited over black. The export worker
renders SDR video; supported HDR inputs are tone-mapped.
Text subtitles are separate streams rather than burned-in preview labels.
Preview interpolation does not generate frames for exported files.

**Save unfinished jobs** writes a local `.mdqueue` with input and subtitle
paths, trims and picture settings. It does not copy your media or LUTs.
Keep it private. **Open saved queue** adds the jobs without starting them.
Check the output folder on this PC. Interrupted jobs restart at the beginning
of the selected range.

## Default shortcuts

| Key | Action |
| --- | --- |
| F11 / Escape | Toggle / leave fullscreen |
| Home | Quick picture panel in the preview |
| Ctrl+Space | Freeze live video or toggle playback |
| Ctrl+Alt+C | Cycle Enhanced, Split and Original |
| Ctrl+Shift+E / Ctrl+Shift+L | Bypass effects / toggle chain |
| Ctrl+Alt+Left / Right | Previous / next saved look |
| Ctrl+M / Ctrl+T / Ctrl+P | Mute / frame counter / always on top |
| Ctrl+S / Ctrl+R | Screenshot / restart preview |
| Ctrl+Shift+R / Ctrl+Shift+S | Start or stop recording / save replay |
| Ctrl+L | Lock or unlock pointer controls |
| Ctrl+K | Find a setting in the main window |

Shortcuts apply while MirrorDeck has focus. Select a shortcut on the
Shortcuts page and press the new combination. Escape cancels editing.

## Keep motion smooth

Start with a 60 fps input, low-latency mode, two buffers, V-sync enabled,
Drop late frames off and FPS cap 0. Click the preview status to open
**Advanced**. Compare Source and Submitted after startup settles.

- Low Source: check the card's mode, USB bandwidth, host/client rate or
  whether a captured window is actually rendering new frames.
- **Display > Direct GPU transfer** keeps compatible window, desktop and
  video playback frames on the GPU. Look for **GPU transfer** in Advanced.
  For compatibility, turn it off without restarting the preview. It is not
  used with motion smoothing, buffered mode, ReShade, or incompatible GPUs.
  Capture cards use their own input path.
- Healthy Source but low Submitted: undo a heavy effect, reduce its processing
  resolution, stop concurrent exports, or turn off extra NR passes. Test
  one change at a time. An optional higher interpolation setting costs GPU
  time and can add latency. It is not vendor frame generation. It defaults
  off and is limited by the display, frame cap and actual input cadence.
- Both steady but motion uneven: check display refresh and V-sync. Submitted
  frames are not a measurement of physical screen updates. The p95 interval
  indicates slower frame gaps, not input-to-photon latency. The presentation
  queue can temporarily admit a second frame under pressure. GPU queue timing
  is sampled only when Advanced is visible, and includes waits.
- If OBS selects the settings window instead of the preview, try **Advanced >
  OBS compatibility**. Only the settings UI switches to software rendering;
  the preview stays on the GPU. Select the Preview Host in OBS.
- For a different GPU, stop the preview and change **Advanced > Processing
  GPU**. Vendor options depend on the selected adapter and runtime. Captured
  frames lack the game's true depth and motion vectors; temporal effects
  can produce artifacts. See [native DLSS notes](NATIVE-DLSS.txt).
- For HDR card capture, enable **Display > HDR capture** and match the
  P010 signal (PQ, HLG or BT.709) and range to the card. Use Windows HDR on
  the display. HDR defaults to direct presentation. **HDR effects** opts into
  processing a display-range copy and applying its changes to the HDR image.
  See [HDR and FSR](HDR-FSR41.txt) for hardware and quality limits.

## Local data and updates

The portable stores settings, profiles and imported LUTs beside the app.
Media positions use path hashes. Opting into queue restore stores local file
paths on fixed drives in `media-queue.json`; stream URLs are not saved to it.
Clear playback history on Media to forget saved positions and the queue.
A manually stopped queue does not auto-play next time.

Updates lists sources and asks before installation. The stable release ZIP
is verified, extracted and installed in place; a backup is kept beside the
portable. The app does not install ReShade. Previously installed proxies can
cause native DLSS to be bypassed. Read [media component notices](MEDIA-TOOLS.txt),
[release notes](RELEASE-NOTES-1.1.0.txt) and [build and release instructions](GITHUB-SETUP.txt).
