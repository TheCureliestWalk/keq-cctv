# Graph Report - keq-cctv  (2026-12-11)

## Corpus Check
- 61 files · ~63,961 words
- Verdict: corpus is large enough that graph structure adds value.
- Unclassified: 1 file(s) not represented in the graph (top: (none) 1)

## Summary
- 1198 nodes · 3793 edges · 53 communities (42 shown, 11 thin omitted)
- Extraction: 84% EXTRACTED · 16% INFERRED · 0% AMBIGUOUS · INFERRED: 598 edges (avg confidence: 0.85)
- Semantic extraction token usage was unavailable from the host.

## Community Hubs (Navigation)
- Core checks and archive
- ONNX detector models
- Archive storage and playback clock
- Playback controls and layout
- Settings and detection-area dialogs
- Camera wall rendering
- ONVIF profiles and events
- Settings and SQLite
- Tripwire crossing detection
- Tile zoom and trails
- Documentation and architecture
- AI frame scheduling
- Object tracking state
- WPF control templates
- Tile menus and image presets
- Recorder diagnostics
- Person trail tracking
- Recorder login transactions
- Authentication errors and capture
- Access guard integration tests
- Wall controls and event filters
- Camera identity and NVR indexing
- Event rows and thumbnails
- Live capture and frame buffering
- Detection feeds and projection
- Event clip playback
- Timeline navigation
- Detection startup and settings
- Protocol and access test files
- Runtime subsystem sources
- Detection identity matching
- FFmpeg diagnostics and timestamps
- FFmpeg raw frame decoding
- Serialization and settings sources
- Wall layout and camera selection
- Media and ONVIF integration tests
- Event archive and access sources
- Event selection and detail actions
- Clip assembly and thumbnails
- Tile image processing
- NVR search and replay
- Replay lifecycle
- Detection crop geometry
- Per-tile image presets
- Inference scheduling tests
- Application startup and exit
- Kalman motion filter
- Test project dependencies
- Application project dependencies
- Archive file pinning

## God Nodes (most connected - your core abstractions)
1. `MainWindow` - 154 edges
2. `Window` - 70 edges
3. `DetectionBox` - 63 edges
4. `Archive` - 53 edges
5. `KeqCctv` - 50 edges
6. `Tile` - 40 edges
7. `DeviceAccess` - 38 edges
8. `Onvif` - 38 edges
9. `TileVideoSurface` - 36 edges
10. `Alarm` - 35 edges

## Surprising Connections (you probably didn't know these)
- `PC archive controls` --semantically_similar_to--> `PC archive resilience`  [INFERRED] [semantically similar]
  README.md → docs/plans/Keq-CCTV-Improvement-Plan.md
- `SlowModel` --implements--> `IObjectDetectionModel`  [EXTRACTED]
  checks/DetectionSchedulingChecks.cs → src/KeqCctv/DetectionModels.cs
- `Live video and Person Tracking latency` --conceptually_related_to--> `Physical recorder LAN acceptance`  [INFERRED]
  PLAN.md → docs/plans/Keq-CCTV-Improvement-Plan.md
- `Keq CCTV memory for Gemini` --references--> `Keq CCTV Improvement Plan`  [EXTRACTED]
  MEMORY.md → docs/plans/Keq-CCTV-Improvement-Plan.md
- `Keq CCTV Implementation Plan` --references--> `Keq CCTV Improvement Plan`  [EXTRACTED]
  PLAN.md → docs/plans/Keq-CCTV-Improvement-Plan.md

## Import Cycles
- None detected.

## Hyperedges (group relationships)
- **Physical recorder LAN acceptance workflow** — docs_plans_keq_cctv_improvement_plan_physical_recorder_lan_acceptance, readme_test_recorder, readme_synchronized_archive_playback, readme_onvif_event_source_mapping [EXTRACTED 1.00]

## Communities (53 total, 11 thin omitted)

### Community 0 - "Core checks and archive"
Cohesion: 0.05
Nodes (30): AnnotatedExport, Alarm, DisplayKind, DisplayTime, Identity, ReportedSources, Archive, SegmentSnapshot (+22 more)

### Community 1 - "ONNX detector models"
Cohesion: 0.10
Nodes (7): DetectionChecks, DetectionImage, DetectionModels, PersonAppearance, RfDetrModel, DetectionLetterbox, YoloPersonModel

### Community 2 - "Archive storage and playback clock"
Cohesion: 0.07
Nodes (24): OnvifFixture, Actions, CheckedDigest, PlanChecks, ManualTime, Timestamp, TimestampFrequency, RecorderChecks (+16 more)

### Community 3 - "Playback controls and layout"
Cohesion: 0.06
Nodes (45): AiSource, Camera, CameraSource, Details, IsKeyboardFocusWithin, Kind, Name, Text (+37 more)

### Community 4 - "Settings and detection-area dialogs"
Cohesion: 0.09
Nodes (19): DetectionAreaForm, Crop, Tripwire, Form, ImportForm, Start, Video, SettingsForm (+11 more)

### Community 5 - "Camera wall rendering"
Cohesion: 0.08
Nodes (9): Coverage, MainWindow, JumpButton, WantsPlayback, DayEnd, DayStart, Pages, SelectedDay (+1 more)

### Community 6 - "ONVIF profiles and events"
Cohesion: 0.13
Nodes (7): CameraForm, Result, DeviceDetails, DeviceProfile, Notice, Onvif, StreamProfile

### Community 7 - "Settings and SQLite"
Cohesion: 0.10
Nodes (14): ConfigStore, Doorway, DetectionModelKind, RfDetr, Yolo26n, Settings, AiModelDirectory, Blob (+6 more)

### Community 8 - "Tripwire crossing detection"
Cohesion: 0.12
Nodes (13): TripwireChecks, TripwireCrossing, TripwireTracker, Point, Length, Track, Box, Foot (+5 more)

### Community 9 - "Tile zoom and trails"
Cohesion: 0.14
Nodes (4): PersonTrail, TileVideoSurface, FrameBounds, Source

### Community 10 - "Documentation and architecture"
Cohesion: 0.09
Nodes (23): Keq CCTV repository instructions, HTTP Digest authentication challenge, Keq CCTV Improvement Plan, Physical recorder LAN acceptance, Auto Cascade, Dahua NVR1108HS-W-S2, Deep SORT appearance model, Keq CCTV memory for Gemini (+15 more)

### Community 11 - "AI frame scheduling"
Cohesion: 0.12
Nodes (12): DetectionFrameHandler, DetectionSample, PersonDetection, CameraConnection, Number, CameraWorker, Confidence, Crop (+4 more)

### Community 12 - "Object tracking state"
Cohesion: 0.14
Nodes (11): DetectionBox, BoxMotion, PredictedBox, Track, Box, HasAppearance, Id, Motion (+3 more)

### Community 13 - "WPF control templates"
Cohesion: 0.10
Nodes (25): ActualWidth, Foreground, IsDropDownOpen, Body, Edge, PART_Button, PART_ContentHost, PART_Popup (+17 more)

### Community 14 - "Tile menus and image presets"
Cohesion: 0.11
Nodes (6): CameraSnapshot, Tile, FrameTimestamp, Root, ShowingVideo, VideoArea

### Community 15 - "Recorder diagnostics"
Cohesion: 0.20
Nodes (5): ConnectionResult, FirstFrames, DiagnosticCheck, RecorderDiagnostics, DiagnosticsForm

### Community 16 - "Person trail tracking"
Cohesion: 0.20
Nodes (7): PersonTrailChecks, PersonObservation, PersonTrailTracker, TrackingMethod, ByteTrack, DeepSort, Sort

### Community 17 - "Recorder login transactions"
Cohesion: 0.12
Nodes (12): AccessKey, AccessProtocol, Index, Onvif, Rtsp, AccessTestRun, Entry, Initial (+4 more)

### Community 18 - "Authentication errors and capture"
Cohesion: 0.14
Nodes (10): AccessFailure, Locked, MethodUnavailable, NeedsTest, Permission, ProtectionUnavailable, Rejected, DeviceAccessException (+2 more)

### Community 19 - "Access guard integration tests"
Cohesion: 0.22
Nodes (8): AccessChecks, SoapResponse, Requests, WithCredentials, AccessRecord, DeviceAccess, AcceptedReplacements, Shared

### Community 21 - "Wall controls and event filters"
Cohesion: 0.12
Nodes (12): AllEvents, EditButton, EventsButton, ImportButton, MotionEvents, NineView, PersonEvents, QuadView (+4 more)

### Community 22 - "Camera identity and NVR indexing"
Cohesion: 0.20
Nodes (3): Camera, DefaultRecorder, DeviceAddress

### Community 23 - "Event rows and thumbnails"
Cohesion: 0.13
Nodes (8): EventThumbnail, EventRow, AiSource, CameraSource, Details, Kind, Thumbnail, Time

### Community 24 - "Live capture and frame buffering"
Cohesion: 0.21
Nodes (8): LiveLatencyChecks, Frame, Pixels, RecordedDetections, Timestamp, VideoArea, FrameBuffer, PresentationClock

### Community 25 - "Detection feeds and projection"
Cohesion: 0.20
Nodes (8): TripwireLine, IsValid, DetectionFeed, HasTripwire, Rate, Status, OverlaySample, TrackingPreference

### Community 26 - "Event clip playback"
Cohesion: 0.25
Nodes (4): EventClipPlayer, Alarm, DecoderCompletion, Rate

### Community 27 - "Timeline navigation"
Cohesion: 0.17
Nodes (3): LiveButton, PlaybackButton, PlayButton

### Community 28 - "Detection startup and settings"
Cohesion: 0.20
Nodes (4): IObjectDetectionModel, Capture, Frames, Status

### Community 29 - "Protocol and access test files"
Cohesion: 0.15
Nodes (5): DiagnosticState, Fail, NoData, NotTested, Pass

### Community 30 - "Runtime subsystem sources"
Cohesion: 0.18
Nodes (3): CropInputChecks, EventRecorderChecks, KeqCctv

### Community 31 - "Detection identity matching"
Cohesion: 0.21
Nodes (6): DetectionTrackIds, Track, Box, Timestamp, VelocityX, VelocityY

### Community 32 - "FFmpeg diagnostics and timestamps"
Cohesion: 0.19
Nodes (4): FrameMetadata, TimestampPipe, MediaException, TimingUnavailable

### Community 34 - "Serialization and settings sources"
Cohesion: 0.18
Nodes (4): AlarmSource, Ai, Camera, None

### Community 35 - "Wall layout and camera selection"
Cohesion: 0.15
Nodes (5): CameraSearch, NextButton, PreviousButton, RemoveButton, TextBox

### Community 38 - "Event archive and access sources"
Cohesion: 0.18
Nodes (6): EventClipAvailability, Complete, Expired, Partial, Pending, Unavailable

### Community 39 - "Event selection and detail actions"
Cohesion: 0.18
Nodes (5): CameraList, Day, EventList, DatePicker, ListBox

### Community 43 - "Replay lifecycle"
Cohesion: 0.20
Nodes (8): Replay, AccessError, Completion, Failed, Frames, HasFrame, HasMediaTimestamps, Status

### Community 44 - "Detection crop geometry"
Cohesion: 0.28
Nodes (3): DetectionGeometry, DetectionRegion, IsValid

### Community 45 - "Per-tile image presets"
Cohesion: 0.22
Nodes (8): TileImagePreset, AdaptiveThreshold, ContrastEnhancement, Default, EdgeDetection, Grayscale, OtsuThreshold, Sharpen

### Community 46 - "Inference scheduling tests"
Cohesion: 0.32
Nodes (4): DetectionSchedulingChecks, SlowModel, ConcurrentCameras, SameCameraOverlap

### Community 49 - "Test project dependencies"
Cohesion: 0.33
Nodes (5): Microsoft.Data.Sqlite.Core (10.0.10), Microsoft.ML.OnnxRuntime (1.32.0), SQLitePCLRaw.bundle_e_sqlite3 (3.0.5), Microsoft.NET.Sdk, net10.0

### Community 50 - "Application project dependencies"
Cohesion: 0.33
Nodes (5): net10.0-windows, Microsoft.Data.Sqlite.Core (10.0.10), Microsoft.ML.OnnxRuntime (1.32.0), SQLitePCLRaw.bundle_e_sqlite3 (3.0.5), Microsoft.NET.Sdk

## Knowledge Gaps
- **191 isolated node(s):** `Requests`, `WithCredentials`, `ConcurrentCameras`, `SameCameraOverlap`, `Actions` (+186 more)
  These have ≤1 connection - possible missing edges or undocumented components. (Counts symbols only; 259 node(s) total have ≤1 connection when file, concept and rationale nodes are included.)
- **11 thin communities (<3 nodes) omitted from report** — run `graphify query` to explore isolated nodes.

## Suggested Questions
_Questions this graph is uniquely positioned to answer:_

- **Why does `MainWindow` connect `Camera wall rendering` to `Core checks and archive`, `Archive storage and playback clock`, `Playback controls and layout`, `Settings and detection-area dialogs`, `Settings and SQLite`, `Tile zoom and trails`, `Tile menus and image presets`, `Recorder diagnostics`, `Person trail tracking`, `Recorder login transactions`, `Authentication errors and capture`, `Windows UI dependencies`, `Wall controls and event filters`, `Camera identity and NVR indexing`, `Event rows and thumbnails`, `Detection feeds and projection`, `Event clip playback`, `Timeline navigation`, `Detection startup and settings`, `Runtime subsystem sources`, `Wall layout and camera selection`, `Media and ONVIF integration tests`, `Event selection and detail actions`, `Clip assembly and thumbnails`, `Tile image processing`, `Replay lifecycle`, `Per-tile image presets`?**
  _High betweenness centrality (0.306) - this node is a cross-community bridge._
- **Are the 11 inferred relationships involving `DetectionBox` (e.g. with `DetectionChecks.Run()` and `EventRecorderChecks.Run()`) actually correct?**
  _`DetectionBox` has 11 INFERRED edges - model-reasoned connections that need verification._
- **What connects `Requests`, `WithCredentials`, `ConcurrentCameras` to the rest of the system?**
  _191 weakly-connected nodes found - possible documentation gaps or missing edges._
- **Should `Core checks and archive` be split into smaller, more focused modules?**
  _Cohesion score 0.050560224089635855 - nodes in this community are weakly interconnected._
- **Why does `Window` connect `Playback controls and layout` to `Wall layout and camera selection`, `Settings and detection-area dialogs`, `Camera wall rendering`, `Event selection and detail actions`, `Recorder diagnostics`, `Wall controls and event filters`, `Camera identity and NVR indexing`, `Event clip playback`, `Timeline navigation`?**
  _High betweenness centrality (0.105) - this node is a cross-community bridge._
- **Should `ONNX detector models` be split into smaller, more focused modules?**
  _Cohesion score 0.10017730496453901 - nodes in this community are weakly interconnected._
- **Why does `DetectionBox` connect `Object tracking state` to `Core checks and archive`, `ONNX detector models`, `FFmpeg raw frame decoding`, `Media model source dependencies`, `Tripwire crossing detection`, `Tile zoom and trails`, `AI frame scheduling`, `Detection crop geometry`, `Person trail tracking`, `Live capture and frame buffering`, `Detection feeds and projection`, `Detection identity matching`?**
  _High betweenness centrality (0.084) - this node is a cross-community bridge._

## Extraction notes

- Snapshot of the working tree before the NVR channel parser fix.
- Semantic extraction covered five documents.
- The extractor flagged 193 references with no resolved endpoint and 2 self-loops. Graph assembly collapsed 188 repeated undirected edge entries. The exported graph has no missing endpoints.
- The extractor returned no symbols from `checks/Measure-KeqCctv.ps1` and `checks/Program.cs`.
- Graphify wrote `graphify-out/` into the working tree. The viewer, report, and graph data can be shared independently of the local extraction cache. See the [Graphify team workflow](https://docs.graphify.com/guides/team-workflows).
