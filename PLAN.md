# Keq CCTV Implementation Plan

Update this file whenever you add a feature or modify code. Record the intended behavior before editing code and the verification result afterward. Use `docs/plans/Keq-CCTV-Improvement-Plan.md` for the earlier recorder work and its LAN acceptance targets.

Run a fresh Release build after code changes using the command in [AGENTS.md](AGENTS.md). Record the result in the relevant verification section.

## Camera wall controls and snapshots

Requested 2026-12-07. Keq CCTV uses WPF on .NET 10. Reuse its wall layout, decoded frames, theme, and smoke test.

### 1. Focus a camera from the wall

- [x] Add smoke checks for opening a camera from page two of the 2×2 wall and restoring that page. Cover opening from 3×3 and explicitly choosing the one-camera layout.
- [x] In `MainWindow.xaml.cs`, handle a double left-click on a populated tile. Save the current layout and page, open the clicked camera in the one-camera layout, and restore the saved layout and page on the next double-click. Selecting a layout from the toolbar clears the saved state. Single click still selects the camera. Use the same gesture in Live and Playback.

### 2. Show per-camera live jitter

- [x] Add smoke checks for a normal frame, a one-second gap, a growing gap, and recovery. Check that one tile's gap leaves another tile green.
- [x] Update the bottom-right status on each live tile from the age of its last displayed frame. Measure against the existing display cutoff so intentional buffering is excluded. After one full second without a fresh frame, show `Jitter N s` in red, including during reconnect. Restore green `Live` on a fresh frame. Keep startup and playback labels available. Preserve the recorder state in the live label tooltip.

### 3. Capture a camera frame

- [x] Add smoke checks for menu availability, the PNG dimensions and pixel data, Windows-safe folder names, and captures made in the same second.
- [x] Put `Capture` with a camera icon in each populated tile's context menu. Enable it when the tile displays a frame in Live or Playback. Freeze a copy of the displayed frame before saving it in the background.
- [x] Save the 640 × 360 PNG under Windows Documents at `KeqCCTV\{Camera_Name}\yyyy-MM-dd_HH-mm-ss.png`, using local time when Capture is invoked. Replace invalid folder characters with `_` and add `_2`, `_3`, and so on for same-second collisions. Show save success or failure in the status bar.

### Camera tile procedure

```mermaid
flowchart TD
    Tile[Camera tile] -->|Double-click| Layout{Current view}
    Layout -->|Multiple cameras| Focus[Save layout and page, then show clicked camera]
    Layout -->|Focused camera| Restore[Restore saved layout and page]
    Layout -->|Single view from toolbar| Stay[Keep single view]

    Tile -->|Live render tick| Frame{Fresh frame available?}
    Frame -->|Yes| Live[Render frame and show green Live]
    Frame -->|No| Gap{Last frame at least 1 s behind the display cutoff?}
    Gap -->|Yes| Jitter[Show elapsed seconds in red]
    Gap -->|No| Wait[Keep current status]

    Tile -->|Right-click| Menu{Frame displayed?}
    Menu -->|No| Disabled[Disable Capture]
    Menu -->|Yes| Capture[Enable Capture]
    Capture -->|Click| Freeze[Freeze displayed frame]
    Freeze --> Save[Save timestamped PNG in the camera Documents folder]
    Save --> Report[Report success or failure]
```

### Verification

- [x] Release build and WPF `--smoke-test` passed.
- [x] `checks/KeqCctv.Checks.csproj` passed with local loopback access for the ONVIF test server.
- [ ] Verify with a physical recorder on its camera network. The smoke tests use synthetic frames.

## Camera zoom, AI detection, image processing, and event clips

Requested 2026-12-07. The user approved both design rounds. The four features are implemented.

Implement zoom and image processing first. Add YOLO26n sampling and overlay alignment next. Finish event recording and playback with both ONVIF and YOLO26n sources.

Keep zoom, presets, and overlays in the wall renderer. Keep stream pairing in camera settings, run inference independently of wall pagination, and pass accepted ONVIF and AI events through the same event log. Use a separate clip player so review leaves the synchronized wall position available.

### 4. Zoom where the cursor points

- [x] In Live and Playback, zoom the video under the cursor when the mouse wheel moves over a tile showing video. Keep the image point beneath the cursor fixed as the image scales. Track zoom per tile and clamp zoom between the original fit-to-tile size and 8×.
- [x] Verify cursor anchoring, tile independence, the original-size limit, and containment within the tile. Verify that overlays and video stay aligned during zoom and resize.

### 5. Detect objects with YOLO26n

- [x] Add a global **AI Detection** toggle in the top-right Settings area. Use one rate setting from 1 to 20 FPS, with a default target of 3 FPS per camera. Apply it to all configured cameras with substreams, including cameras off the current page. Keep live inference running while reviewing recordings. Show the achieved rate when a camera falls below the target.
- [x] Let the user select a local `yolo26n.onnx` file in Settings. Validate the model input and output when selected, report incompatible models in Settings, and run inference offline. [Ultralytics YOLO export documentation](https://docs.ultralytics.com/modes/export)
- [x] Run YOLO26n inference on the substream. Show person boxes over the selected Main or Sub live view and keep that stream selection. Keep live detections off recorded footage during review.
- [x] Reverse resize and letterboxing for inference. Normalize boxes to the substream image and project them into the displayed video viewport. Apply the same viewport and zoom transform to video and boxes. Use companion streams with the same field of view. Check alignment across different resolutions and aspect ratios.
- [x] For the built-in recorder, derive the companion stream from the channel. For other cameras, add paired RTSP addresses or ONVIF profiles.
- [x] Verify independent sampling and bound decoder and inference threads. Compare six loopback live feeds with AI off and at both target settings.

### 6. Add per-camera image processing

- [x] Add an **Image Processing** submenu to the camera tile context menu. Offer one display preset per camera. Include **Grayscale**, **Otsu Threshold**, **Adaptive Threshold**, **Contrast Enhancement**, **Sharpen**, **Edge Detection**, and **Default**. **Default** restores unprocessed display.
- [x] Verify that choosing **Default** restores the original frame and that changing one camera's processing leaves other cameras' views intact. Verify detection, PNG captures, and recordings continue to use source pixels.

### 7. Record and play Motion and Person event clips

- [x] Accept Motion from ONVIF and Person from either ONVIF or YOLO26n. Merge duplicate reports of the same event before recording.
- [x] Record main-stream footage from 10 seconds before to 10 seconds after each event and associate it with the event row. Maintain a rolling pre-event buffer when **Record locally** is off. Honor the archive storage limit and label clips with missing footage after startup or a disconnect. Finalization typically becomes eligible about 40 seconds after the last linked event to allow late, overlapping notifications.
- [x] For overlapping windows on the same camera, save one clip covering the combined interval and link each event to its own 20-second window. Keep events from different cameras independent.
- [x] Double-click an event to open its own clip window in a single-camera player and start at the beginning of that window. Provide Play, Pause, a seek bar bounded to the window, and 1×, 0.5×, and 0.25× speeds. Keep **Jump to event** for synchronized archive playback.
- [x] Apply the archive's optional age-based retention rule to finalized event clips. Keep retention off by default and protect clips open in the player. Verify that one expired shared recording is removed once and that each linked event reports its footage as expired.

### Verification

- Release build, 65 WPF smoke checks, and 112 core checks passed. The standard Release build was rerun successfully on 2026-12-07 with zero warnings and zero errors.
- Real FFmpeg loopback playback and an official YOLO26n ONNX export verified person boxes from a portrait Sub feed, Main frame geometry, complete pre-roll and post-roll, shared coverage for overlapping alarms, and seeking into the saved MKV.
- Six loopback live decoders delivered 7.80 FPS per tile with AI off. With AI set to 3 FPS, detection reached 2.85–3.21 FPS per camera and the wall delivered 4.84–5.70 FPS per tile. With AI set to 20 FPS, detection reached 5.57–6.61 FPS per camera and the wall delivered 4.79–5.08 FPS per tile. These measurements used the local CPU and loopback feeds.
- [ ] Verify connection limits, overlay alignment, playback gaps, and sustained FPS on the physical recorder network.

### AI Detection setup repair

- The saved configuration had AI Detection off and no model selected. FFmpeg resolved, all four configured Sub streams were reachable, and the reference YOLO26n model ran on all four when supplied directly.
- [x] Discover a local `Models\yolo26n.onnx` under the app data folder when no model has been selected. Preserve any explicit model choice and surface a missing path during setup.
- [x] Open Settings from the AI toggle when no model is available. Enable detection after saving a valid model.
- [x] Keep settings writes disabled in the smoke session. The regression run against the original toggle overwrote the saved camera settings. The updated smoke suite leaves the normal settings file byte-for-byte unchanged.
- [x] Install the verified model in the local model folder and save the enabled AI setting. Release build passed with zero warnings and errors. The WPF suite passed 66 checks and the core suite passed 113 checks.
- [x] Verify after the user re-entered channels 1–4. The running app showed AI Detection on, started four Sub inference workers at the saved 3 FPS target, and logged new YOLO26n person events.
- The original settings file could not be recovered. The existing event log remains on disk with its original camera IDs.

## Distant object detection and doorway crossings

Requested 2026-12-10. Add a selectable offline detector and track people and cars across a doorway or gate. Pilot the higher-resolution detection path on one selected camera.

Implementation authorized 2026-12-10. Repair the current build baseline, preserve settings from both local configuration formats, and isolate verification from the live installation. Use the live tile context menu to draw a detection area and tripwire. Save those coordinates per camera.

### 8. Model selection and RF-DETR

- [x] Add **Settings > Detection Model** with **YOLO26n** and **RF-DETR**. Keep YOLO26n as the default for existing configurations. Remember each detector's local ONNX file and restore the selected detector after restarting the app.
- [x] Support the official **RF-DETR Nano** FP32 object-detection ONNX export. Reuse ONNX Runtime and the frame scheduler. Validate the model before switching. Apply reference preprocessing and decode the box and class-logit tensors using the export's sparse COCO class IDs. [Roboflow ONNX reference](https://rfdetr.roboflow.com/latest/exports/onnx/)
- [x] Map both detectors' boxes, class labels and confidence to the same frame coordinates. Preserve the overlay, FPS setting and confidence threshold. Person alerts require a person-class detection.
- [x] Load the replacement detector before retiring the active one. Show a clear error for missing, incompatible or unreadable model files. A model-only change leaves live streams and event buffers running.

The verified RF-DETR Nano export is installed at `%LOCALAPPDATA%\KeqCctv\Models\rfdetr-nano.onnx`. The saved model selection stays in place until changed in Settings.

### 9. Higher-resolution detection for a distant doorway

- [x] Add a per-camera option to draw an inference region around the doorway and approach. Crop the Main stream before scaling to model input. Default to the Sub stream on cameras without a crop. A main-only camera with a configured tripwire uses the Main stream. [Ultralytics small-object guide](https://docs.ultralytics.com/guides/high-resolution-tiling)
- [x] Map boxes from the crop back to the full frame and keep them aligned during zoom and resizing. Apply Main or Sub display geometry when projecting boxes. Require Main and Sub profiles to have the same field of view.
- [ ] Compare YOLO26n and RF-DETR Nano on the same annotated day and night clips from the doorway. Include YOLO26s as a comparison benchmark for the cropped view. Record missed people and cars, false detections, actual inference FPS, event delay and impact on the camera wall.

### 10. Directional doorway and gate events

- [x] Add a virtual tripwire drawn across the doorway or gate, with configurable Enter and Exit directions. Use ByteTrack-style high- and low-confidence association to track people and cars. Trigger a crossing when the same track crosses the bounded line. Use the bottom center of the box and a small deadband to suppress jitter. [ByteTrack](https://docs.ultralytics.com/modes/track) · [Object crossing](https://docs.ultralytics.com/guides/object-counting)
- [x] Record the camera, object class, direction and time in each crossing event. Reuse event playback and the 10-second pre-roll and post-roll. Keep the track through one pass and allow a new event when it crosses back. Keep the existing Motion and Person events.
- [ ] If the use case requires confirming that a door is physically open, treat a door contact sensor as a separate condition. The tripwire can run independently.

### Verification gates

- [x] Release build passed on 2026-12-10 with zero warnings and errors. The core suite passed 136 checks. The WPF smoke suite passed 93 checks with both model exports and generated event footage. The live configuration hash matched before and after smoke.
- [x] Exercised the official YOLO26n and RF-DETR Nano FP32 exports on ten selected COCO128 person and car annotations at confidence 0.25 and IoU ≥ 0.5. YOLO26n matched 4 of 5 people and 4 of 5 cars. RF-DETR matched 5 of 5 people and 4 of 5 cars. Both applied confidence filtering. The settings dialog staged both directions and rejected missing and incompatible files. SQLite reload preserved both model paths, per-camera geometry and DPAPI-protected credentials.
- [x] Verified native cropping with FFmpeg and checked projected boxes, true crossings, parked cars, lingering people, endpoints, weak detections, quick crossings, reverse crossings and reconnects with controlled fixtures. A generated 20-second crossing clip verified pre-roll and post-roll bounds, pause, seeking and quarter-speed playback. Existing ONVIF, live tile, zoom, capture and image-processing checks passed.
- [ ] Pilot one physical doorway on annotated day and night footage. Switch detectors repeatedly with feeds running. Measure recall and false alerts, compare both models with YOLO26s, and verify the camera’s rolling Main-stream clip covers 10 seconds on each side of the crossing.

### Detection and crossing procedure

```mermaid
flowchart TD
    A["Settings selects YOLO26n or RF-DETR"] --> B["Load and validate the ONNX model"]
    B -->|Pass| C{"Camera has a detection area?"}
    B -->|Fail| D["Show the error and keep the active model"]
    C -->|Yes| E["Crop native Main stream frames"]
    C -->|No| F["Read Sub, or Main for a main-only tripwire"]
    E --> G["Sample at the configured rate and run inference"]
    F --> G
    G --> H["Map detections to full-frame coordinates"]
    H --> I["Draw confidence-filtered boxes on the live tile"]
    H --> J["Track people and cars for a configured tripwire"]
    J --> K{"Same track crossed the bounded line?"}
    K -->|Yes| L["Log class, direction, camera, and time"]
    L --> M["Save Main stream footage from the rolling buffer"]
    M --> N["Double-click the event to play its 20-second window"]
```

## Recorded detection overlays and event thumbnails

Requested 2026-12-11. Preserve detection boxes in local recordings, give tracked objects stable numeric IDs, and show a snapshot and detection source on each event row.

Implementation approved 2026-12-11. Store overlay samples separately from video so existing clips remain playable and source video stays intact. Support overlays in both local playback paths and provide annotated export from the event player.

- [x] Save normalized detection boxes, class, confidence, and track ID with UTC acquisition timestamps. Align overlays with local playback. Keep the source recordings and provide **Export annotated clip** in the event player to write an MP4 with visible boxes. Age out detection records under the archive retention policy.
- [x] Assign numeric IDs per camera and tracking session. Reuse IDs for matching detections and expire lost tracks after a bounded gap. Show the ID beside the class on live and recorded boxes, including when walking trails are off.
- [x] Show thumbnails at the left of event rows. Extract the nearest frame from the linked clip when it is ready. Load thumbnails in the background, cache them in memory, and use a placeholder when footage is unavailable.
- [x] Show accessible camera and AI source icons beside each event label. Preserve source attribution across restart and display both icons on corroborated events while keeping one row and one clip link.
- [x] Release build passed with zero warnings and errors. All 184 core checks and 121 WPF smoke checks passed in the working checkout. Tests covered stable IDs, saved overlays in playback, rendered boxes in an exported MP4, nearest-frame thumbnails, and source persistence and legacy compatibility. A separate checkout of the staged files also built successfully.
- [ ] Measure overlay alignment on physical cameras. Independent Main and Sub streams use acquisition time for alignment. Existing clips recorded before overlay capture can play without boxes.

## NVR recording index channel numbering

- [x] Decode the recorder's zero-based channel in search results while retaining one-based channels for search requests and playback. The regression fixture verifies that the index excludes neighboring channels and snapshots.
- [x] Verified on 2026-12-11. The physical NVR returned 146 recordings for Channel 6 and Keq CCTV's replay engine decoded a frame over RTSP. All 184 core checks and 121 WPF smoke checks passed. The running app locked the standard Release executable. The Release build in `src/KeqCctv/bin/NvrFix` passed with zero warnings and errors.
- [x] Built the staged changes in isolation with the standard Release command. The build had zero warnings and errors, and all 144 core checks in that snapshot passed.

## NVR fallback in the event player

- [x] Double-click or press Enter on an event without a playable PC clip to load NVR footage for that camera. The event player searches from 10 seconds before the event through 10 seconds after it, shows gaps and recorder errors, honors PC-only playback, and keeps annotated export available for local clips.
- [x] Verified on 2026-12-11 with a saved Channel 6 event and an empty PC archive. The dialog decoded footage from the physical recorder, paused, sought to a new position, resumed at quarter speed, and released the decoder on close. PC-only mode kept the dialog on local playback. All 184 workspace core checks and 121 WPF smoke checks passed. The running app locked the normal executable. The Release build in `src/KeqCctv/bin/NvrFix` passed with zero warnings and errors.
- [x] Verified the staged snapshot with the standard Release command, all 144 core checks, and the same physical NVR event playback test.

## Playback tab crash fix plan

Investigated 2026-12-11. The goal is to open Playback with the Events pane populated and keep event names readable to Windows UI Automation. This is a C# and WPF fix in the event model and event list. The crash occurs during WPF layout and can surface whenever an automation client queries event rows.

### Confirmed cause

- [x] Analyzed the two Windows crash dumps from 11:16 and 11:17 local time. Both show `InsufficientExecutionStackException` on the UI thread. WPF `ItemAutomationPeer.GetNameCore()` calls `EventRow.ToString()`, which formats the nested `Alarm`. The generated `Alarm.PrintMembers()` follows the public `Alarm.Identity` property, which returns the same alarm or an alarm copy that points to itself. Formatting repeats until the stack runs out. [Microsoft .NET dump analysis](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-dump)
- [x] Reproduced on the `NvrFix` Release binary in an isolated STA WPF probe. Direct `Alarm.ToString()` and `FrameworkElementAutomationPeer.GetName()` on a `ListBoxItem` both failed for legacy alarms and alarms confirmed by both camera and AI. The probe used synthetic events and required no recorder connection.

### Implementation and verification

Started 2026-12-11. Add and run the core and WPF regressions before changing either formatter.

- [x] Added core regressions in `checks/PlanChecks.cs` for legacy and camera-plus-AI alarm formatting, identity, source attribution, and serialization.
- [x] Extended the Playback smoke test in `src/KeqCctv/MainWindow.Smoke.cs` to enter Playback twice and verify the WPF automation name for each event row in NVR-first and PC-only mode. The new core and WPF checks reproduced `InsufficientExecutionStackException` before the patch.
- [x] Added explicit `ToString()` overrides to `Alarm` and `EventRow`. The row uses its event kind, camera name, and displayed time as its automation name. The alarm uses the event kind and its round-trip timestamp.
- [x] Verified on 2026-12-11. All 186 workspace core checks and all 129 WPF smoke checks passed. A Windows UI Automation client read both event names and both source icons on corroborated rows after repeated Live and Playback transitions. The event dialog streamed a saved Channel 6 event from the physical NVR, paused, sought, and resumed at quarter speed. PC-only mode kept the dialog on the PC archive.
- [x] Ran the required Release command after both code changes. The running app locked the standard executable. The `src/KeqCctv/bin/PlaybackFix` Release build passed with zero warnings and errors.
- [x] The isolated staged snapshot passed the standard Release build with zero warnings and errors, all 146 core checks, and all 104 WPF smoke checks.

## Low-cost alignment of live detection boxes

- [x] Reuse each detection track's velocity to project its confirmed box to the displayed main-stream frame timestamp. The streams use a shared monotonic acquisition clock. The same inference rate, model, and decoder supply observations. Limit prediction to 450 ms, hold that position until the sample reaches the 1.5-second expiry, and skip samples acquired after the displayed frame. Keep recorded overlays and tripwire decisions based on confirmed detections.
- [x] Verified in-between motion, image boundaries, future and stale samples, and reconnect resets. The running app locked the standard executable. The Release build in `src/KeqCctv/bin/OverlayAlignment` passed with zero warnings and errors. All 188 workspace core checks and 130 WPF smoke checks passed. The isolated staged snapshot passed the standard Release build, 148 core checks, and 105 WPF smoke checks.
- [ ] Measure the remaining main/substream timing difference on physical cameras before deciding whether to add per-camera offset calibration. Compare CPU, RAM, and GPU use against the previous build on the same camera layout.

## Per-camera AI and custom detector training

- [x] Added **AI Tools → AI Cameras** with separate detection and object tracking toggles. Settings persist by camera ID in SQLite. Existing cameras default to enabled. Detection skips unchecked cameras, object tracking skips ID and trail work when unchecked, and tripwire keeps its crossing tracker when camera AI is enabled.
- [x] Added **AI Tools → Training Studio** using the box drawing, class selection, and review workflow in `D:/MasterProject/EDITOR_SOFTWARE.md`. Capture a clean live frame, enter a class name, and drag a box. Drafts and reviews live in `%LOCALAPPDATA%/KeqCctv/Training/training.db`, with PNGs and model files in adjacent folders. A reviewed image with no boxes is a negative sample.
- [x] Export a local YOLO dataset with separate training and validation images. The trainer keeps at least one example of each class on both sides of the split. Choose a Python executable with Ultralytics, PyTorch, and ONNX, then choose YOLO26n or YOLO26s. YOLO26n and CPU are the defaults. Training uses batch size two, no image cache, and a cancellable background process. **Use selected model** validates the saved ONNX and updates the existing detector selection in SQLite. The master **AI Detection** toggle still controls live inference. [Ultralytics training documentation](https://docs.ultralytics.com/modes)
- [x] Verified SQLite settings and annotations, normalized label export, custom class names, UI capture and review, and a real one-epoch CPU YOLO26n training and ONNX export using synthetic images. Keq CCTV loaded and ran the exported model. The Release build in `src/KeqCctv/bin/TrainingStudio` and the isolated staged Release build passed with zero warnings and errors. The standard executable was locked by the running app. The workspace passed 192 core checks and 134 WPF smoke checks. The isolated stage passed 152 core checks and 109 WPF smoke checks.
- [ ] Collect representative camera footage and compare precision and recall on unseen images before depending on the custom model for alerts.

The end-to-end workflow probe also exercised the C# training process from a reviewed SQLite dataset, verified ONNX validation and model library storage, and reloaded the selected path from a separate SQLite settings database.

## Avalonia camera workspace

Rolled back at the user's request. The WPF project is the active build target.

The running app locked the standard executable. Release output in `src/KeqCctv/bin/WpfRestored` built with zero warnings and errors and passed 133 WPF smoke checks.

- [x] Added a Windows Avalonia workspace alongside the WPF application. It uses a slate camera rail, near-black video surfaces, cyan live indicators, and separate NVR and PC colors on the playback timeline. The Events pane can collapse and the wall supports one, four, and nine tiles.
- [x] Reused the existing configuration, archive, FFmpeg capture, recorder index, shared playback clock, and replay engine. The workspace supports camera search, paging, focus and restore, playback date and seeking, source selection, archived detection boxes, and jumping from existing events. It decodes visible cameras only and shares the Windows single-instance lock with WPF. The `--demo` mode uses simulated cameras and requires no recorder access.
- [x] Built the Avalonia Release workspace with zero warnings and errors. The Avalonia demo checks passed and the native playback screen was rendered for visual review. All 192 workspace core checks passed. The running WPF app locked the standard executable, so the new workspace was built to `src/KeqCctv.Avalonia/bin/Workspace`.
- [x] Built both Release projects from the isolated staged snapshot with zero warnings and errors. The 11 Avalonia demo checks and 108 WPF smoke checks in that snapshot passed.
