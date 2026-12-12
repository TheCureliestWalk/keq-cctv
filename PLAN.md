# Keq CCTV Implementation Plan

## GitHub release on every push | 2026-12-12

Requested 2026-12-12. The repository already pushes to `origin` (github.com/TheCureliestWalk/keq-cctv).

- [x] Add `.github/workflows/release.yml`. On every push to `main`, build on `windows-latest` with .NET 10, publish `src/KeqCctv` self-contained for win-x64, zip it and create a GitHub release.
- [x] Version each release as `<csproj Version>.<run number>` (for example `v1.3.1.42`), stamp that version into the binaries and tag the pushed commit. Raise `<Version>` in `KeqCctv.csproj` for major, minor or patch changes.
- [x] Generate release notes from commits. FFmpeg is not bundled; the app uses PATH or the Settings path.

Verification: the version step reads 1.3.1 from the csproj. A local self-contained win-x64 publish with `-p:Version=1.3.1.999` passed, and KeqCctv.exe reports file version 1.3.1.999. Release build passed with 0 warnings and 0 errors.

## Xiaomi CMSXJ17A live view | 2026-12-12

Start-Xiaomi.cmd launches go2rtc with setup on localhost port 21984. Verified release 1.10.0 checksum and three distinct synthetic frames over RTSP TCP on 28554. Launcher syntax passed. Release build passed with zero warnings and errors. Account configuration found. Launcher YAML adjusted and syntax checked. Saved xiaomi17a in the running bridge. Two UDP timeouts and SD RTSP 404 blocked live verification. Release rebuild passed with zero warnings and errors.

- [x] Verify a loopback-only go2rtc release with synthetic video and FFmpeg over TCP. Keep account data outside Git.
- [ ] Use Add → Xiaomi in the local bridge, select the account region and match the device at 192.168.1.44. Stop if unsupported. Reconnection needs internet for Xiaomi keys.
- [ ] Save the generated source as xiaomi17a and verify moving frames for 60 seconds with FFmpeg. Try SD if HD fails.
- [ ] In the camera dialog (Dialogs.cs), add rtsp://127.0.0.1:28554/xiaomi17a as the RTSP URL. Leave recording and AI off. Confirm live motion, restart and reconnect via MediaEngine.cs. Remove the test profile and stop the bridge on rollback.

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
- [x] Add left-button drag to pan a zoomed video in Live and Playback, including the event player. Start panning after the Windows drag threshold. Constrain movement to the video edges. Move detection boxes and walking trails with the video. Preserve camera selection and double-click focus. Scrolling down to fit recenters the video.
- [x] Verified drag behavior, edge limits, independent tile position, overlay alignment, and reset to fit. The standard Release build passed with zero warnings and errors. All 176 core checks and 118 WPF smoke checks passed.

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

## Person Tracking and walking trails

Requested and approved on 2026-12-10. Add a **Person Tracking** toggle and a **Settings > Tracking Method** selector. Draw each detected person's walking trail on their live camera tile. The toggle defaults to off. ByteTrack is the default method. Deep SORT uses a local ONNX appearance model and reports an error when it cannot open the model.

- [x] Offer **SORT**, **Deep SORT**, and **ByteTrack**. ByteTrack is the default and is the method requested as “bytesort.” Use Kalman motion and overlap for SORT, appearance similarity for Deep SORT, and weak-detection continuation for ByteTrack. [SORT](https://arxiv.org/abs/1602.00763) · [Deep SORT](https://arxiv.org/abs/1703.07402) · [ByteTrack](https://arxiv.org/abs/2110.06864)
- [x] Place **Person Tracking** beside **AI Detection**. Default to off and remember the user's choice. Use detections from the active YOLO26n or RF-DETR model. If AI Detection is off, show that it must be enabled before trails appear.
- [x] Draw the last five seconds of observed foot positions as a fading line. Show a small arrow for recent movement. Give each track a stable color within the camera and break the line after a tracking gap. Keep trails on live tiles and project them through Main or Sub display geometry, crop, zoom, and resizing.
- [x] Keep the existing doorway and gate tripwire independent of the walking trail setting. Toggling trails or changing their method leaves crossing events and event recording active.

### Verification

- [x] Ran the required Release build on 2026-12-10 with zero warnings and errors. All 167 core checks and 111 WPF smoke checks passed. Live configuration hashes matched before and after smoke.
- [x] Exercised SORT, Deep SORT, and ByteTrack with both actual detector exports on an eight-frame translated person fixture. All six combinations produced an eight-point trail. Deep SORT produced a real appearance vector on each frame. Synthetic cases covered crossings between people, weak detections, missing observations, stationary people, and expired tracks.
- [x] Verified settings persistence, fading, crop and zoom alignment, and a tripwire event during a walking trail method switch. Verified the local Intel appearance model loads through ONNX Runtime. On the eight-frame Deep SORT fixture, YOLO26n measured 39.1 detector-only FPS and 29.4 FPS with appearance and tracking. RF-DETR measured 5.3 detector-only FPS and 5.0 FPS with appearance and tracking. These are short single-person CPU measurements.
- [ ] Measure sustained tracking FPS and identity continuity on physical cameras with multiple people and nighttime lighting.

The verified Deep SORT file is installed at `%LOCALAPPDATA%\KeqCctv\Models\deep-sort-reid.onnx`. It was converted from the checksum-verified Intel FP32 IR. Intel's published native ONNX returned nonfinite embeddings in the local ONNX Runtime tests. To reproduce the conversion, install `openvino2onnx==1.1.0` and `onnx==1.18.0` under Python 3.11, keep Intel's FP32 `.bin` beside the `.xml`, then run the following command. [Intel model manifest and checksums](https://github.com/openvinotoolkit/open_model_zoo/blob/master/models/intel/person-reidentification-retail-0287/model.yml)

```powershell
python -m openvino2onnx person-reidentification-retail-0287.xml deep-sort-reid.onnx -n -s
```

### Walking trail procedure

```mermaid
flowchart TD
    A["YOLO26n or RF-DETR detects objects"] --> B["Evaluate existing tripwire events"]
    A --> C{"Person Tracking enabled?"}
    C -->|Yes| D["Associate person boxes using the selected method"]
    D --> E["Keep five seconds of observed foot positions per track"]
    E --> F["Project trails and arrows onto the live camera tile"]
    C -->|No| G["Hide walking trails"]
```

## Live video and Person Tracking latency

Requested 2026-12-10 after trails and live video appeared slow. The running configuration had eight camera entries, RF-DETR selected, ByteTrack enabled, an AI target of 3 FPS per camera, and zero additional camera delay. The existing live wall used a fixed 600 ms display hold and an 8 FPS decode cap. All cameras shared one inference worker.

- [x] Reduce the fixed live display hold from 600 ms to 125 ms, plus each camera's saved additional delay. Cap live preview at 15 real frames per second and keep jitter relative to the display cutoff. Preserve the 8 FPS playback cadence, recording, and independent AI frame sampling.
- [x] Allow up to three inference workers with per-call ONNX input memory. Keep one inference in flight and one replaceable pending frame per camera. Verify concurrent work, per-camera ordering, latest-frame replacement, and isolated model inputs. Keep tripwire tracking separate and serialize access to the optional appearance model.
- [x] On this PC with the live app still running, a 48-frame offline probe measured RF-DETR at 3.8 aggregate FPS with one worker and 5.8 FPS with three. YOLO26n measured 14.5 and 26.6 aggregate FPS. These are total inference rates over synthetic fixture inputs. Eight cameras at a 3 FPS target request 24 inferences per second.
- [x] All 176 core checks and 111 WPF checks passed. FFmpeg fixtures verified 15 FPS live output, a 6 FPS source with no duplicated frames, an 8 FPS playback path, and unchanged 3 FPS AI sampling. Live configuration hashes matched before and after smoke.
- [x] The exact standard Release build compiled, and MSBuild could not replace the apphost held by the running app. A separate Release output at `src\KeqCctv\bin\LowLatency` built with zero warnings and errors. The existing live session stayed open.
- [ ] Recheck end-to-end video latency and achieved tracking FPS on the physical recorder after opening the updated build.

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

## 30-feature WPF implementation roadmap

Keep the Windows WPF app as the build target. Implement one feature at a time against the modules named below. Each numbered item describes the user-facing change, the implementation, and its acceptance test.

### Shared implementation rules

- Reuse the existing stream decoders, detector sessions, event player, and SQLite stores. Limit queues, cache sizes, and worker counts. Start CPU-, GPU-, or disk-intensive work only when the feature needs it.
- Use the same day and night clips to compare detection quality. Use the same physical camera layout and test interval to compare playback behavior, CPU, RAM, and GPU use. Record the baseline before tuning.
- For each feature, add a regression fixture for its acceptance condition. Build with `dotnet build .\src\KeqCctv\KeqCctv.csproj -c Release`, run relevant checks, update this plan with results, and commit the feature separately. Use a separate output directory if the running app locks the normal executable.

### Phase 1 — Camera reliability and resource control

- [ ] **1. Camera Health page.** In WPF, show last decoded frame age, achieved AI FPS, reconnect state, and last verified NVR replay per camera. Publish snapshots from the existing capture, detection, and diagnostics modules. Read them once per second. Verify that a stale feed and stale replay check are displayed distinctly and that opening the page starts no decoder.
- [ ] **2. Connection history.** Record state transitions for live video, recorder access, and ONVIF in a bounded SQLite history. Timestamp transitions in UTC and collapse repeated identical states. Add a per-camera history and CSV export. Verify a disconnect/reconnect yields one outage and exported entries contain no credentials.
- [ ] **3. Coverage gap report.** Use the existing PC and NVR indexes to calculate missing time ranges for the selected day. Merge overlapping clips before marking gaps and distinguish a failed index from a confirmed gap. Verify overlapping clips, a midnight boundary, and an unavailable NVR each produce the correct result.
- [ ] **4. Recorder clock check.** In recorder diagnostics, compare the available device time against the PC clock using a timed request. Show observed offset and uncertainty. Apply the recorder offset only when the user chooses to save it. Verify a fixture with a wrong recorder clock still resolves footage to the expected UTC range after adjustment.
- [ ] **5. Per-camera AI budget.** Add an optional target FPS and priority to AI Cameras and persist them by camera ID in SQLite. Apply per-camera caps in the existing scheduler while retaining a global inference limit and one pending frame per camera. Verify an overloaded scheduler honors priority while every enabled camera still gets work.
- [ ] **6. Main-on-focus stream profile.** Add an optional wall policy that uses substreams in grids and selects the main stream when a tile is focused. Reuse camera stream settings and serialize the affected decoder restart. Verify returning from focus restores the original layout and releases the main-stream decoder.

### Phase 2 — Playback, review, and evidence

- [ ] **7. Event search and filters.** Add date, camera, class, direction, source, and review filters to the Events pane. Index event metadata in SQLite with resumable import from existing event files. Load results in pages. Verify an older event outside the recent list can be found and opened at the correct timestamp.
- [ ] **8. Bookmarks and protected footage.** Let users name a bookmark, link it to an event or timeline range, and optionally protect relevant PC footage. Persist bookmarks in SQLite and apply protection in archive retention. Verify a protected clip survives pruning and ordinary retention resumes when protection is removed.
- [ ] **9. Event review queue.** Add Correct, False alert, and Unsure states plus a note. Key reviews by stable alarm identity and use existing thumbnail and player controls. Verify a review survives restart and a later second detection source keeps the existing review.
- [ ] **10. Missed-event marker.** Let users select a camera and mark a missed event on the timeline, with class, direction, and an optional note. Save it separately from detector-generated events and link it to the recording and training capture action. Verify a manually marked crossing can be replayed and exported as a labeled example.
- [ ] **11. Export a selected time range.** Add start and end markers to playback and use the existing archive index and FFmpeg export path. Show coverage before exporting and expose any gaps in the output. Verify a range spanning two segments exports with the chosen bounds and an actual gap stays visible.
- [ ] **12. Incident export bundle.** Bundle selected clips, snapshots, and an event CSV with a manifest containing camera names, UTC ranges, and SHA-256 hashes. Write to temporary storage before publishing the bundle. Verify all hashes match and canceling leaves no final bundle.

### Phase 3 — AI and tripwire accuracy

- [ ] **13. Tripwire Test Mode.** Run the current detector and tripwire against a saved clip inside a test session. Show observed boxes, the line, crossing direction, and each resulting event. Keep test events out of the live archive. Verify a crossing fires and walking around the endpoint does not.
- [ ] **14. Main/substream alignment calibration.** Add a per-camera timing adjustment and a preview with the same moving target in both streams. Apply the offset at overlay selection using a shared monotonic clock. Verify a known fixture offset improves alignment and leaves recorded event timestamps unchanged.
- [ ] **15. Motion-gated AI.** Add an optional mode that uses a reliable camera motion signal to raise AI from a low idle rate to the configured target. Keep periodic idle checks and a timed cooldown. Verify missed motion notices still allow periodic detection and idle inference work drops under the same camera layout.
- [ ] **16. Per-camera class filters.** Add independent class selections for live boxes, event alerts, and tripwire events. Persist the selection by class name so custom model class IDs can change. Verify a class can appear on video without firing an alert and the choice survives a model switch.
- [ ] **17. Multiple named tripwires.** Allow multiple lines and direction rules per camera with stable IDs. Feed the same confirmed detections into each line and record the line name in the event. Migrate existing lines as the first entry. Verify crossing line A produces an event attributed to A while line B stays silent.
- [ ] **18. Scheduled alert rules.** Add per-camera or per-line schedules, direction filters, and alert cooldowns. Apply them when publishing alert actions and retain reviewed recording availability. Verify the same crossing triggers during the active interval and is suppressed outside it, including a schedule that wraps midnight.

### Phase 4 — Training and model management

- [ ] **19. Send event or playback frame to Training Studio.** Capture the source frame at the selected time, with camera and timestamp provenance. Use approved review actions to enqueue frames as drafts and let users confirm suggested boxes. Verify image export has no burned-in detection boxes and the resulting draft reopens in the editor.
- [ ] **20. Annotation editing and shortcuts.** Add box selection, move and resize handles, class reassignment, undo, redo, and skip-to-next-draft. Keep saved bounds normalized, and mark edited reviews pending again. Verify dragging at a letterboxed edge stays within the image and undo restores the previous saved box.
- [ ] **21. Dataset health check.** Show image counts by class, camera, and time. Flag invalid geometry and duplicate frames before export. Group adjacent frames from the same camera session on one side of the training/validation split. Verify two captures from one burst never appear on opposite sides.
- [ ] **22. Model comparison on saved clips.** Run selected detector versions sequentially against the same reviewed dataset and show precision, recall, missed crossings, and inference time. Use one decoder and release each model before loading the next. Verify both candidates receive the same evaluation frame IDs.
- [ ] **23. Model library and rollback.** Track the trained ONNX path, base checkpoint, dataset snapshot, class map, and validation results in SQLite. Validate a candidate and preserve the last working selection for one-click rollback. Verify an incompatible model leaves the current detector active after restart.
- [ ] **24. Training job history and resume.** Persist job state and selected options, keep an interrupted run’s usable checkpoint, and expose Resume or Discard. Allow one local training job at a time and explicitly release its process on cancel. Verify resuming an interrupted job starts from its checkpoint instead of restarting at epoch one.

### Phase 5 — Operations and delivery

- [ ] **25. Archive usage dashboard.** Break local storage down by continuous recordings, event clips, and imports using the existing archive inventory. Audit unindexed files in a background scan on demand. Verify totals reconcile against fixture sizes and unknown files appear separately.
- [ ] **26. Archive integrity and repair report.** Detect missing segment files, unreadable indexes, and orphan files. Preview every proposed repair, then back up the affected metadata and apply only confirmed changes. Verify a broken index can be rebuilt without deleting source video.
- [ ] **27. Configuration backup and restore.** Export camera profiles, layouts, AI settings, and rules into a versioned backup with a preview before import. Exclude device passwords by default and prompt for missing credentials after restore. Verify a backup restores choices without exposing credentials or replacing settings when validation fails.
- [ ] **28. Saved camera layouts.** Persist named layouts with explicit tile positions and camera IDs in SQLite. Add quick switching in the wall toolbar and leave an empty tile when a camera is removed. Verify layouts reopen with the same positions after restart or camera reordering.
- [ ] **29. Desktop notifications.** Let users subscribe per camera, class, or direction. Deduplicate notifications and link them to the existing event player. Keep image previews off by default. Verify a burst of repeated notices creates one notification and opens the correct event.
- [ ] **30. Versioned WPF release and rollback.** Package a testable Windows release with a versioned output path and a published checksum. Keep settings and recordings outside the install folder. Verify a clean Windows test install can start and that replacing the app with the previous build leaves the archive accessible. [Microsoft Windows desktop packaging guide](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/publish-first-app)
