MirrorDeck 1.1.0 | Windows x64 portable

See STUDIO-GUIDE.md for a full walkthrough and default keyboard controls.

SETUP
Extract the whole ZIP to a new writable folder. Open MirrorDeck.App.exe.
Keep MirrorDeck.portable and PreviewHost in place. First launch selects
the first available camera or capture card and an advertised format unless
you previously disabled auto-start. Close the preview to stop it. Start
preview or Restart preview opens it again. Closing the main window also
closes its preview. Keep your old folder until you test the new version.
In Advanced, change the opening page or choose a local media queue,
last capture or nothing at startup. Choose a processing GPU while stopped.

CAPTURE + AUDIO
Choose Video Devices, Desktop, Window or Remote. Remote filters compatible
remote-play windows already running on this PC. Connect to the console or
PC, sign in and control it through your client; MirrorDeck does not pair
consoles or store remote credentials. Keep the captured window restored.
Use Match source to find the card's game audio; check the meter, output,
volume and mute. Audio monitoring is optional for desktop sources.
Desktop, Window and Remote follow the source size. Choose a capture limit
(30, 60, 120 or Native). Native follows available Windows updates to the
picture, not a guaranteed rate. Closing a captured window stops mirroring.
Live changes publish automatically. Changing capture format can reopen
a device; finish recording or sharing before changing sources.

PICTURE AND DISPLAY
Image changes the main filter. Color has quick looks, tone controls and
.cube LUT library and separate shadow, midtone and highlight wheels.
Compare switches between processed, split and source;
it also contains framing and protection controls. Chain is optional.
When active, the connected list or graph supplies the processing stages.
Disabled and disconnected layers do not run. Draw a protected region on
the preview from Compare. Use Profiles to save setups. Export look saves
a .mdlook with picture settings and optional LUTs, not devices or audio.
Use Ctrl+K to find settings and Shortcuts to change keys.
Use Home or the preview sliders icon for quick adjustments. Escape closes
the panel before exiting fullscreen. Home stays with ReShade if loaded.
Drag the split divider. Ctrl+wheel zooms around the pointer; drag to pan.
Display contains preview size, fullscreen, pacing, HDR and FPS controls.
Use the source frame rate, V-sync and default buffering first. Motion
smoothing is optional, not AMD or NVIDIA frame generation. It needs GPU
headroom and a suitable display. FPS submitted is not display scanout.
Click the live status to see the Advanced frame graph. A spatial preview
can appear briefly while a neural model loads. Additional passes, 4K,
recording, camera sharing and simultaneous exports use more resources.
HDR defaults to direct output. On cards, match P010 transfer and range.
Optional HDR effects apply changes from a display-range working copy.
See HDR-FSR41.txt for capture formats, hardware and limits.

MEDIA
Drop local videos, images or playlists onto the settings window, or use
Media > Open files. A direct stream URL contacts that host; it is not
a website downloader. Streams and formats depend on installed Windows
codecs. Protected content is not supported. Open subtitle files or put
.srt / .vtt / .ass / .ssa files beside matching videos. Playlist links
require confirmation. Restoring a queue is opt-in and stores local file
paths on fixed drives only. Clear playback history removes saved positions
and the stored queue. Media playback settings are
separate from the monitored device volume. Local resume positions
are kept by path hash; stream URLs are not written to the resume list.
Use Space for playback, Left/Right to seek or Ctrl+L to lock controls.
ReShade installation controls have been removed. ReShade is NOT installed
by the release ZIP. Existing add-ons, presets and settings are preserved.
Native DLSS is bypassed while an externally installed ReShade is loaded to prevent
competing NGX sessions. See NATIVE-DLSS.txt for runtime provenance,
compatibility limitations, performance measurements and release notes.

RECORD AND EXPORT
Record saves the processed DirectX 12 picture, not window chrome
or the player controls. HDR previews produce tone-mapped SDR recordings,
replays, screenshots and virtual camera output. Start a recording OR start the replay buffer,
then Save replay. The save folder defaults to Videos\MirrorDeck. Stills
go to Pictures\MirrorDeck. Sound is opt-in: monitored input, or the
playing app on Windows 11. App audio may include other tabs or windows
in that process tree. No system-wide loopback. Changing source or
closing the preview ends recording, buffering and camera output.
The optional preview timer can pause and stop a recording or save a replay.
The optional MirrorDeck Camera is local, video-only and intended for
64-bit DirectShow clients. Install, start sharing, then select the camera
in the receiving app. Stop sharing after use. Use Remove camera on the
Record page before deleting the portable if you installed the camera.

Export accepts local movies and images. Add or drop files on Export.
Images export as PNG (first frame only, alpha composited over black).
Each job takes its own image and encoder settings. Select a job to change
trim, size, rate, sound, subtitles or format. Use current look updates
its image settings and encoding preferences. Export processes SDR video;
supported HDR files are converted to SDR. Motion smoothing and preview
controls are not exported. Review output before removing original files.
See MEDIA-TOOLS.txt for third-party tools, licenses and source.

UPDATES
MirrorDeck checks the official EDMIRE2k/MirrorDeck GitHub stable releases.
The Updates screen lists all connection sources, exact download URL,
release notes and SHA-256. Downloads and installation require your action.
The updater verifies the digest, keeps existing settings/add-ons/presets,
backs up the old application beside its folder and restarts MirrorDeck.
ZIP extraction and replacement are automatic after Install and restart.
The running application's folder is the destination, including custom
portable folders on other drives; the ZIP's wrapper folder is not nested
inside it. Updates shows the destination and checks write access before
closing the app. Read-only/linked destinations are not supported.
Check at startup can be disabled in Updates. No telemetry is collected.
