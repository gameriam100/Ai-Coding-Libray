# First-person Windows acceptance matrix

**Build under test:** VoxelForge 1.6.095  
**Platform:** Windows 10/11 x64, .NET 10, WPF, OpenGL 3.3  
**Status:** automated diagnostics and CI are tracked separately from physical input tests. Every row below is **Not run** until a person performs it on a Windows desktop and records the result.

## Capture the diagnostic evidence

Open first-person gameplay and use **Copy diagnostics** from the in-game diagnostics HUD after each scenario. The live HUD and copied report expose:

- Preferred button source and last accepted source.
- Raw Input registration result, Win32 registration error, valid packet/motion/button counts, last-packet age, last button-packet age, and last device handle.
- Native renderer started state, pointer-capture enabled state, actual native HWND capture ownership, and native held-button mask.
- Desired pointer-lock state, OS clip-applied state, last clip failure operation, Win32 error and failure revision.
- Logical held-button mask, last sampled physical mask, missing-release mask, accepted/duplicate transition counts, source-mirror matches/expiry/pending counts, and recovered releases.
- Last applied camera pose and input sequences and the camera pose sequence recorded for the last build action.

Masks are left=1, right=2, middle=4. A clip error is the **last recorded failure**, not necessarily a current failure; a successful retry does not erase the error history. A Raw Input packet count of zero means no valid mouse packet has reached the active first-person hook during the current process lifetime.

## Input-route configurations

| Route configuration | Setup and expected evidence | Status |
|---|---|---|
| Raw Input available | Enter gameplay with Raw Input registration successful. Move and click. Preferred source should be RawInput; packet and button-packet counts should advance; accepted source should show RawInput or NativeRenderer depending on which route won the race. | Not run |
| Raw Input button packets silent | Keep Raw Input motion arriving but suppress its button flags using a test driver/hook or instrumented Windows test build. Click and release. NativeRenderer must still accept the cycle; Raw motion count advances while Raw button-packet count does not. | Not run |
| Forced Raw Input registration failure | Run the Windows test build with registration failure injected at the Raw Input registration boundary. Confirm registration=false and preserve the returned Win32 error. NativeRenderer should become preferred while the native renderer is available. | Not run |
| Native renderer unavailable | Run with the native renderer unavailable and Raw Input registration forced to fail. WPF should become the final active fallback. | Not run |

The silent-packet and forced-registration cases require an instrumented Windows test environment; do not infer them merely from a normal Raw Input registration or from CI.

## Physical interaction cases

For each source configuration where applicable, perform these actions and inspect the copied report:

| Case | Procedure | Expected result | Status |
|---|---|---|---|
| Quick click | Single left break and right place click; repeat rapidly. | Exactly one accepted down/up cycle per physical click; no missing or duplicated edits. | Not run |
| Hold to repeat | Hold left to break and right to place while moving aim across several targets. | Continuous repeat remains active while held; one release ends the action; native HWND capture remains owned while first-person pointer lock stays active. | Not run |
| Rapid repeated clicks | Perform repeated down/up cycles with short pauses and then a pause longer than the 50 ms mirror lifetime. | Every new physical click is accepted; expired mirrors do not suppress a later click. | Not run |
| Click while turning | Move the mouse and click in the same motion. Compare the target and face to the visible aim. | The build action uses the ordered post-motion pose; the action sequence is recorded. | Not run |
| Click immediately after recenter | Re-enter gameplay or trigger recenter, then click while moving. | No stale absolute-position delta or previous-pose raycast. | Not run |
| Release outside viewport | Press inside, move outside the child HWND, release. | Release is accepted or physically recovered; logical and native button masks return to zero while native HWND capture remains owned until gameplay unlocks. | Not run |
| Open menu while held | Hold left or right and open the gameplay menu. | Active stroke finalizes, held state resets, OS clip is released, native capture clears. | Not run |
| Close menu while a key/button is held | Close the menu without first changing the physical state. | Movement waits for all movement keys to be released; pointer state starts a clean cycle. | Not run |
| Alt+Tab | Hold a movement key or pointer button, switch away, then return. | Movement stops on deactivation; pointer unlocks; held state does not persist; a fresh press works after release. | Not run |
| Minimize / restore | Minimize during gameplay and restore. | Clip and cursor lock are released while minimized and restored only when gameplay is active again. | Not run |
| Resize / move | Resize the window and move it across the desktop while locked. | Clip bounds follow the visible viewport; no cursor escape or stale rectangle. | Not run |
| DPI change | Move between monitors with different scaling or change Windows scaling, then re-enter gameplay. | Physical clip bounds update for the new DPI. | Not run |
| Multi-monitor transition | Move the window across monitor boundaries and repeat clicks near each edge. | Cursor confinement and input routing remain stable on both monitors. | Not run |
| Viewport hide / show | Hide the viewport or leave gameplay, then restore it. | Pointer unlocks while unavailable and relocks only when gameplay, window and viewport are active. | Not run |

## Movement and collision cases

Record these separately from the pointer-routing tests. Every case remains **Not run** until exercised in the Windows application.

| Case | Procedure | Expected result | Status |
|---|---|---|---|
| Yaw-relative controls | Face north, east, south, and west; press W and D separately. | WASD follows the camera yaw plane; Space ascends; either Shift descends; Ctrl sprints. There is no gravity, jumping, stepping, or crouching. | Not run |
| Diagonal speed | Hold W+D for a timed interval at 30, 60, 120, and 240 FPS caps. | Diagonal horizontal travel distance matches straight travel distance for the same duration; no diagonal speed boost. | Not run |
| Frame stall recovery | Move while dragging/resizing or while the scene is busy, then resume normal frame cadence. | A delayed frame cannot produce a displacement larger than the 50 ms simulation delta clamp; no catch-up burst. | Not run |
| Full-block wall slide | Move diagonally into a long regular-block wall, then move parallel to it. | The player stops at the contact face and keeps moving along the free axis without sticking or penetrating. | Not run |
| Microvoxel wall | Repeat against a thin 16³ microvoxel surface, including a chunk/page boundary. | No tunneling through thin occupied cells; parallel movement remains available. | Not run |
| Custom-shape face | Approach occupied and unoccupied faces of the same custom 3D block. | Only the baked occupied cells collide; empty faces remain traversable. | Not run |
| Solid corner | Move diagonally into a corner formed by two perpendicular walls, then back away along each axis. | Both blocked components stop at contact; backing away and moving along an open face works predictably. | Not run |
| World bounds | Fly into all six world bounds, with noclip both off and on. | The camera stays inside configured bounds; noclip changes collision only, not boundary enforcement. | Not run |
| Ceiling ascent | Fly upward into a regular-block ceiling, then descend away from it. | Space ascent stops at the collision face; releasing Space or holding either Shift descends without gravity or residual upward motion. | Not run |
| Focus/menu/exit key reset | Hold W, D, Space, Shift, or Ctrl while Alt+Tabbing, opening the menu, or exiting gameplay; return without releasing first. | Movement stays stopped until every movement key is released; a fresh press then works normally. | Not run |
| Camera pose continuity | Move and turn, open the menu or leave gameplay, then resume first-person mode. | Re-entry starts from the latest eye position, yaw, pitch, and pose/input sequence; it does not jump to an older queued camera pose. | Not run |

## Automated coverage

The standalone test project covers ordered mouse snapshots and same-packet move-before-button dispatch, cross-source complete click-cycle pairing, native fallback when Raw Input is silent/unavailable, mirror match and expiry counters, focus/menu reset, physical release recovery, native capture rules, and first-person hold-repeat gating. Player movement diagnostics also cover the 8 ms simulation cadence, normalized movement at 30–240 Hz, frame-delta clamping, all world bounds, signed full-block collision, microvoxel and custom-shape occupancy, wall sliding, solid corners, maximum-speed sweeps, movement-key re-arming, and stopped-revision camera-pose handoff. The Windows CI workflow additionally builds the WPF application and publishes the x64 single-file output.

Run the automated diagnostics from the repository root:

```powershell
dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release
```

## Recording a physical run

Record the Windows version/build, VoxelForge version, test configuration, monitor/DPI setup, result for every row, and attach the **Copy diagnostics** report. Mark a row **Pass** only after the described physical action was performed; a green CI workflow is not a substitute for a manual result.
