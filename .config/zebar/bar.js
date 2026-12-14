import * as zebar from 'https://esm.sh/zebar@3.3.1?bundle';

const get = id => document.getElementById(id);
const numbered = Array.from({ length: 10 }, (_, index) => String(index + 1));
const dynamicNumbers = new Set(['G', ...numbered]);
const special = ['W', 'A', 'S', 'D', 'I', 'O'];
const specialToggle = get('special');
const specialMenu = get('special-workspaces');
const providers = zebar.createProviderGroup({
  glazewm: { type: 'glazewm' },
  battery: { type: 'battery' },
  network: { type: 'network' },
  audio: { type: 'audio' },
});

function showSpecial(show) {
  specialMenu.hidden = !show;
  specialToggle.setAttribute('aria-expanded', String(show));
  if (show) render();
}

// Match the hardware IDs used by the GlazeWM helpers.
function side() {
  const monitor = providers.outputMap.glazewm?.currentMonitor;
  return monitor?.hardwareId === 'BNQ78E7' || (!monitor?.hardwareId && monitor?.x > 0) ? 'R' : 'L';
}

function workspaceName(label) {
  return numbered.includes(label) ? side() + label : label;
}

const plus = get('new-workspace');
const emptyMenu = get('empty-workspaces');
// Keep the + stationary while the extra drop targets open to its right.
const emptyTargets = new Map(numbered.map(name => {
  const button = document.createElement('button');
  button.textContent = name;
  button.tabIndex = -1;
  emptyMenu.append(button);
  return [name, button];
}));

plus.addEventListener('click', () => {
  providers.outputMap.glazewm?.runCommand(
    `shell-exec C:/Users/Matthew/Personal/dotfiles/.config/glazewm/cycle-windows.exe --new-workspace ${side()}`,
  );
});

specialToggle.addEventListener('click', () => showSpecial(specialMenu.hidden));
document.addEventListener('keydown', event => {
  if (event.key === 'Escape' && !specialMenu.hidden) {
    showSpecial(false);
    specialToggle.focus();
  }
});
document.addEventListener('click', event => {
  if (!specialToggle.contains(event.target) && !specialMenu.contains(event.target)) showSpecial(false);
});

function makeButton(name, parent, label = name) {
  const button = document.createElement('button');
  button.hidden = dynamicNumbers.has(name);
  button.textContent = label;
  button.setAttribute('aria-label', `Workspace ${name}`);
  button.addEventListener('click', () => {
    let command = `focus --workspace ${workspaceName(name)}`;
    if (name === 'G' || special.includes(name)) {
      const action = name === 'G' ? '--bring' : '--special';
      command = `shell-exec C:/Users/Matthew/Personal/dotfiles/.config/glazewm/cycle-windows.exe ${action} ${name}`;
    }
    providers.outputMap.glazewm?.runCommand(command);
    showSpecial(false);
  });
  parent.append(button);
  return button;
}

const buttons = new Map([
  ['G', makeButton('G', get('workspaces'), '0')],
  ...numbered.map(name => [name, makeButton(name, get('workspaces'))]),
  ...special.map(name => [name, makeButton(name, specialMenu)]),
]);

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
  const names = numbered.filter(name => !buttons.get(name).hidden);
  const tabs = names.map(name => buttons.get(name));
  const from = tabs.indexOf(event.target);
  if (from < 0) return;
  const workspace = providers.outputMap.glazewm?.allWorkspaces.find(w => w.name === workspaceName(names[from]));
  if (!workspace) return;
  event.target.setPointerCapture(event.pointerId);
  reorder = {
    pointer: event.pointerId, id: workspace.id, from, to: from, start: event.clientX,
    names, tabs, slots: tabs.map(tab => tab.getBoundingClientRect()), active: false,
  };
});

function previewOrder(event) {
  const drag = reorder;
  if (!drag || event.pointerId !== drag.pointer) return;
  const dx = event.clientX - drag.start;
  if (!drag.active && Math.abs(dx) < 5) return;
  drag.active = suppressClick = true;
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
  strip.classList.add('reordering');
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
  const { from, to, pointer, id, names, tabs } = reorder;
  reorder = null;
  if (tabs[from].hasPointerCapture(pointer)) tabs[from].releasePointerCapture(pointer);
  strip.classList.remove('reordering');
  for (const tab of tabs) {
    tab.classList.remove('dragging');
    tab.style.removeProperty('transform');
  }
  if (!commit || (!transfer && from === to)) return;
  savingOrder = true;
  try {
    const result = await zebar.shellExec(
      'C:\\Users\\Matthew\\Personal\\dotfiles\\.config\\glazewm\\cycle-windows.exe',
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
    render();
    return;
  }
}

function attentionWorkspaces(state) {
  const names = new Set();
  const active = new Set();
  function visit(container, name) {
    if (pendingAttention.has(container.id) && !container.hasFocus &&
        container.id !== state.focusedContainer?.id) {
      active.add(container.id);
      names.add(name);
    }
    for (const child of container.children ?? []) visit(child, name);
  }
  if (pendingAttention.size) {
    for (const workspace of state.allWorkspaces) visit(workspace, workspace.name);
    // Drop focused and closed windows, even if another app is still flashing.
    for (const id of pendingAttention) if (!active.has(id)) pendingAttention.delete(id);
  }
  return names;
}

function workspaceApps(container) {
  if (container.type === 'window') return [container];
  return (container.children ?? []).flatMap(workspaceApps);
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
      'C:\\Users\\Matthew\\Personal\\dotfiles\\.config\\zebar\\hide-bar.exe',
      ['--icons', ...missing.map(String)],
    );
    if (stderr) console.warn('Workspace icons:', stderr);
    for (const line of stdout.split(/\r?\n/)) {
      const [handle, png] = line.trim().split(' ');
      if (png && iconCache.has(handle)) iconCache.set(handle, png);
    }
    render();
  } catch (error) {
    console.warn('Workspace icons:', error);
  }
}

function updateIcons(button, apps, liveHandles) {
  const shown = [...apps];
  for (const [, handle] of shown) liveHandles.add(handle);

  // Provider updates include audio and network changes. Keep existing images
  // mounted unless the app list or a pending icon actually changed.
  const key = JSON.stringify([apps.size, ...shown.map(([app, handle]) =>
    [app, handle, Boolean(iconCache.get(handle))])]);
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
    group.append(item);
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
  element.hidden = !text;
  element.textContent = text;
  element.title = label;
  element.setAttribute('aria-label', label);
  element.classList.toggle(id === 'network' ? 'offline' : 'low', warn);
}

function render() {
  const { glazewm, battery, network, audio } = providers.outputMap;
  if (glazewm) {
    const attention = attentionWorkspaces(glazewm);
    specialToggle.classList.toggle('attention', special.some(name => attention.has(name)));
    const workspaces = new Map(glazewm.allWorkspaces.map(workspace => [workspace.name, workspace]));
    const liveHandles = new Set();
    const activeSpecial = special.find(name => {
      const workspace = workspaces.get(name);
      return workspace?.isDisplayed && workspace.parentId === glazewm.currentMonitor?.id;
    });
    let activeApps = new Map();
    for (const [name, button] of buttons) {
      const key = workspaceName(name);
      const workspace = workspaces.get(key);
      const windows = workspace ? workspaceApps(workspace) : [];
      const apps = new Map();
      for (const app of windows) {
        if (app.processName && !apps.has(app.processName)) apps.set(app.processName, String(app.handle ?? ''));
      }
      const hidden = (name === 'G' && side() !== 'L') || dynamicNumbers.has(name) && !windows.length &&
        !workspace?.isDisplayed && !workspace?.hasFocus && glazewm.focusedWorkspace?.name !== key;
      // A changed strip invalidates the button positions captured at drag start.
      if (button.hidden !== hidden && reorder) void finishOrder(false);
      if (button.hidden !== hidden) button.hidden = hidden;
      const empty = emptyTargets.get(name);
      if (empty && empty.hidden === hidden) empty.hidden = !hidden;
      button.classList.toggle('attention', attention.has(key));
      button.classList.toggle('focused', Boolean(workspace?.hasFocus));
      button.classList.toggle('displayed', Boolean(workspace?.isDisplayed));
      button.classList.toggle('occupied', windows.length > 0);
      button.setAttribute('aria-pressed', String(Boolean(workspace?.hasFocus)));
      button.title = [...apps.keys()].join(', ') || 'Empty';
      // Keep special icons cached between menu openings.
      if (!hidden) updateIcons(button, apps, liveHandles);
      if (name === activeSpecial) activeApps = apps;
    }
    const label = activeSpecial || '✦';
    if (specialToggle.firstChild.nodeValue !== label) specialToggle.firstChild.nodeValue = label;
    specialToggle.classList.toggle('focused', Boolean(activeSpecial));
    specialToggle.title = activeSpecial ? buttons.get(activeSpecial).title : 'Special workspaces';
    updateIcons(specialToggle, activeApps, liveHandles);

    for (const handle of iconCache.keys()) {
      if (!liveHandles.has(handle)) iconCache.delete(handle);
    }
    void loadIcons(liveHandles);
    const window = glazewm.currentMonitor?.id === glazewm.focusedMonitor?.id
      ? glazewm.focusedContainer : null;
    const title = window?.type === 'window' ? [window.title, window.processName].filter(Boolean).join(' — ') : '';
    get('focused-window').textContent = title;
    get('focused-window').title = title;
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
  clock.dateTime = now.toISOString();
  clock.textContent = `${dateFormat.format(now).replace(',', '')}  ${timeFormat.format(now)}`;
}

const paletteKeys = ['background', 'on_background', 'primary', 'on_primary', 'surface_variant', 'surface_tint', 'error'];
const script = 'C:\\Users\\Matthew\\Personal\\dotfiles\\.config\\zebar\\wallpaper.ps1';
const themeScript = script.replace(/wallpaper\.ps1$/, 'theme.ps1');
const themeToggle = get('theme-toggle');
let themeRequestPending = false;

async function updateTheme(toggle = false) {
  if (themeRequestPending) return;
  themeRequestPending = true;
  if (toggle) themeToggle.disabled = true;
  try {
    const args = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned', '-File', themeScript];
    if (toggle) args.push('-Toggle');
    const { stdout, stderr } = await zebar.shellExec('powershell.exe', args);
    const mode = stdout.trim();
    if (mode !== 'light' && mode !== 'dark') throw new Error(stderr.trim() || 'Unknown Windows theme');
    const dark = mode === 'dark';
    const label = dark ? 'Switch Windows to light mode' : 'Switch Windows to dark mode';
    themeToggle.textContent = dark ? '☀' : '☾';
    themeToggle.title = label;
    themeToggle.setAttribute('aria-label', label);
    themeToggle.disabled = false;
  } catch (error) {
    themeToggle.title = 'Could not read or change the Windows theme';
    if (toggle) themeToggle.disabled = false;
    console.warn('Windows theme:', error);
  } finally {
    themeRequestPending = false;
  }
}

themeToggle.addEventListener('click', () => void updateTheme(true));
void updateTheme();
window.setInterval(updateTheme, 10000);

let latestPalette = '';

async function updatePalette() {
  try {
    const { stdout, stderr } = await zebar.shellExec('powershell.exe', [
      '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned', '-File', script,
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
    console.warn('Wallpaper palette:', error);
  } finally {
    window.setTimeout(updatePalette, 5000);
  }
}

async function followVirtualDesktop() {
  const watcher = await zebar.shellSpawn(
    'C:\\Users\\Matthew\\Personal\\dotfiles\\.config\\zebar\\watch-virtual-desktop.exe',
  );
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
    if (!hadWorkspace || state.currentMonitor?.id !== state.focusedMonitor?.id) return;

    // Wait for GlazeWM to finish showing the destination workspace's windows.
    pendingFocus = window.setTimeout(() => {
      const latest = providers.outputMap.glazewm;
      const monitor = latest?.focusedMonitor;
      const target = latest?.focusedWorkspace;
      if (!monitor || target?.id !== workspace.id || hasOpenWindow(target)) return;
      const x = Math.round(monitor.x + monitor.width / 2);
      const y = Math.round(monitor.y + monitor.height / 2);
      Promise.resolve(watcher.write(`focus ${x} ${y}\n`))
        .catch(error => console.warn('Fullscreen focus:', error));
    }, 120);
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
    'C:\\Users\\Matthew\\Personal\\dotfiles\\.config\\zebar\\hide-bar.exe',
    ['--watch', String(x + 1), String(y + 1)],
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

  let hoverTimer;
  let dragHandle;
  function resetDrop() {
    window.clearTimeout(hoverTimer);
    hoverTimer = undefined;
    dragHandle = undefined;
    emptyMenu.hidden = true;
    mark(null);
  }

  watcher.onStdout(line => {
    const [event, handle, px, py] = line.trim().split(' ');
    if (event === 'flash') return requestAttention(Number(handle));
    if (event !== 'drag' && event !== 'drop') {
      resetDrop();
      if (event !== 'leave') setState(event);
      return;
    }
    if (dragHandle !== handle) resetDrop();
    dragHandle = handle;
    const target = !bar.inert && document.elementFromPoint(px / devicePixelRatio, py / devicePixelRatio);
    // Only hidden slots are free. An empty workspace displayed on either
    // screen is already in use. Resolve again at release in case it changed.
    const name = target === plus
      ? numbered.find(id => buttons.get(id).hidden)
      : numbered.find(id => buttons.get(id) === target ||
          (emptyTargets.get(id) === target && buttons.get(id).hidden));
    const workspaces = providers.outputMap.glazewm?.allWorkspaces ?? [];
    let source;
    let dragged;
    if (name) {
      for (source of workspaces) {
        dragged = findWindow(source, Number(handle));
        if (dragged) break;
      }
    }
    const valid = dragged && source.name !== workspaceName(name);
    if (event === 'drag') {
      mark(valid ? target : null);
      if (valid && target === plus) {
        if (emptyMenu.hidden && hoverTimer === undefined) {
          hoverTimer = window.setTimeout(() => {
            showSpecial(false);
            emptyMenu.hidden = false;
          }, 500);
        }
      } else {
        window.clearTimeout(hoverTimer);
        hoverTimer = undefined;
      }
      return;
    }
    resetDrop();
    if (valid) {
      void zebar.shellExec('C:\\Program Files\\glzr.io\\GlazeWM\\cli\\glazewm.exe',
        ['command', '--id', dragged.id, 'move', '--workspace', workspaceName(name)])
        .catch(error => console.warn('Workspace drop:', error));
    }
  });
  watcher.onExit(() => {
    resetDrop();
    setState('pin');
  });
}

providers.onOutput(render);
render();
updateClock();
window.setInterval(updateClock, 1000);
void updatePalette();
void followVirtualDesktop().catch(error => console.warn('Virtual desktop watcher:', error));
void watchAutoHide().catch(error => console.warn('Zebar auto-hide:', error));
