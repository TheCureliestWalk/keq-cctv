# Keq CCTV

Keq CCTV is a Windows desktop viewer for RTSP cameras and compatible ONVIF devices. The camera wall supports one, four or nine tiles per page. Playback uses one date, playhead, and play/pause control for all visible cameras.

## Run on the camera network

1. Extract the release ZIP and run `KeqCctv.exe`. Install the x64 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) if Windows prompts for it.
2. Install a [Windows FFmpeg build](https://ffmpeg.org/download.html#build-windows). Keep `ffprobe.exe` beside `ffmpeg.exe` for clip imports. Put both next to the app, add their directory to PATH, or choose `ffmpeg.exe` in **Settings**.
3. Choose **Connect recorder** for the NVR1108HS-W-S2 at `192.168.1.199`. The username is prefilled as `admin`. Enter the password and pick channel 1 through 8 and the main or sub stream. Keq CCTV fills the RTSP address using the recorder's port 554. Save each channel you want to watch. For recorder events, use **Inspect ONVIF device** and select the matching profile or enter its event source token. Keq CCTV can reuse credentials already saved for this recorder in your Windows profile.
4. For a different device or a manual RTSP URL, choose **Add camera**. Use the host and port or the full ONVIF service URL for a device with a custom port. On a shared recorder, confirm the event source token per channel. If RTSP and ONVIF use different accounts, enter the RTSP login in its URL and the ONVIF login in the separate credential fields.
5. Select **Test recorder** after adding channels. The report separates network, RTSP access, first frames, NVR index and replay, ONVIF subscription, and observed event delivery. There are up to five video opening samples per reachable channel. Trigger a test event on the named channel during the test. **Export CSV** saves the results with UTC time and available version information.
6. Enable **Record locally** if you want a separate PC archive. Set its maximum size and optional retention under **Settings**.

## When the recorder rejects a login

Keq CCTV stops automatic login attempts across live video, recorder playback and search, and ONVIF when those features use the same rejected credentials on the same device. Closing the app, refreshing playback, or running diagnostics keeps that login stopped.

If you see **Login rejected**, edit the affected camera entries, save the corrected username or password, and choose **Test recorder**. The app tests the changed credentials once before resuming automatic connections. A camera that still has the old credentials remains stopped. **Device account locked** points to the recorder's account status, and **Access denied** points to the operation's permissions. Temporary network failures still reconnect automatically.

## Playback and events

- Open **Playback**. **NVR, then PC** is the default. Blue timeline bars show NVR recordings and green bars show PC recordings. Select a recording date and click a track to seek the visible channels together. If an NVR recording is missing or its stream fails, the PC archive is used where footage exists.
- The NVR connector reads the recorder's date index and opens timed RTSP replay. The configured account needs access to recordings. Set the recorder's actual UTC offset in **Settings** so the date search uses the same clock. The initial offset is +07:00.
- **PC archive only** lets you review Keq CCTV captures or clips exported from any recorder. Select a camera, choose **Import clip**, and enter the clip's actual start time and UTC offset.
- Motion and person alerts come from a configured ONVIF event service. Keq CCTV uses the selected event source token or matches the recorder channel advertised in the ONVIF stream URL. An ambiguous channel is flagged instead of being guessed. Person alerts require the device to publish a recognizable person event.
- **Jump to event** moves the playback time for all visible cameras. Playback schedules decoded frames by presentation time when provided by FFmpeg. The start of NVR playback is an estimate because the recorder can seek to a nearby keyframe. The tile labels approximate timing. Live video uses arrival-time buffering and the per-camera delay setting. Video playback is silent.
- Double-click a Motion, Person, or doorway crossing event to play its saved Main stream clip in a single-camera player. The player has a seek bar and speeds of 1×, 0.5×, and 0.25×. Each event opens its own window from 10 seconds before to 10 seconds after the event. Overlapping events share footage. Clip preparation waits for late notifications, so a clip may stay pending for about 40 seconds after the last event. Startup and network gaps are shown in partial clips.
- Cameras with an ONVIF event source or a detection stream maintain a rolling event buffer while Keq CCTV runs. Event clips use the archive limit and optional age-based retention. Open clips are kept until their player closes.

## Zoom, image processing, and AI detection

- Scroll over a camera's video to zoom around the pointer. While zoomed in, hold the left mouse button and drag to pan. Scroll out to fit and recenter the image. Right-click a tile and use **Image Processing** for a display preset or **Default** to restore the original view. PNG captures and recordings use the source image.
- In **Settings > Detection Model**, select **YOLO26n** or **RF-DETR** and choose the corresponding local ONNX file. The app discovers `yolo26n.onnx` and `rfdetr-nano.onnx` in `%LOCALAPPDATA%\KeqCctv\Models`. Export YOLO26n with `yolo export model=yolo26n.pt format=onnx nms=False`. For RF-DETR, use the official Nano detection export with FP32 inputs and outputs. [RF-DETR ONNX export](https://rfdetr.roboflow.com/latest/exports/onnx/)
- Turn on **AI Detection** in the top bar. The starting target is 3 FPS per camera, adjustable from 1 to 20 FPS. When the PC falls short, the app shows the achieved rate. AI stays active while you review recordings.
- Right-click a live tile and open **Detection Area and Tripwire**. Draw a box around the doorway and its approach to detect from a native Main stream crop. Draw a line across the threshold to log people and cars crossing in either direction. The arrow points in the Entered direction. Use **Reverse Entered and Exited** to swap the directions.
- Detection normally uses the Sub stream when no crop is set. A main-only camera can use its Main stream for a configured tripwire. The built-in recorder derives its Main and Sub URLs from the channel. Pair profiles with the same field of view to keep boxes aligned when switching streams.
- Turn on **Person Tracking** beside **AI Detection** to show each person's last five seconds of observed movement on the live tile. The trail fades, and a small arrow indicates recent walking direction. Choose **SORT**, **Deep SORT**, or **ByteTrack** in **Settings > Tracking Method**. ByteTrack is the default. Deep SORT uses a local Intel appearance model at `%LOCALAPPDATA%\KeqCctv\Models\deep-sort-reid.onnx`. The tripwire continues to generate crossing events independently. [Intel appearance model](https://docs.openvino.ai/2023.3/omz_models_model_person_reidentification_retail_0287.html)

## PC archive controls

- The default PC archive limit is 50 GiB. Keq CCTV pauses local recording when usage reaches the limit or the drive approaches its 2 GiB free-space reserve. Live monitoring continues. Usage is checked periodically, so the limit is approximate.
- Retention is disabled by default. The rule uses the recording end time for finalized Keq CCTV segments. The settings dialog previews eligible files and space before asking for confirmation. A configured 1.2.0 age remains visible and needs confirmation once before the new rule starts. Imported clips, NVR recordings and clips in use are protected by the rule.
- The archive displays complete index rows and committed imports. Partially written index rows and uncommitted imports stay out of the playback timeline. The original imported source file remains available.

## LAN acceptance test

1. With the NVR running and the PC on the camera network, open all six configured channels in the 3×3 layout. Run **Test recorder** and save the CSV. Repeat a Motion test and, where supported, a Person test on each channel. Check the camera name in **Events** and use **Jump to event**.
2. While viewing live, disconnect and reconnect only the PC's network connection. Time recovery from reconnection and check whether playback also recovers. The target is recovery within 15 seconds on the target PC, with the NVR already running.
3. For playback, use recordings with a common visible clock and compare at least 20 positions, including a gap and a date boundary. Log the visible time for each available channel and the absolute difference. The target from the plan is at most two seconds at 95 percent of the measured positions. Keep NVR and PC results separate.
4. During a two-hour soak on the camera network, run the PowerShell sampler from the release folder. Compare a single Main stream with six Sub streams and switch between Live and Playback. The sampler reports app and worker CPU and memory, FFmpeg child count, and total host adapter traffic.

```powershell
.\checks\Measure-KeqCctv.ps1 -DurationSeconds 7200 -Label six-camera-live -OutputPath .\six-camera-live.csv
```

Use a new output name for each run. Adapter traffic includes other programs on the PC. Hardware results depend on the LAN, the NVR and FFmpeg. Simulated checks do not supply those measurements.

## Upgrade and rollback

Extract the release into a new folder. Open the new executable on the same Windows account to load the existing camera and archive settings. Keep the previous release folder and back up the KeqCctv configuration and archive before testing retention. For rollback, close the new app and open the previous executable. Restore backed-up settings if you changed them during testing.

## Build and verification

A .NET 10 SDK is required to build the source. With PowerShell open in the source folder:

```powershell
dotnet build .\src\KeqCctv\KeqCctv.csproj -c Release
dotnet run --project .\checks\KeqCctv.Checks.csproj -c Release
dotnet .\src\KeqCctv\bin\Release\net10.0-windows\KeqCctv.dll --smoke-test
```

The application stores configuration, including credentials, under the current user's local app data using Windows DPAPI. FFmpeg receives the authenticated stream address as a local process argument while decoding. The archive contains ordinary media files and event timestamps, so select a folder with appropriate Windows access permissions.
