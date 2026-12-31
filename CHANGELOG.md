# Changelog

## v3.0.6 - 2026-12-31

- Kept Dropbox folder links in the session for explicit copying and re-enabled preview rotation after discarding a recording.
- Updated Dropbox HTML imports to accept spreadsheet-pasted task lists and ranges, with a selection summary and downloads limited to the required archives.
- Added a preview orientation toggle for portrait and landscape recording, with a confirmation before switching to landscape.
- Removed Picture in Picture and playback-speed options from the video controls.
- Remembered the last destination folder used for Dropbox HTML imports.

## v3.0.4 - 2026-12-30

- Added paced two-finger pinch gestures from the mouse wheel in Touch input mode, allowing pinch-only playables to zoom from the desktop preview.

## v3.0.3 - 2026-12-29

- Added a Dropbox task-range importer that downloads the matching 100-task ZIP archives, extracts them locally, and adds HTMLs in the requested range to the showcase.
- Prompts for an import destination and places only matching task HTMLs together directly in that folder with their original filenames.
- Streams ZIP downloads with progress reporting and deletes each downloaded ZIP after extraction.

## v3.0.0 - 2026-12-24

- Added Dropbox connection and a folder scan that detects Dropbox sync roots, including team folders.
- Added automatic Dropbox folder-link creation for saved videos. The app locates uploads by filename, size, and content hash, then caches confirmed local-folder mappings per Dropbox account.
- Added per-HTML Dropbox sync status and link copying, plus an offer to sync previously saved videos after connecting Dropbox.
- Added an **Open Releases** action when an update download or installation fails, so users can manually download the release.

## v2.2.5 - 2026-12-22

- Added a setting to choose where temporary recording files are stored, with a fallback to the system temporary folder if the selected location is unavailable.
- Changed the default auto-scroll speed to 75 pixels per second.
- Changed auto-scroll input from mouse-wheel events to upward touch-drag scrolling in 600 px segments, reset without an intentional pause.

## v2.2.4 - 2026-12-22

- Added a setting for the default parent folder used when creating recording folders for new HTMLs.
- If the configured folder is missing, new recording folders fall back to `Videos\PlayableShowcase`.

## v2.2.3 - 2026-12-22

- Switched the H.264 encoder output pixel format back to `yuv420p` for compatibility with systems where `nv12` recording stalled.

## v2.2.2 - 2026-12-21

- Added a per-HTML comment field and saved it in session files.
- Added a "Copy sheets information" menu for copying timestamps, comments, or saved-video counts. Empty comments are retained as blank rows.
- Added per-HTML video folders and persisted them with sessions.
- Counted saved video paths, so overwriting a video does not increase the count; timestamp labels omit seconds.
- Updated the tutorial to cover the information-copy options.

## v2.2.1 - 2026-12-21

- Fixed window sizing so the app respects the Windows taskbar work area, including when the taskbar is at the top of the screen.

## v2.2.0 - 2026-12-21

- Added video trimming with draggable start and end points, preview seeking and range playback, and saving the trimmed video.
- Added overwrite confirmation for trimmed-video saves.
- Moved temporary trim-preview HTML files into the app's local data folder and added stale-preview cleanup.

## v2.1.4 - 2026-12-21

- Changed auto-scroll to use CEF mouse-wheel input and reset it when recording starts or HTML changes.
- Increased the default auto-scroll speed from 70 to 85 pixels per second.

## v2.1.3 - 2026-12-21

- Added recording performance counters and hardware-encoder diagnostics.
- Shared captured frames between preview and recording to reduce frame-copy overhead.
- Increased the hardware-encoder probe timeout and changed its requested output format to `nv12`.

## v2.1.1 - 2026-12-18

- Fixed saved-video preview playback audio handling. The recorded file itself was not affected by the reported issue.

## v2.1.0 - 2026-12-18

- Added a saved-video preview after recording.
- Added audio-output device selection and persisted the selected device.
- Added automatic update checks and installation, plus a single-instance guard.
- Added individual timestamp editing and copying.
- Fixed local HTML refresh state and automatically ended the previous task when starting a new recording.

## v2.0.3 - 2026-12-16

- Fixed the recording frame target to use the configured frame-rate cap.

## v2.0.2 - 2026-12-16

- Added redirect scanning and an “Open redirect” action.
- Added hardware H.264 encoding when the one-frame hardware probe succeeds, with software encoding otherwise. This aims to reduce CPU use; quality was reduced from 100 to 85 to reduce encoding cost, with the commit describing the result as visually similar.
- Fixed keyboard input in the playable preview and redirect handling.

## v2.0.1 - 2026-12-15

- Hid Chromium’s desktop scrollbars in the mobile-sized playable viewport.

## v2.0.0 - 2026-12-15

- Ported the app to a codec-enabled CEF 156 runtime to support additional playable media codecs. Fixing black screen due to missing audio and/or video.
- Added the matching CEF runtime packaging and local-file handling needed by the new browser build.

## v1.0.17 - 2026-12-15

- Improved HTML preparation for Phaser-based playables and playable asset bundles.
- Added conversion for base64-embedded MP4 video and support for video assets in packaged playable payloads.

## v1.0.16 - 2026-12-15

- Fixed audio handling for the Tidyroom playable.

## v1.0.15 - 2026-12-15

- Improved audio/video synchronization by aligning captured audio packets to their timestamps and handling overlaps and gaps more carefully.

## v1.0.14 - 2026-12-15

- Added audio conversion for media embedded in Cocos ZIP payloads.

## v1.0.13 - 2026-12-15

- Skipped OneDrive folders during HTML discovery.

## v1.0.12 - 2026-12-15

- Added and updated the app icon assets.

## v1.0.11 - 2026-12-14

- Changed the default recording location to `Videos\PlayableShowcase`.
- Saved per-HTML game names, video counts, and video-folder state in sessions.

## v1.0.10 - 2026-12-14

- Added support for nested audio assets during playable HTML preparation.

## v1.0.9 - 2026-12-14

- Fixed Cocos playable layout and removed the software-compositing path.

## v1.0.8 - 2026-12-14

- Added conversion support for embedded WebM audio.

## v1.0.7 - 2026-12-14

- Added support for embedded MP4 media in playable HTML files.

## v1.0.6 - 2026-12-14

- Moved audio packet writing off the real-time capture callback and improved timestamp alignment to reduce audio gaps and overlaps.
- Improved preview mouse capture so clicks and drags continue correctly when the pointer leaves the preview.

## v1.0.5 - 2026-12-14

- Added playable HTML preparation for MP4 backgrounds, converting unsupported HEVC media to browser-compatible WebM.

## v1.0.4 - 2026-12-14

- Added a “None” outcome and updated generated recording names to use readable outcome suffixes (`_win` and `_fail`).

## v1.0.3 - 2026-12-14

- Changed recording to pipe raw BGRA frames into a running FFmpeg H.264 encoder instead of first writing raw BGRA video to disk. This avoids very large temporary raw-video files and moves encoding into the recording interval; it was not a quality upgrade. The final MP4 step copies the encoded H.264 stream and encodes audio.
- Added the ability to discard a recording and to restart task timing.
- Started task timing automatically when recording begins.

## v1.0.2 - 2026-12-14

- Added an MRAID fallback for playable calls and changed HTML sorting to natural, case-insensitive order.

## v1.0.1 - 2026-12-14

- Changed portable setup so the shortcut launches through the setup launcher and updated the publishing scripts.

## v1.0.0 - 2026-12-14

- First tagged release of Playable Showcase, with an HTML checklist and preview, MP4 recording with captured audio, session save/load, task timestamps, and portable packaging.
- Added opening HTMLs in the default browser and improved the initial window layout and release/update scripts.
