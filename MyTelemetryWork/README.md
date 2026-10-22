# My telemetry and camera work (restored)

These files were restored from the Git branch `task1/exhaustive-telemetry-views`
(commit "Assignment 3 Task 1: exhaustive telemetry and all taxonomy camera views").

This folder is outside `Assets/` on purpose, so Unity does not compile it next to the AI Director.
Open the files in VS Code to show them in the video.

- `Telemetry/NorthStarTelemetry.cs`: first telemetry script (Assignment 2), with steering events and left/right/player cameras
- `ControlRoom/ExhaustiveTelemetryRecorder.cs`: full telemetry recorder (CSV at 30 Hz + live UDP stream)
- `ControlRoom/SpectatorCameraRig.cs`: the spectator camera angles (13 taxonomy views + director cameras)
- `ControlRoom/ReflectiveStateSampler.cs`, `UnityEventTap.cs`, `TelemetryFormat.cs`: game-state and event capture
- `ControlRoom/ControlRoomBootstrap.cs`, `ControlRoomInput.cs`, `MultiviewDebugOverlay.cs`, `Editor/`: start-up, controls, multiview
- `ControlRoom_Task1.md`: full write-up of this work

Recorded sessions from this code are in `../ControlRoomSessions/`.
