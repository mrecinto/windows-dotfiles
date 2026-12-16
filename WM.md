# GlazeWM and Zebar

Run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\build-wm.ps1` in the Windows checkout before first use and after moving it or changing the templates or C# sources. Stop the helpers from that checkout before rebuilding locked executables. The build does not change desktop links or restart apps.

Edit `.config/glazewm/config.template.yaml` and `.config/zebar/zpack.template.json`. The build emits ignored local configs, paths.js and executables. Pass `-GlazeCli` with the full CLI path if glazewm.exe is outside PATH. Wallpaper generation uses the default WSL distro unless `ZEBAR_WSL_DISTRO` is set. It needs ImageMagick and Matugen.

## Trying a separate checkout

Exit GlazeWM and Zebar first so the old resident host releases its shortcuts. Point the existing Windows directory links at the matching folders below and restart both apps. To roll back, exit both apps and restore the two original link targets. Keep the original checkout intact.

| Link under the Windows home directory | Target under the chosen checkout |
| --- | --- |
| `.glzr\glazewm` | `.config\glazewm` |
| `.glzr\zebar\wallpaper-bar` | `.config\zebar` |

The layout still uses two monitor bindings, L and R. The special overlay follows L. Physical monitor IDs are unnecessary. The resident host handles Alt+Tab, Alt+digits, Alt+tilde, Alt+C and the special letters. Alt+0 opens slot 10. Alt+tilde toggles a grid of open numbered workspaces on the focused monitor. The left overview also shows populated special workspaces below the grid in W, A, S, D, I, O order. Selecting a letter uses its usual overlay shortcut and brings it to the left display. Click a preview or use arrows and Enter. The × in each header closes that workspace, asking for confirmation when it contains windows. Escape dismisses the overview. The overview uses the Zebar palette and a blurred crop of the Windows wallpaper, with a solid theme background if the wallpaper is unavailable. DWM thumbnails update as apps draw. While the grid is open, it checks for layout changes every 350 ms. Apps that stop drawing while hidden can still show their last frame. Run `tests\probe.ps1 -Live` to check a hidden test window through the overview. Shift and Control combinations remain in GlazeWM.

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

A left mouse press on a special tab or its toggle acts immediately. Dragging away after pressing does not cancel the action. Touch and keyboard activation use click, as do numbered tabs so you can still drag to reorder. Hovering while dragging switches once per target. While moving a window, press Alt+tilde to open the overview. A live preview follows your pointer. Hold as long as you like, then release over another workspace to move the window there and follow it. Drop on the open background between or around previews to create and enter a numbered workspace for that window on the same display. If all ten slots are occupied, the window stays put. This uses the Zebar watcher on that display. Crossing monitors before selecting a special tab focuses the clicked display first.


Use `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\tests\probe.ps1 -Backdrop` to time desktop snapshot preparation, offscreen painting and compositor synchronization. This optional test captures the primary display in memory, saves no images and does not switch workspaces. The timings exclude Zebar dispatch, GlazeWM switching and physical display latency.

## Workspace flicker

For populated numbered workspaces, the resident host briefly mirrors visible outgoing windows using Windows DWM thumbnails. It releases them after the incoming windows are visible and uncloaked. The visibility check gives up after 64 ms, then synchronizes with the compositor. Empty destinations, active mouse drags, fullscreen apps and existing special backdrops bypass the mirror. Leaving an overlay uses the existing backdrop until the destination is ready.

Run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\tests\probe.ps1 -Frame` to briefly display a small blue tile and verify that its preview remains visible while Windows cloaks the original. The test checks the tile's center pixel and does not switch workspaces.
