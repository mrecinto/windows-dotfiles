import * as zebar from 'https://esm.sh/zebar@3.3.1?bundle';

import { paths } from './paths.js';

// Milliseconds. The native watcher shares the drag threshold for interrupted moves.
const mouse = { menuOpen: 55, menuClose: 120, dragHover: 350, emptyFocus: 60 };
const get = id => document.getElementById(id);
const numbered = Array.from({ length: 10 }, (_, index) => String(index + 1));
const special = ['W', 'A', 'S', 'D', 'Q', 'E'];
const specialToggle = get('special');
const specialMenu = get('special-workspaces');
const providers = zebar.createProviderGroup({
  glazewm: { type: 'glazewm' },
  battery: { type: 'battery' },
  network: { type: 'network' },
  audio: { type: 'audio' },
  systray: { type: 'systray' },
});

const specialGroup = get('special-group');
let specialTimer;
let specialPinned = false;
let specialDisplayed = null;

// A displayed special workspace overrides the menu without changing the pin.
function showSpecial(preview = false, refresh = true) {
  window.clearTimeout(specialTimer);
  const show = Boolean(specialDisplayed) || specialPinned || preview;
  specialToggle.setAttribute('aria-expanded', String(show));
  specialMenu.inert = !show;
  const changed = specialMenu.hidden === show;
  specialMenu.hidden = !show;
  if (changed && refresh) scheduleRender();
}

function setSpecialDisplayed(displayed) {
  if (specialDisplayed === displayed) return;
  specialDisplayed = displayed;
  specialToggle.title = displayed ? `Exit workspace ${displayed}` : 'Special workspaces';
  specialToggle.setAttribute('aria-label', specialToggle.title);
  showSpecial(false, false);
}

specialGroup.addEventListener('pointerenter', event => {
  window.clearTimeout(specialTimer);
  if (event.pointerType !== 'mouse' || event.buttons || !specialMenu.hidden) return;
  specialTimer = window.setTimeout(() => showSpecial(true), mouse.menuOpen);
});
specialGroup.addEventListener('pointerleave', () => {
  window.clearTimeout(specialTimer);
  if (!specialDisplayed && !specialPinned && !specialMenu.hidden)
    specialTimer = window.setTimeout(() => showSpecial(false), mouse.menuClose);
});
// A special tab cannot be reordered. Begin switching during the press and
// consume only the matching mouse click. Touch and keyboard still use click.
function onSpecialPress(button, action) {
  let pressed = false;
  button.addEventListener('pointerdown', event => {
    if (event.button !== 0 || !event.isPrimary) return;
    pressed = event.pointerType === 'mouse';
    if (pressed) return action();
  });
  button.addEventListener('pointercancel', () => { pressed = false; });
  button.addEventListener('click', event => {
    const skip = pressed && event?.detail > 0;
    pressed = false;
    if (!skip) return action();
  });
}

onSpecialPress(specialToggle, () => {
  if (specialDisplayed) return activateWorkspace(specialDisplayed);
  specialPinned = !specialPinned;
  showSpecial();
});

// Match the bound workspace prefix used by the resident host.
function side() {
  const wm = providers.outputMap.glazewm;
  const monitor = wm?.currentMonitor;
  const local = wm?.allWorkspaces.find(w => w.parentId === monitor?.id && /^[LR](?:[1-9]|10)$/.test(w.name));
  return local?.name[0] ?? (monitor?.x > 0 ? 'R' : 'L');
}

function workspaceName(label, prefix = side()) {
  return numbered.includes(label) ? prefix + label : label;
}

const cyclePath = paths.cycle.replaceAll('\\', '/');
const cycleCommand = /\s/.test(cyclePath) ? `shell-exec "${cyclePath}"` : `shell-exec ${cyclePath}`;
const plus = get('new-workspace');

let desktopWatcher;
let activation = 0;
function launchWorkspaceHelper(action, value) {
  if (action === 'number')
    return providers.outputMap.glazewm?.runCommand(`focus --workspace ${value}`);
  const option = action === 'new' ? '--new-workspace' : '--special';
  return providers.outputMap.glazewm?.runCommand(`${cycleCommand} ${option} ${value}`);
}

async function sendWorkspaceRequest(action, value) {
  if (desktopWatcher) {
    try {
      await desktopWatcher.write(`${action} ${value}\n`);
      return;
    } catch (error) {
      console.warn('Workspace watcher:', error);
    }
  }
  return launchWorkspaceHelper(action, value);
}

plus.addEventListener('click', () => {
  activation++;
  return sendWorkspaceRequest('new', side());
});

document.addEventListener('keydown', event => {
  if (!specialDisplayed && event.key === 'Escape' && (!specialMenu.hidden || specialGroup.matches(':hover'))) {
    specialPinned = false;
    showSpecial(false);
    specialToggle.focus();
  }
});
document.addEventListener('click', event => {
  if (!specialGroup.contains(event.target)) showSpecial(false);
});

async function activateWorkspace(name) {
  const request = ++activation;
  const wm = providers.outputMap.glazewm;
  if (!wm) return;
  if (!special.includes(name)) {
    const key = workspaceName(name);
    const destination = wm.allWorkspaces.find(w => w.name === key);
    // No transition is needed when focusing a visible tab or creating a slot.
    if (!destination || destination.isDisplayed || specialDisplayed)
      return wm.runCommand(`focus --workspace ${key}`);
    return sendWorkspaceRequest('number', key);
  }

  const monitor = wm.currentMonitor;
  if (monitor && monitor.id !== wm.focusedMonitor?.id) {
    // A click can beat hover focus when crossing monitors. Target the bar clicked.
    const displayed = wm.allWorkspaces.find(w => w.parentId === monitor.id && w.isDisplayed);
    if (displayed) await wm.runCommand(`focus --workspace ${displayed.name}`);
    if (request !== activation) return;
  }
  return sendWorkspaceRequest('special', name);
}

function makeButton(name, parent, label = name) {
  const button = document.createElement('button');
  button.hidden = numbered.includes(name);
  button.dataset.workspaceLabel = name;
  button.textContent = label;
  button.setAttribute('aria-label', `Workspace ${name}`);
  const select = () => activateWorkspace(name);
  if (special.includes(name)) onSpecialPress(button, select);
  else button.addEventListener('click', select);
  parent.append(button);
  return button;
}

const buttons = new Map([
  ...numbered.map(name => [name, makeButton(name, get('workspaces'))]),
  ...special.map(name => [name, makeButton(name, specialMenu)]),
]);

// Bind the middle press to a workspace ID, since numbers can change on release.
function enableMiddleClose(button) {
  let pressedId;
  button.addEventListener('mousedown', event => {
    if (event.button !== 1) return;
    event.preventDefault();
    pressedId = button.dataset.workspaceId;
  });
  button.addEventListener('auxclick', event => {
    if (event.button !== 1) return;
    event.preventDefault();
    const id = pressedId;
    pressedId = undefined;
    if (!id || id !== button.dataset.workspaceId) return;
    providers.outputMap.glazewm?.runCommand(
      `${cycleCommand} --close-workspace ${id}`,
    );
  });
}
for (const button of buttons.values()) enableMiddleClose(button);
enableMiddleClose(specialToggle);

// Capture on the original button so ordinary clicks retain their usual target.
const strip = get('workspaces');
let reorder;
let savingOrder = false;
let suppressClick = false;

strip.addEventListener('click', event => {
  if (suppressClick && event.detail) event.stopImmediatePropagation();
}, true);

strip.addEventListener('pointerdown', event => {
  if (event.button !== 0 || !event.isPrimary || reorder) return;
  suppressClick = false;
  if (savingOrder) return;
  const id = event.target.dataset.workspaceId;
  if (!id) return;
  event.target.setPointerCapture(event.pointerId);
  reorder = { pointer: event.pointerId, id, button: event.target, start: event.clientX };
});

function previewOrder(event) {
  const drag = reorder;
  if (!drag || event.pointerId !== drag.pointer) return;
  const dx = event.clientX - drag.start;
  if (!drag.active) {
    if (Math.abs(dx) < 5) return;
    // A normal click never measures the strip or mutates drag styles.
    const names = numbered.filter(name => !buttons.get(name).hidden);
    const tabs = names.map(name => buttons.get(name));
    const from = tabs.indexOf(drag.button);
    if (from < 0 || drag.button.dataset.workspaceId !== drag.id) {
      suppressClick = true;
      void finishOrder(false);
      return;
    }
    drag.active = suppressClick = true;
    drag.names = names;
    drag.tabs = tabs;
    drag.from = from;
    drag.slots = tabs.map(tab => tab.getBoundingClientRect());
    strip.classList.add('reordering');
  }
  const { from, slots, tabs } = drag;
  const first = slots[0], last = slots[slots.length - 1];
  const inside = event.clientX >= first.left && event.clientX <= last.right &&
    event.clientY >= 0 && event.clientY < window.innerHeight;
  const x = event.clientX;
  let to = from;
  if (inside) {
    while (to < slots.length - 1 && x >= slots[to + 1].left) to++;
    while (to > 0 && x <= slots[to - 1].right) to--;
  }
  drag.to = to;
  const gap = slots.length > 1 ? slots[1].left - slots[0].right : 0;
  tabs.forEach((tab, index) => {
    tab.classList.toggle('dragging', index === from);
    let slot = index;
    if (index > from && index <= to) slot--;
    if (index < from && index >= to) slot++;
    const offset = index === from
      ? Math.max(first.left - slots[from].left, Math.min(dx, last.right - slots[from].right))
      : (slot - index) * (slots[from].width + gap);
    tab.style.transform = 'translateX(' + offset + 'px)';
  });
}

async function finishOrder(commit, transfer = false) {
  if (!reorder) return;
  const { from, to, pointer, id, names, tabs, button, active } = reorder;
  reorder = null;
  if (button.hasPointerCapture(pointer)) button.releasePointerCapture(pointer);
  if (!active) return;
  strip.classList.remove('reordering');
  for (const tab of tabs) {
    tab.classList.remove('dragging');
    tab.style.removeProperty('transform');
  }
  if (!commit || (!transfer && from === to)) return;
  savingOrder = true;
  try {
    const result = await zebar.shellExec(
      paths.cycle,
      transfer ? ['--transfer', id] : ['--reorder', names[from], names[to], id],
    );
    if (result.code) throw new Error(result.stderr || 'Workspace reorder failed');
  } catch (error) {
    console.warn('Workspace reorder:', error);
  } finally {
    savingOrder = false;
  }
}

strip.addEventListener('pointermove', previewOrder);
strip.addEventListener('pointerup', event => {
  if (event.pointerId !== reorder?.pointer) return;
  previewOrder(event);
  if (!reorder) return;
  // Pointer capture continues on the other display. The helper checks the
  // physical cursor against the destination bar before moving the workspace.
  const outside = event.clientX < 0 || event.clientX >= window.innerWidth ||
    event.clientY < 0 || event.clientY >= window.innerHeight;
  void finishOrder(true, reorder.active && outside);
});
for (const type of ['pointercancel', 'lostpointercapture']) {
  strip.addEventListener(type, event => {
    if (event.pointerId === reorder?.pointer) void finishOrder(false);
  });
}
document.addEventListener('keydown', event => {
  if (event.key === 'Escape') void finishOrder(false);
});

function findWindow(container, handle) {
  if (container.type === 'window') return Number(container.handle) === handle ? container : null;
  for (const child of container.children ?? []) {
    const match = findWindow(child, handle);
    if (match) return match;
  }
}

const pendingAttention = new Set();

function requestAttention(handle) {
  const state = providers.outputMap.glazewm;
  for (const workspace of state?.allWorkspaces ?? []) {
    const app = findWindow(workspace, handle);
    if (!app) continue;
    pendingAttention.add(app.id);
    scheduleRender();
    return;
  }
}

// A flash is a request for attention, not a message count. Only show
// numbers reported by the app, never a running total of repeated flashes.
function reportedBadge(text) {
  if (!text) return '';
  const count = text.match(/^(?:\(|\[)([1-9]\d*\+?)[\])]\s/) ??
    text.match(/\b([1-9]\d*\+?)\s+(?:unread|mentions?|notifications?|new messages?)\b/i) ??
    text.match(/\b(?:unread(?: messages?)?|mentions?|notifications?)\s*:\s*([1-9]\d*\+?)/i) ??
    text.match(/^(?:Slack|Discord(?: PTB| Canary)?)\s+\(([1-9]\d*\+?)\)$/i);
  if (count) return parseInt(count[1], 10) > 99 ? '99+' : count[1];
  return /^(?:[•●]\s|\(•\)|\*\s)|\bunread (?:messages?|mentions?)\b/i.test(text) &&
    !/\b(?:no|0) unread\b/i.test(text) ? '•' : '';
}

function trayBadges(icons) {
  const badges = new Map();
  for (const { tooltip } of icons ?? []) {
    const label = tooltip?.match(/\b(Slack|Discord(?: PTB| Canary)?)\b/i)?.[1];
    const badge = reportedBadge(tooltip);
    if (label && badge) badges.set(label.toLowerCase().replaceAll(' ', ''), badge);
  }
  return badges;
}

function workspaceBadges(windows, focusedId, tray, liveIds) {
  const badges = new Map();
  for (const app of windows) {
    if (!app.processName) continue;
    liveIds.add(app.id);
    const focused = app.hasFocus || app.id === focusedId;
    if (focused) pendingAttention.delete(app.id);
    const process = app.processName.toLowerCase().replace(/\.exe$/, '');
    const chat = /^(?:slack|discord(?:ptb|canary)?)$/.test(process);
    let badge = chat ? reportedBadge(app.title) || tray.get(process) : '';
    if (!badge && pendingAttention.has(app.id)) badge = '•';
    if (badge && (badge !== '•' || !badges.has(app.processName)))
      badges.set(app.processName, badge);
  }
  return badges;
}

function workspaceApps(container) {
  if (container.type === 'window') return [container];
  return (container.children ?? []).flatMap(workspaceApps);
}

let playback = [];

function setPlayback(line) {
  playback = [];
  for (const entry of line.trim().split(' ').slice(1)) {
    const [, encoded, handles, media = ''] = entry.split(':');
    if (!encoded || handles == null) continue;
    playback.push({
      name: decodeURIComponent(encoded).toLowerCase(),
      handles: new Set(handles.split(',').filter(Boolean)),
      media: new Set(media.split(',').filter(Boolean)),
    });
  }
  scheduleRender();
}

function playingWindows(wm) {
  const playing = new Set();
  if (!playback.length) return playing;
  const workspaceOf = new Map();
  for (const workspace of wm.allWorkspaces) {
    for (const window of workspaceApps(workspace)) workspaceOf.set(window, workspace);
  }
  const windows = [...workspaceOf.keys()];
  for (const session of playback) {
    let matches = windows.filter(w => session.handles.has(String(w.handle)));
    if (!matches.length) {
      matches = windows.filter(w => w.processName?.toLowerCase().replace(/\.exe$/, '') === session.name);
    }
    // A shared process can play in multiple windows. Without title matches
    // the meter cannot distinguish them, so focus should not pick a winner.
    const identified = matches.filter(w => session.media.has(String(w.handle)));
    if (!identified.length && new Set(matches.map(w => workspaceOf.get(w))).size > 1) continue;
    for (const window of identified.length ? identified : matches) playing.add(window.id);
  }
  return playing;
}

const iconCache = new Map();

// Fetch all uncached window icons in one short-lived call. The watcher
// remains dedicated to drag, notification and auto-hide events.
async function loadIcons(handles) {
  const missing = [...handles].filter(handle => handle && !iconCache.has(handle));
  if (!missing.length) return;
  for (const handle of missing) iconCache.set(handle, null);
  try {
    const { stdout, stderr } = await zebar.shellExec(
      paths.hide,
      ['--icons', ...missing.map(String)],
    );
    if (stderr) console.warn('Workspace icons:', stderr);
    for (const line of stdout.split(/\r?\n/)) {
      const [handle, png] = line.trim().split(' ');
      if (png && iconCache.has(handle)) iconCache.set(handle, png);
    }
    scheduleRender();
  } catch (error) {
    console.warn('Workspace icons:', error);
  }
}

function updateIcons(button, apps, liveHandles, badges, playing) {
  // Keep sounding apps and alerts visible when the strip runs out of room.
  const priority = app => Number(playing.has(app)) * 2 + Number(badges.has(app));
  const shown = [...apps].sort(([a], [b]) => priority(b) - priority(a));
  for (const [, handle] of shown) liveHandles.add(handle);

  // Provider updates include audio and network changes. Keep existing images
  // mounted unless the app list or a pending icon actually changed.
  const key = JSON.stringify([apps.size, ...shown.map(([app, handle]) =>
    [app, handle, Boolean(iconCache.get(handle)), badges.get(app), playing.has(app)])]);
  if (button.dataset.icons === key) return;
  button.dataset.icons = key;
  button.querySelector('.app-icons')?.remove();
  if (!shown.length) return;
  const group = document.createElement('span');
  group.className = 'app-icons';
  group.setAttribute('aria-hidden', 'true');
  for (const [app, handle] of shown) {
    const png = iconCache.get(handle);
    const item = document.createElement(png ? 'img' : 'span');
    if (png) {
      item.src = 'data:image/png;base64,' + png;
      item.alt = '';
      item.draggable = false;
    } else {
      item.textContent = app[0].toUpperCase();
    }
    const wrapper = document.createElement('span');
    wrapper.className = 'app-icon';
    if (playing.has(app)) wrapper.dataset.playing = 'true';
    const badge = badges.get(app);
    if (badge) wrapper.dataset.badge = badge;
    wrapper.append(item);
    group.append(wrapper);
  }
  const overflow = document.createElement('small');
  overflow.hidden = true;
  group.append(overflow);
  button.append(group);
}

// Let the title shrink first. Only collapse icons when the two sides
// together would exceed the bar width, starting with the busiest tabs.
const barRoot = document.querySelector('.bar');
const leftPanel = barRoot.querySelector('.left');
const rightPanel = barRoot.querySelector('.right');
function fitIcons() {
  const groups = [...leftPanel.querySelectorAll('button:not([hidden]) .app-icons')]
    .filter(group => !group.closest('nav[hidden]'));
  if (!groups.length) return;
  for (const group of groups) {
    group.hidden = false;
    for (const item of group.children) item.hidden = item === group.lastElementChild;
  }
  if (barRoot.scrollWidth <= barRoot.clientWidth) return;
  const counts = groups.map(group => group.childElementCount - 1);
  for (let limit = Math.max(...counts) - 1; limit >= 0; limit--) {
    groups.forEach((group, index) => {
      if (counts[index] <= limit) return;
      if (!limit) {
        group.hidden = true;
        return;
      }
      group.children[limit].hidden = true;
      group.lastElementChild.textContent = '+' + (counts[index] - limit);
      group.lastElementChild.hidden = false;
    });
    if (barRoot.scrollWidth <= barRoot.clientWidth) break;
  }
}

const iconLayout = new MutationObserver(records => {
  if (records.some(record => record.target.matches('button, nav'))) fitIcons();
});
iconLayout.observe(leftPanel, { subtree: true, childList: true, attributeFilter: ['hidden'] });
const barResize = new ResizeObserver(fitIcons);
barResize.observe(barRoot);
barResize.observe(rightPanel);

function status(id, label, text, warn = false) {
  const element = get(id);
  if (element.title === label && element.textContent === text && element.hidden === !text &&
      element.classList.contains(id === 'network' ? 'offline' : 'low') === warn) return;
  element.hidden = !text;
  element.textContent = text;
  element.title = label;
  element.setAttribute('aria-label', label);
  element.classList.toggle(id === 'network' ? 'offline' : 'low', warn);
}

function render() {
  const { glazewm, battery, network, audio } = providers.outputMap;
  if (glazewm) {
    const tray = trayBadges(providers.outputMap.systray?.icons);
    const liveIds = new Set();
    const specialAlerts = new Map();
    const specialPlaying = new Set();
    const audible = playingWindows(glazewm);
    const specialBadges = new Map();
    const workspaces = new Map(glazewm.allWorkspaces.map(workspace => [workspace.name, workspace]));
    const liveHandles = new Set();
    const activeSpecial = special.find(name => {
      const workspace = workspaces.get(name);
      return workspace?.isDisplayed && workspace.parentId === glazewm.currentMonitor?.id;
    });
    setSpecialDisplayed(activeSpecial ?? null);
    const prefix = side();
    for (const [name, button] of buttons) {
      const key = workspaceName(name, prefix);
      const workspace = workspaces.get(key);
      if (button.dataset.workspaceId !== (workspace?.id ?? '')) button.dataset.workspaceId = workspace?.id ?? '';
      const windows = workspace ? workspaceApps(workspace) : [];
      const apps = new Map();
      const playing = new Set();
      for (const app of windows) {
        if (app.processName && audible.has(app.id)) playing.add(app.processName);
        if (app.processName && !apps.has(app.processName)) apps.set(app.processName, String(app.handle ?? ''));
      }
      const hidden = numbered.includes(name) && !windows.length &&
        !workspace?.isDisplayed && !workspace?.hasFocus && glazewm.focusedWorkspace?.name !== key;
      // Cancel pending presses too if the original tab changed identity.
      if (reorder && ((reorder.active && button.hidden !== hidden) ||
          (button === reorder.button && (hidden || workspace?.id !== reorder.id)))) {
        suppressClick = true;
        void finishOrder(false);
      }
      if (button.hidden !== hidden) button.hidden = hidden;
      const badges = workspaceBadges(windows, glazewm.focusedContainer?.id, tray, liveIds);
      button.classList.toggle('attention', badges.size > 0);
      button.classList.toggle('focused', Boolean(workspace?.hasFocus));
      button.classList.toggle('displayed', Boolean(workspace?.isDisplayed));
      button.classList.toggle('occupied', windows.length > 0);
      const pressed = String(Boolean(workspace?.hasFocus));
      if (button.getAttribute('aria-pressed') !== pressed) button.setAttribute('aria-pressed', pressed);
      const tooltip = [...apps.keys()].map(app => {
        const badge = badges.get(app);
        const label = playing.has(app) ? app + ' (playing audio)' : app;
        return badge ? label + (badge === '•' ? ' (needs attention)' : ' (' + badge + ')') : label;
      }).join(', ') || 'Empty';
      if (button.title !== tooltip) button.title = tooltip;
      // Keep special icons cached between menu openings.
      if (!hidden) updateIcons(button, apps, liveHandles, badges, playing);
      if (specialMenu.hidden && special.includes(name)) {
        for (const app of playing) {
          specialAlerts.set(app, apps.get(app));
          specialPlaying.add(app);
        }
        for (const [app, badge] of badges) {
          specialAlerts.set(app, apps.get(app));
          specialBadges.set(app, badge);
        }
      }
    }
    specialToggle.dataset.workspaceId = workspaces.get(activeSpecial)?.id ?? '';
    for (const id of pendingAttention) if (!liveIds.has(id)) pendingAttention.delete(id);
    // Expanded tabs display their own notifications.
    specialToggle.classList.toggle('attention', specialBadges.size > 0);
    updateIcons(specialToggle, specialAlerts, liveHandles, specialBadges, specialPlaying);

    for (const handle of iconCache.keys()) {
      if (!liveHandles.has(handle)) iconCache.delete(handle);
    }
    void loadIcons(liveHandles);
    const window = glazewm.currentMonitor?.id === glazewm.focusedMonitor?.id
      ? glazewm.focusedContainer : null;
    const title = window?.type === 'window' ? [window.title, window.processName].filter(Boolean).join(' — ') : '';
    const focused = get('focused-window');
    if (focused.textContent !== title) focused.textContent = focused.title = title;
  }
  if (battery) {
    const charge = Math.round(battery.chargePercent);
    status('battery', `Battery ${charge}%${battery.isCharging ? ', charging' : ''}`,
      `${battery.isCharging ? '⚡' : '▰'} ${charge}%`, charge <= 15 && !battery.isCharging);
  }
  if (network) {
    const connected = Boolean(network.defaultInterface);
    status('network', network.defaultGateway?.ssid ?? (connected ? 'Connected' : 'Offline'),
      connected ? '◉' : '○', !connected);
  }
  if (audio?.defaultPlaybackDevice) {
    const { volume, isMuted } = audio.defaultPlaybackDevice;
    if (Number.isFinite(volume)) {
      const percent = Math.round(volume);
      status('volume', isMuted ? 'Muted' : `Volume ${percent}%`,
        isMuted ? '♪ mute' : `♪ ${percent}%`);
    }
  }
}

const dateFormat = new Intl.DateTimeFormat('en-US', { weekday: 'short', month: 'short', day: '2-digit' });
const timeFormat = new Intl.DateTimeFormat('en-US', { hour: '2-digit', minute: '2-digit', hour12: true });
function updateClock() {
  const now = new Date();
  const clock = get('clock');
  window.setTimeout(updateClock, 60000 - now.getTime() % 60000);
  clock.dateTime = now.toISOString();
  clock.textContent = `${dateFormat.format(now).replace(',', '')}  ${timeFormat.format(now)}`;
}

const paletteKeys = ['background', 'on_background', 'primary', 'on_primary', 'surface_variant', 'surface_tint', 'error'];
const themeToggle = get('theme-toggle');
let themeRequestPending = false;

function displayTheme(mode) {
  const dark = mode === 'dark';
  const label = dark ? 'Switch Windows to light mode' : 'Switch Windows to dark mode';
  themeToggle.textContent = dark ? '☀' : '☾';
  themeToggle.title = label;
  themeToggle.setAttribute('aria-label', label);
  themeToggle.disabled = false;
}

async function updateTheme(toggle = false) {
  if (themeRequestPending) return;
  themeRequestPending = true;
  if (toggle) themeToggle.disabled = true;
  try {
    const args = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned', '-File', paths.theme];
    if (toggle) args.push('-Toggle');
    const { stdout, stderr } = await zebar.shellExec('powershell.exe', args);
    const mode = stdout.trim();
    if (mode !== 'light' && mode !== 'dark') throw new Error(stderr.trim() || 'Unknown Windows theme');
    displayTheme(mode);
  } catch (error) {
    themeToggle.title = 'Could not read or change the Windows theme';
    if (toggle) themeToggle.disabled = false;
    console.warn('Windows theme:', error);
  } finally {
    themeRequestPending = false;
  }
}

themeToggle.addEventListener('click', () => void updateTheme(true));

let latestPalette = '';
let paletteTimer;
let loadingPalette = false;
let paletteChanged = false;

async function updatePalette() {
  window.clearTimeout(paletteTimer);
  if (loadingPalette) {
    paletteChanged = true;
    return;
  }
  loadingPalette = true;
  paletteChanged = false;
  try {
    const { stdout, stderr } = await zebar.shellExec('powershell.exe', [
      '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned', '-File', paths.wallpaper,
    ]);
    const text = stdout.trim();
    if (!text) throw new Error(stderr.trim() || 'Wallpaper helper returned no colors');
    if (text === latestPalette) return;
    const colors = JSON.parse(text);
    if (!paletteKeys.every(key => /^#[0-9a-f]{6}$/i.test(colors[key]))) {
      throw new Error('Wallpaper palette was incomplete');
    }
    for (const key of paletteKeys) {
      document.documentElement.style.setProperty('--' + key.replaceAll('_', '-'), colors[key]);
    }
    latestPalette = text;
  } catch (error) {
    latestPalette = '';
    console.warn('Wallpaper palette:', error);
  } finally {
    loadingPalette = false;
    paletteTimer = window.setTimeout(updatePalette, paletteChanged ? 0 : latestPalette ? 300000 : 15000);
  }
}

async function followVirtualDesktop() {
  const watcher = await zebar.shellSpawn(
    paths.desktop,
  );
  desktopWatcher = watcher;
  watcher.onExit(() => { desktopWatcher = null; });
  watcher.onStdout(line => {
    const [event, action, value] = line.trim().split(' ');
    if (event === 'fallback' && ((action === 'special' && special.includes(value)) ||
        (action === 'new' && ['L', 'R'].includes(value)) ||
        (action === 'number' && /^[LR](?:[1-9]|10)$/.test(value)))) {
      void launchWorkspaceHelper(action, value);
    }
  });
  let previousWorkspace = providers.outputMap.glazewm?.focusedWorkspace?.id;
  let pendingFocus;
  function hasOpenWindow(container) {
    if (container.type === 'window') return container.state?.type !== 'minimized';
    return (container.children ?? []).some(hasOpenWindow);
  }

  providers.onOutput(() => {
    const state = providers.outputMap.glazewm;
    const workspace = state?.focusedWorkspace;
    if (!workspace || workspace.id === previousWorkspace) return;

    const hadWorkspace = Boolean(previousWorkspace);
    previousWorkspace = workspace.id;
    window.clearTimeout(pendingFocus);
    if (!hadWorkspace || state.currentMonitor?.id !== state.focusedMonitor?.id || hasOpenWindow(workspace)) return;

    // Wait for GlazeWM to finish showing the destination workspace's windows.
    pendingFocus = window.setTimeout(() => {
      const latest = providers.outputMap.glazewm;
      const monitor = latest?.focusedMonitor;
      const target = latest?.focusedWorkspace;
      if (!monitor || latest.currentMonitor?.id !== monitor.id || target?.id !== workspace.id || hasOpenWindow(target)) return;
      const x = Math.round(monitor.x + monitor.width / 2);
      const y = Math.round(monitor.y + monitor.height / 2);
      Promise.resolve(watcher.write(`focus ${x} ${y}\n`))
        .catch(error => console.warn('Fullscreen focus:', error));
    }, mouse.emptyFocus);
  });

  window.addEventListener('pagehide', () => {
    window.clearTimeout(pendingFocus);
    void watcher.kill().catch(() => {});
  }, { once: true });
}

async function watchAutoHide() {
  const widget = zebar.currentWidget();
  if (widget.isPreview) return;
  const { x, y } = await widget.tauriWindow.outerPosition();
  const watcher = await zebar.shellSpawn(
    paths.hide,
    ['--watch', String(x + 1), String(y + 1), String(mouse.dragHover)],
  );
  const bar = document.querySelector('.bar');
  function setState(state) {
    const concealed = state === 'conceal';
    if (concealed) showSpecial(false);
    bar.classList.toggle('auto-hide', state !== 'pin');
    bar.classList.toggle('concealed', concealed);
    bar.inert = concealed;
  }
  let highlight;
  function mark(button) {
    if (highlight === button) return;
    highlight?.classList.remove('drop-target');
    highlight = button;
    highlight?.classList.add('drop-target');
  }

  let dragPreview = false;
  let dragHandle;
  let following;
  let hoverName;
  let hoverSince;
  // The native drag listener reports while stationary. Switching on a live
  // sample avoids a delayed focus change after release or cancellation.
  function hoverWorkspace(name, moving) {
    if (name !== hoverName) {
      hoverName = name;
      hoverSince = performance.now();
    } else if (name && performance.now() - hoverSince >= mouse.dragHover) {
      hoverSince = Infinity;
      // Carry a whole window with us. OLE content stays in the source app.
      if (moving) void moveWindow(moving, name, 'hover');
      else void activateWorkspace(name).catch(error => console.warn('Workspace hover:', error));
    }
  }

  function resetDrop() {
    hoverWorkspace(undefined);
    if (dragPreview) showSpecial(false);
    dragPreview = false;
    dragHandle = undefined;
    mark(null);
  }

  const windowCommand = (id, ...args) => zebar.shellExec(
      paths.cli,
      ['command', '--id', id, ...args]);

  // GlazeWM can restore the floating placement at the end of a drag.
  // Use the native release signal even if the cursor has left the bar.
  const pendingTiles = new Map();
  async function restoreTiling(handle) {
    const pending = pendingTiles.get(handle);
    if (!pending) return;
    window.clearTimeout(pending.timer);
    pendingTiles.delete(handle);
    await new Promise(resolve => window.setTimeout(resolve, 150));
    const spaces = providers.outputMap.glazewm?.allWorkspaces ?? [];
    const space = spaces.find(w => findWindow(w, handle)?.id === pending.id);
    if (!space || !/^[LR](?:[1-9]|10)$/.test(space.name)) return;
    const result = await windowCommand(pending.id, 'set-tiling');
    if (result.code) throw new Error(result.stderr || 'Restore tiling failed');
  }

  async function moveWindow(dragged, name, mode = 'drop') {
    // Overview drops arrive after release. Only a live hover can interrupt a move.
    const hovering = mode === 'hover';
    const follow = hovering || mode === 'gridDrop';
    // Match --stash while targeting the dragged window even if focus changed.
    const command = async (...args) => {
      const result = await windowCommand(dragged.id, ...args);
      if (result.code) throw new Error(result.stderr || args[0] + ' failed');
    };
    const leavingSpecial = numbered.includes(name) &&
      providers.outputMap.glazewm?.allWorkspaces.some(w =>
        special.includes(w.name) && findWindow(w, Number(dragged.handle)));
    const transfer = { handle: Number(dragged.handle), interrupted: false };
    if (hovering) following = transfer;
    if (leavingSpecial && hovering) {
      window.clearTimeout(pendingTiles.get(transfer.handle)?.timer);
      const timer = window.setTimeout(() => pendingTiles.delete(transfer.handle), 60000);
      pendingTiles.set(transfer.handle, { id: dragged.id, timer });
    }
    try {
      const destination = workspaceName(name);
      const destinationId = providers.outputMap.glazewm?.allWorkspaces.find(w => w.name === destination)?.id;
      await command('move', '--workspace', destination);
      if (hovering) {
        // A native move ending during the switch can retile the window back
        // on the source. Let GlazeWM finish before reapplying the move.
        await new Promise(resolve => window.setTimeout(resolve, 120));
        if (transfer.interrupted) await command('move', '--workspace', destination);
      }
      if (special.includes(name)) {
        await command('set-floating', '--centered');
        if (follow && specialDisplayed !== name) await activateWorkspace(name);
      } else if (leavingSpecial && (!hovering || transfer.interrupted)) {
        await command('set-tiling');
      }
      if (follow && numbered.includes(name)) {
        // Focusing a hidden child alone can leave its sibling tiles cloaked.
        // Track existing destinations by ID in case the move compacted the slots.
        const wm = providers.outputMap.glazewm;
        const current = destinationId && wm?.allWorkspaces.find(w => w.id === destinationId);
        await wm?.runCommand(`focus --workspace ${current?.name ?? destination}`);
        await wm?.runCommand(`focus --container-id ${dragged.id}`);
      }
    } catch (error) {
      const pending = pendingTiles.get(transfer.handle);
      if (pending?.id === dragged.id) {
        window.clearTimeout(pending.timer);
        pendingTiles.delete(transfer.handle);
      }
      console.warn('Workspace drop:', error);
    } finally {
      if (following === transfer) following = undefined;
    }
  }

  // Some apps detach content into a new window on release. Only consider
  // new windows of the source app, never the original window.
  let oleSession;
  const managedWindows = () => (providers.outputMap.glazewm?.allWorkspaces ?? [])
    .flatMap(workspaceApps);

  async function moveDetachedWindow(session, name) {
    const deadline = performance.now() + 1500;
    while (session === oleSession && performance.now() < deadline) {
      const windows = managedWindows().filter(w => w.processName === session.app);
      const fresh = windows.filter(w => !session.handles.has(Number(w.handle)));
      if (fresh.length > 1 || !windows.some(w => Number(w.handle) === session.source)) return;
      if (fresh.length && fresh[0].hasFocus) {
        moveWindow(fresh[0], name);
        return;
      }
      await new Promise(resolve => window.setTimeout(resolve, 40));
    }
  }

  watcher.onStdout(line => {
    const [event, handle, px, py] = line.trim().split(' ');
    if (event === 'theme') {
      if (!themeRequestPending) displayTheme(handle);
      return;
    }
    if (event === 'wallpaper') return void updatePalette();
    if (event === 'audio') return setPlayback(line);
    if (event === 'flash') return requestAttention(Number(handle));
    if (event === 'released') {
      void restoreTiling(Number(handle)).catch(error => console.warn('Workspace tiling:', error));
      return;
    }
    if (event === 'interrupted') {
      if (following?.handle === Number(handle)) following.interrupted = true;
      return;
    }
    if (event === 'olestart') {
      resetDrop();
      const windows = managedWindows();
      const source = Number(handle);
      const app = windows.find(w => Number(w.handle) === source)?.processName;
      oleSession = { source, app, handles: new Set(windows.map(w => Number(w.handle))) };
      return;
    }
    const content = event === 'oledrag' || event === 'oledrop';
    if (content && oleSession?.source !== Number(handle)) return;
    if (event === 'drag') oleSession = null;
    const grid = event === 'gridDrop';
    const preview = event === 'drag' || event === 'oledrag';
    if (!grid && !preview && event !== 'drop' && event !== 'oledrop') {
      resetDrop();
      if (['conceal', 'reveal', 'pin'].includes(event)) setState(event);
      return;
    }
    if (dragHandle !== handle) resetDrop();
    dragHandle = handle;
    const target = grid || bar.inert ? null : document.elementFromPoint(px / devicePixelRatio, py / devicePixelRatio);
    // The native move loop can capture pointer events, so drive the same
    // preview from the helper while crossing the toggle, gap and menu.
    if (preview && specialGroup.contains(target)) {
      if (!dragPreview || specialMenu.hidden) showSpecial(true);
      dragPreview = true;
    } else if (dragPreview) {
      dragPreview = false;
      showSpecial(false);
    }
    const name = grid ? px : target === plus
      ? numbered.find(id => buttons.get(id).hidden)
      : target?.dataset.workspaceLabel;
    const workspaces = providers.outputMap.glazewm?.allWorkspaces ?? [];
    let source;
    let dragged;
    if (name && !(content && preview)) {
      for (source of workspaces) {
        dragged = findWindow(source, Number(handle));
        if (dragged) break;
      }
    }
    const destination = name && workspaceName(name);
    const valid = dragged && source.name !== destination;
    if (preview) {
      // Allow hovering back to the source. Keep + exclusively for drops.
      const canSwitch = name && (content || dragged) && target !== plus &&
        !workspaces.some(w => w.name === destination && w.isDisplayed);
      hoverWorkspace(canSwitch ? name : undefined, content ? null : dragged);
      mark(valid || canSwitch ? target : null);
      return;
    }
    resetDrop();
    if (valid) {
      if (!content) void moveWindow(dragged, name, event);
      else if (oleSession.app) void moveDetachedWindow(oleSession, name);
    }
  });
  watcher.onExit(() => {
    setPlayback('audio');
    resetDrop();
    setState('pin');
  });
}

// Coalesce bursts without delaying the commands that actually switch workspaces.
let framePending = false;
function scheduleRender() {
  if (framePending) return;
  framePending = true;
  requestAnimationFrame(() => {
    framePending = false;
    render();
  });
}
providers.onOutput(scheduleRender);
render();
updateClock();

// Also refresh occasionally if a watcher exits or the initial event was missed.
void updatePalette();
void updateTheme();
window.setInterval(updateTheme, 300000);
void followVirtualDesktop().catch(error => console.warn('Virtual desktop watcher:', error));
void watchAutoHide().catch(error => console.warn('Zebar auto-hide:', error));
