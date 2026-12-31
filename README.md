# Playable Showcase

Standalone Windows app for previewing interactive HTML in a portrait canvas and saving a recording as MP4.

## Current features

- Loads a built-in interactive sample or a local `.html`/`.htm` file in Chromium.
- Adds multiple HTML files to a session checklist, lets you switch between them, and marks each take complete after its MP4 is saved.
- Renders the page once at 1080 × 1920, scales that same surface into the interactive preview, and records the native-size frames.
- Captures only the Chromium process tree's audio through WASAPI process loopback.
- Converts embedded H.264 video and AAC audio to Chromium-supported WebM for playback; the source HTML remains unchanged and the prepared copy is cached locally.
- Refreshes the HTML experience before each take.
- Waits for Dropbox to confirm the saved video's content hash, then copies the containing folder link and stores it on its HTML checklist item.
- Blocks popup windows, CTA links, and top-level redirects; a brief toast shows when a launch attempt is blocked.
- Writes H.264/AAC MP4 at 1080 × 1920 and 30 or 60 fps, defaulting to 60 fps.
- Aligns the audio and video tracks to the same start/stop clock and preserves the full take duration.
- Bundles the Chromium Embedded Framework and FFmpeg's LGPL Windows x64 build; MP4 output uses the Media Foundation H.264 encoder.

## Run from source

Requirements: Windows 10 version 2004 or later and the .NET 10 SDK. The portable build includes Chromium and does not require the WebView2 Runtime.

```powershell
dotnet run
```

Choose **Add HTMLs** to add one or more files to the checklist, then select an item to load it in the preview. Choose **Record** to refresh the page and start a take, interact with the preview, then choose **Stop**. After the MP4 is finalized, choose where to save it. If that dialog is canceled, the recording is kept in the local `Videos\PlayableShowcase` folder under your Windows user profile.

After saving, use the two trim handles below the video preview to choose new start and end frames. The preview seeks to each handle while you drag. Choose **Preview selection** to play the selected section, then **Save trim** to replace the MP4 in place with the trimmed video.

To save Dropbox links with recordings, choose **Dropbox → Connect Dropbox** once, approve Playable Showcase in the browser, and paste the one-time code into the app. After a video syncs, its containing-folder link is stored in the session. Use **Copy sheets information → Copy links** for all rows or **Copy selected → Copy link** for one row. Choose **Dropbox → Import task HTMLs from Dropbox...** and paste task numbers copied from a spreadsheet, one per row. You can also enter ranges such as `60-71`, or mix individual numbers and ranges. The app downloads only the numbered 100-task ZIP archives containing those tasks, extracts matching task HTMLs, and adds them to the checklist. It asks where to save the files and places the selected HTML files together directly in that folder. Downloaded ZIP files are deleted after extraction. The publisher injects the Dropbox app key from the ignored project `.env`; the app detects local Dropbox sync roots through Windows Cloud Files and locates uploaded videos through Dropbox API search. It stores confirmed local-to-Dropbox folder mappings under the current Windows user profile. The key is not stored in source or companion scripts. Both Applovin transfer scripts read the same `.env`. The app stores its refresh token encrypted for the current Windows user. Dropbox must have `account_info.read`, `files.metadata.read`, `files.content.read`, `sharing.read`, and `sharing.write` enabled for the app. Reconnect Dropbox after enabling the additional `files.content.read` permission.

Use **Copy sheets information → Copy links** to copy one folder link per HTML checklist row, with blank rows for HTMLs that do not have a Dropbox link.

## Build a portable folder

```powershell
.\scripts\publish.ps1
```

The portable folder keeps runtime files together in `dist/PlayableShowcase/app` and includes a **Start Playable Showcase.cmd** launcher at its root. It includes only English Chromium and .NET localization resources. Copy the complete folder when moving it to another PC. To also create a ZIP, run `./scripts/publish.ps1 -CreateArchive`.

To also build a single-file executable, run:

```powershell
.\scripts\publish.ps1 -CreateSingleExe
```

This creates `dist/PlayableShowcase.exe` (about 739 MB). It bundles the app, .NET runtime, Chromium, and FFmpeg. At startup, it extracts the native runtime files into the user's temporary .NET folder before launching the app.

The built-in demo's **Play 2.5s sound** button provides a quick audio synchronization check. The preview is a downscaled view of the same 1080 × 1920 browser render used for recording.

Intermediate and compiled build files are kept under `build/`.

## Updates and releases

Playable Showcase checks GitHub Releases after startup and when you choose **Help → Check for Updates** or click the version in the footer. Stable releases use `vMAJOR.MINOR.PATCH` tags that match the `<Version>` in `PlayableRecorder.csproj`. Push a matching tag to build and publish the portable ZIP, single-file executable, and SHA-256 checksums.

When an update is available, the app asks before downloading it. After verifying the checksum, it offers to install and restart. The portable package is replaced as a folder; the single-file build is replaced as one executable. Both paths keep a backup until the updated app starts successfully.

Local HTML is opened as a file URL. Files that reference neighboring assets work through their relative paths. Only audio rendered by the Chromium process tree is recorded; sounds from other apps are excluded.
