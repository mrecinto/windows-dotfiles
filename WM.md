# GlazeWM and Zebar

Run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\build-wm.ps1` in the Windows checkout before first use and after moving it or changing the templates or C# sources. Stop the helpers from that checkout before rebuilding locked executables. The build does not change desktop links or restart apps.

Edit `.config/glazewm/config.template.yaml` and `.config/zebar/zpack.template.json`. The build emits ignored local configs, paths.js and executables. Pass `-GlazeCli` with the full CLI path if glazewm.exe is outside PATH. Wallpaper generation uses the default WSL distro unless `ZEBAR_WSL_DISTRO` is set. It needs ImageMagick and Matugen.

## Dock spacing after sleep

Each pinned Zebar watcher checks the physical monitor bounds and Windows work area once a second. If Explorer loses the top reservation, the watcher asks it to dock again. If the work area still starts at the screen edge, the watcher restores just the missing top inset for the session. GlazeWM adds its normal DPI-scaled outer gap. Alt+Esc auto-hide suspends the check until the bar is pinned again.

Run `tests\probe.ps1 -Dock` to compare the bar and work area on each display. Adding `-Live` temporarily clears the pinned top insets and verifies recovery after 3.2 seconds. This can briefly resize tiled windows.

## Trying a separate checkout

Exit GlazeWM and Zebar first so the old resident host releases its shortcuts. Point the existing Windows directory links at the matching folders below and restart both apps. To roll back, exit both apps and restore the two original link targets. Keep the original checkout intact.

| Link under the Windows home directory | Target under the chosen checkout |
| --- | --- |
| `.glzr\glazewm` | `.config\glazewm` |
| `.glzr\zebar\wallpaper-bar` | `.config\zebar` |

Win+backtick immediately shows previews for the focused GlazeWM workspace, including minimized windows, with the last-used window highlighted. Press backtick again to cycle or use the arrow keys. Release Win, press Enter, or click a card to switch. Escape cancels. The × closes only that window. Release Win+Shift+Tab to open native Windows Task View. When GlazeWM is paused, Win+Tab retains its native behavior.

The layout still uses two monitor bindings, L and R. The special overlay follows L. Physical monitor IDs are unnecessary. The resident host handles Alt+Tab, Alt+digits, Win+Tab, Alt+C and the special letters. Alt+0 opens slot 10. Alt+backtick opens the last populated special workspace across both monitors. From a special workspace it switches to the previous one, skipping numbered workspaces. Win+Tab toggles a grid of open numbered workspaces on the focused monitor. The left overview also shows populated special workspaces below the grid in W, A, S, D, Q, E order. Selecting a letter uses its usual overlay shortcut and brings it to the left display. Click a preview or use arrows and Enter. The × in each header closes that workspace, asking for confirmation when it contains windows. Escape dismisses the overview. The overview uses the Zebar palette and a blurred crop of the Windows wallpaper, with a solid theme background if the wallpaper is unavailable. DWM thumbnails update as apps draw. While the grid is open, it checks for layout changes every 350 ms. Apps that stop drawing while hidden can still show their last frame. Run `tests\probe.ps1 -Live` to check a hidden test window through the overview. Shift and Control combinations remain in GlazeWM.

## Zen previews

If a hidden Zen window freezes in the overview, the active browser profile can opt out of window occlusion tracking and background video suspension. These are optional local settings outside the dotfiles build. In the profile's `user.js`, use

```js
user_pref("widget.windows.window_occlusion_tracking.enabled", false);
user_pref("media.suspend-background-video.enabled", false);
```

Restart Zen to apply. This can increase GPU and battery use across the profile. A site can still pause its own animation or video. To undo, remove those two lines and reset both preferences in `about:config`, then restart Zen.

## Verification

- Run `node tests/bar.mjs` after building to exercise simulated widget events and generated permissions.
- With GlazeWM running, run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\tests\probe.ps1` to check shortcut mappings and monitor assignments and time read-only queries.
- For a live check, switch rapidly on each display, pause and resume, drag a tab across displays, and open and dismiss a special overlay over a game. Check that the fullscreen top edge only reveals the bar in Alt+Esc auto-hide mode.

## Mouse response

The mouse settings at the top of `.config/zebar/bar.js` control menu delays, drag-hover switching and the empty-desktop focus check in milliseconds. The widget passes the drag delay to its native watcher. Rebuild the pack and helpers together when updating from the older watcher protocol.

A left mouse press on a special tab or its toggle acts immediately. Dragging away after pressing does not cancel the action. Touch and keyboard activation use click, as do numbered tabs so you can still drag to reorder. Hovering while dragging switches once per target. While moving a window, press Win+Tab to open the overview. A live preview follows your pointer. Hold as long as you like, then release over another workspace to move the window there and follow it. Drop on the open background between or around previews to create and enter a numbered workspace for that window on the same display. If all ten slots are occupied, the window stays put. This uses the Zebar watcher on that display. Crossing monitors before selecting a special tab focuses the clicked display first.


Use `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\tests\probe.ps1 -Backdrop` to time desktop snapshot preparation, offscreen painting and compositor synchronization. This optional test captures the primary display in memory, saves no images and does not switch workspaces. The timings exclude Zebar dispatch, GlazeWM switching and physical display latency.

## Workspace flicker

Special workspaces keep DWM previews of the underlying managed windows beneath a translucent dimmer. Windows updates the previews without a capture loop. Apps that stop rendering while hidden can still appear frozen. The snapshot remains a fallback when no preview is available.

For populated numbered workspaces, the resident host briefly mirrors visible outgoing windows using Windows DWM thumbnails. It releases them after the incoming windows are visible and uncloaked. The visibility check gives up after 64 ms, then synchronizes with the compositor. Empty destinations, active mouse drags, fullscreen apps and existing special backdrops bypass the mirror. Leaving an overlay uses the existing backdrop until the destination is ready.

Run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\tests\probe.ps1 -Frame` to verify that a small tile continues updating while cloaked, including through the dimmed special workspace backdrop. The test checks the tile’s center pixel and does not switch workspaces.

## Playback badges

The lower-left speaker marks an app with a recent non-silent Windows playback session. It clears after roughly a second of silence. Device discovery includes virtual playback endpoints such as Voicemeeter. No microphone or audio samples are recorded.

When an audio helper has no titled windows, the watcher also checks windows belonging to processes with the same executable name. When windows share a process, the watcher compares playing media titles with window captions locally. Each distinct track title must match a single window within its process. The watcher remembers that window when you switch tabs while the same track continues. It forgets the match when the title disappears from playing media, becomes ambiguous, or the window closes. If no window can be identified, Zebar shows the indicator only when all candidates share one workspace. For audible processes with multiple titled windows, the helper also checks unmatched windows for accessible **Pause** and **Mute** buttons in the same panel. One helper scans for all monitors about every two seconds during playback. The other helpers read the shared result and can take over if the scanner exits. New control matches are published on the next meter tick. A failed accessibility read keeps its last match for one scan, while a confirmed pause clears the control match. The scan skips hidden helper windows and relies on GlazeWM’s configured cloak mode to keep inactive workspace windows discoverable. Only window handles are forwarded for these matches. This is a heuristic. Hidden tabs, localized controls, and custom players may be missed, and unrelated controls in a shared panel can give false positives. If neither signal distinguishes the windows, the shared audio meter alone cannot locate each source.

Run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\\tests\\probe.ps1 -Playback` during playback to check active processes and matched window counts.
