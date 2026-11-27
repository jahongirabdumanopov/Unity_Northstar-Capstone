# Export North Star to VR AI Director (macOS first pass)

North Star only, taken from the AutoDirector Export Kit (VR AI Director 0.3.1). First Hand and VGun are left out.
The kit is written for a Windows game PC. This version does what can be done **on the Mac now** and keeps the
Windows-only steps for later.

**Status:** nothing has been run yet.

| | |
|---|---|
| Library id | `northstar` |
| Title | North Star |
| Licence | MIT |
| Source | https://github.com/oculus-samples/Unity-NorthStar |
| Project on the Mac | `~/Desktop/Capstone/Unity-NorthStar` (Unity 6000.0.59f2, branch `ai-director-clean`) |
| Mac build folder | `~/VRAID/builds/NorthStar` |
| Windows build folder (later) | `C:\VRAID\builds\NorthStar` |

## Read first: the link file was written for a different director

The kit's `VRAIDirectorLink.cs` talks to the **AutoDirector** package (`com.capstone.autodirector`). It expects
`AutoDirectorController`, `CameraRig`, `ProgramOutput`, `SwitchController` and a `ShotKind` enum with
**Wide / Follow / Orbit / CloseUp**.

This project doesn't have that package. Its director is our own **`Assets/AIDirector`** (namespace
`AICameraDirector`, class `AIDirector`), with **five** shots in `ShotId`: Wide, OverShoulder, CloseUp, Cinematic, Pov.

So the link file can't be dropped in as the kit says. There are two ways forward:

1. **Port the link to `AIDirector`.** Keep the link's protocol, which is a named pipe, the env vars
   `VRAIDETECTOR_PIPE` / `VRAIDETECTOR_TOKEN` / `VRAIDETECTOR_ADAPTER`, `hello` → `hello_ack`, telemetry with
   `Ready` / `Shot` / `Warning`, and the commands `LockShot` and `Automatic`. Then map the app's shots to ours:

   | App (AutoDirector) | This project (`ShotId`) |
   |---|---|
   | Wide | Wide |
   | Follow | OverShoulder |
   | Orbit | Cinematic |
   | CloseUp | CloseUp |
   | — | Pov (the app has no button for it, so AI-only) |

   `LockShot` → `AIDirector.OperatorSelect(shot)`. `Automatic` → `AIDirector.ResumeAuto()`. `Shot` in telemetry →
   `AIDirector.Live`. Note that `OperatorSelect` also teaches the model, and auto control comes back after 15 s
   without operator input. A lock from the app may need learning turned off (`LearningEnabled = false`) and the
   15 s timeout suspended while the app holds the lock.
2. **Add the AutoDirector package** next to (or instead of) `Assets/AIDirector`, then use the link file unchanged.

Also check whether `vraid-gamebuilder package` finds "the link inside" by class name. If it does, a ported link
has to keep the name `VRAIDirectorLink`.

## What changes on the Mac

| Kit step | On Windows (kit) | On the Mac now |
|---|---|---|
| 1. Get the tools | Download GameBuilder zip, install VR AI Director 0.3.1 | Download the zip **only to take `AutoDirector-link/VRAIDirectorLink.cs` out**. `vraid-gamebuilder.exe` and the app are Windows programs |
| 2. Add the link | Copy into `<package>/Runtime/Integration/` | See "Read first". Put the ported link in `Assets/AIDirector/Runtime/Integration/VRAIDirectorLink.cs` (same `AICameraDirector` assembly) |
| 3. XR settings | Windows tab: OpenXR + Oculus Touch profile | The Standalone tab is shared by Windows and macOS. OpenXR is **already enabled** for Standalone in this project. Add the **Oculus Touch Controller Profile** (Standalone) if it's missing. Leave Android alone |
| 3. Build | Windows x86_64 | macOS (Apple silicon) build, to check that it compiles and launches. Quest Link / Air Link don't run on macOS, so **no headset VR on the Mac** |
| 4. Pipe test | PowerShell + Quest Link | Optional, and may not work: PowerShell 7 (`pwsh`) on macOS maps named pipes to Unix sockets, and Unity's Mono on macOS may not support the server side. Do the real test on Windows |
| 5. Package | `vraid-gamebuilder package` | **Windows only.** The packager refuses anything that isn't a 64-bit Windows player |
| 6. Publish | Public GitHub release, after your "yes" | **Windows only** (needs the package) |
| 7. Import & stream | VR AI Director app | **Windows only** |
| 8. Go live / Supported | You, after headset test | **Windows only** |

## Mac steps

### 1. Get the link file

Download `https://download.vr-ai-director.workers.dev/downloads/VR-AI-Director-GameBuilder-win-x64.zip` into an
empty folder such as `~/VRAID/tools` and unzip it. Keep only `AutoDirector-link/VRAIDirectorLink.cs` for now. The
`.exe` won't run on macOS.

### 2. Add the link to the project

Follow "Read first" above. Don't change any scene or any other AIDirector file, and don't touch
`NorthStarDirectorAdapter.cs`. Then open the project in Unity and check that the Console shows no compile errors.

Batch-mode compile check (no build):

```
/Applications/Unity/Hub/Editor/6000.0.59f2/Unity.app/Contents/MacOS/Unity -batchmode -quit \
  -projectPath ~/Desktop/Capstone/Unity-NorthStar -logFile ~/VRAID/builds/northstar-compile.log
```

Search the log for `error CS`.

### 3. XR settings and a macOS build

1. **Project Settings → XR Plug-in Management → Standalone tab (the monitor icon).** OpenXR should be ticked.
   Under **OpenXR → Interaction Profiles**, add **Oculus Touch Controller Profile**. This is the same tab the Windows
   build will use later, so doing it now carries over.
2. **File → Build Profiles → macOS**, Architecture **Apple silicon** (or Intel 64 + Apple silicon), scenes as already
   listed, into an empty folder `~/VRAID/builds/NorthStar`. From the command line:

   ```
   /Applications/Unity/Hub/Editor/6000.0.59f2/Unity.app/Contents/MacOS/Unity -batchmode -quit \
     -projectPath ~/Desktop/Capstone/Unity-NorthStar \
     -buildTarget OSXUniversal -buildOSXUniversalPlayer ~/VRAID/builds/NorthStar/NorthStar.app \
     -logFile ~/VRAID/builds/northstar-build.log
   ```

   North Star is a large URP project with Git LFS assets, so expect a long first build.
3. Open `NorthStar.app`. With no VR runtime it should start in flat mode. The AI Director's `GenericXRAdapter` /
   `NorthStarDirectorAdapter` should still bring up the program feed and HUD. If the **Meta XR Simulator** (the
   `com.meta.xr.simulator` package is in the manifest) is set up, you can test the player and cameras without a
   headset.

### 4. (Optional) pipe test on macOS

Only worth trying once the link is ported. Use `pwsh` with the kit's script, and replace `$exe` with
`~/VRAID/builds/NorthStar/NorthStar.app/Contents/MacOS/NorthStar`. If the pipe never connects, that's expected on
Mono/macOS. Do the real test on Windows.

## Windows later (from the kit, unchanged)

On the Windows PC, after pulling the repo:

1. **Build** Windows x86_64:
   `"<Unity editor>\Unity.exe" -batchmode -quit -projectPath "<project>" -buildTarget Win64 -buildWindows64Player "C:\VRAID\builds\NorthStar\NorthStar.exe" -logFile C:\VRAID\builds\northstar-build.log`
2. **Pipe test** with the headset on Link (PowerShell):

   ```
   $exe   = "C:\VRAID\builds\NorthStar\NorthStar.exe"
   $pipe  = "vraid-test-" + [guid]::NewGuid().ToString("N")
   $token = -join ((1..64) | ForEach-Object { '{0:x}' -f (Get-Random -Maximum 16) })
   $env:VRAIDETECTOR_PIPE = $pipe; $env:VRAIDETECTOR_TOKEN = $token; $env:VRAIDETECTOR_ADAPTER = "northstar"
   $game = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru
   $client = New-Object System.IO.Pipes.NamedPipeClientStream(".", $pipe, [System.IO.Pipes.PipeDirection]::InOut)
   $client.Connect(60000)
   $writer = New-Object System.IO.StreamWriter($client); $writer.AutoFlush = $true
   $reader = New-Object System.IO.StreamReader($client)
   $writer.WriteLine((@{ type = "hello"; token = $token } | ConvertTo-Json -Compress))
   $reader.ReadLine()                                   # expect {"type":"hello_ack","accepted":true}
   1..5 | ForEach-Object { $reader.ReadLine() }        # telemetry
   $writer.WriteLine('{"type":"command","kind":"LockShot","value":"Orbit"}')
   $deadline = (Get-Date).AddSeconds(10)
   do { $line = $reader.ReadLine() } until ($line -match '"Shot":"Orbit"' -or (Get-Date) -gt $deadline)
   $line                                                # expect "Shot":"Orbit" and "Warning":"Manual camera"
   $writer.WriteLine('{"type":"command","kind":"Automatic"}')
   $client.Dispose(); Stop-Process -Id $game.Id
   ```

   The game window should show the program camera, not the headset mirror.
3. **Package:**
   `C:\VRAID\tools\VR-AI-Director-GameBuilder-win-x64\vraid-gamebuilder.exe package "C:\VRAID\builds\NorthStar" --title "North Star" --id northstar --license MIT --source https://github.com/oculus-samples/Unity-NorthStar --out "C:\VRAID\packages\northstar"`
   This writes `northstar-win64.zip`, `build.json` and `manifest.json`.
4. **Publish** (only after you say yes, since it's a **public** release in `VR-AI-Director-hub/vr-ai-director-builds`).
   Check `gh auth status` first, and run `gh auth login` yourself if needed:
   `vraid-gamebuilder.exe publish "C:\VRAID\packages\northstar"`
5. **Import into the app** (you type the developer login): **Settings → Developer access → Import manifest** →
   `C:\VRAID\packages\northstar\manifest.json`. Then go to **Game library → North Star → Download and prepare →
   Install test build → Launch**. Studio should show the program camera, and **AI director** should lock Wide / Follow /
   Orbit / CloseUp, with **Return to automatic** handing control back.
6. **Go live and mark Supported**: only you, after testing with the headset. Publishing a newer build puts it back to
   Unverified.

### If packaging stops

| Message | Fix |
|---|---|
| That is a Quest (Android) build | Switch to Windows x86_64 and package that folder |
| Is not a 64-bit Windows program | Set Architecture to x86_64 and rebuild (a macOS `.app` also lands here) |
| No Unity Windows build found here | Point it at the folder with `NorthStar.exe` and `NorthStar_Data` |
| More than one game in this folder | Add `--exe NorthStar.exe`, or build into an empty folder |
| Does not contain the VR AI Director link | The link isn't compiled in. Check its folder and that the project compiles, then rebuild |
