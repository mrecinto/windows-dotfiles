// Run after build-wm.ps1. No browser, live workspace changes or network required.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const read = name => readFileSync(new URL('../.config/zebar/' + name, import.meta.url), 'utf8');
const paths = JSON.parse(read('paths.js').split(' = ')[1].trim().replace(/;$/, ''));
const rules = JSON.parse(read('zpack.json')).widgets[0].privileges.shellCommands;
const allowed = (program, args) => rules.some(r => r.program === program && new RegExp(r.argsRegex).test(args));
for (const file of [paths.theme, paths.wallpaper]) {
  const args = '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File ' + file;
  assert(allowed('powershell.exe', args));
  assert(!allowed('powershell.exe', args + ' -Unexpected'));
}
assert(!allowed(paths.hide, '--watch -100 42 0'));
assert(allowed(paths.desktop, ''));
assert(!allowed(paths.hide, '--icons -1'));

let reads = 0;
class Element {
  dataset = {};
  style = { removeProperty() {} };
  setPointerCapture(pointer) { this.pointer = pointer; }
  hasPointerCapture(pointer) { return pointer === this.pointer; }
  releasePointerCapture() { this.pointer = null; }
  getBoundingClientRect() { reads++; return { left: 0, right: 30, width: 30 }; }
  classList = { add() {}, remove() {}, toggle() {}, contains() { return false; } };
  events = {};
  children = [];
  addEventListener(type, listener) { this.events[type] = listener; }
  contains(item) { return this.children.includes(item); }
  append(item) { this.children.push(item); }
  getAttribute(name) { return this[name]; }
  setAttribute(name, value) { this[name] = value; }
  querySelector() { return new Element(); }
  remove() {}
}
const elements = new Map();
const document = new Element();
document.createElement = () => new Element();
document.getElementById = id => {
  if (!elements.has(id)) elements.set(id, new Element());
  return elements.get(id);
};
const writes = [], commands = [], frames = [], updates = [];
const watcher = {
  write: line => writes.push(line),
  onExit(fn) { this.exit = fn; },
  onStdout(fn) { this.receive = fn; },
};
const dragWatcher = { ...watcher };
let now = 0;
const wm = {
  currentMonitor: { id: 'right', x: -100 },
  focusedMonitor: { id: 'right' },
  allWorkspaces: [{ name: 'R1', id: 'one', parentId: 'right', isDisplayed: true }],
  runCommand: command => commands.push(command),
};
const providers = { outputMap: { glazewm: wm }, onOutput: fn => updates.push(fn) };
const zebar = {
  createProviderGroup: () => providers,
  currentWidget: () => ({ tauriWindow: { outerPosition: () => ({ x: 0, y: 0 }) } }),
  shellSpawn: async program => program === paths.desktop ? watcher : dragWatcher,
  shellExec: () => new Promise(() => {}),
};
class Observer { observe() {} }
const timers = new Map();
const context = vm.createContext({
  document, paths, zebar, console, devicePixelRatio: 1, performance: { now: () => now },
  MutationObserver: Observer, ResizeObserver: Observer,
  requestAnimationFrame: fn => frames.push(fn),
  window: {
    innerWidth: 900, innerHeight: 36, addEventListener() {}, setInterval() {},
    setTimeout(fn, ms) { timers.set(fn, ms); return fn; },
    clearTimeout(fn) { timers.delete(fn); },
  },
});
vm.runInContext(read('bar.js').replace(/^import .*$/gm, ''), context);
await new Promise(resolve => setImmediate(resolve));
const click = label => vm.runInContext(`buttons.get('${label}').events.click()`, context);
const mouse = vm.runInContext('mouse', context);
assert(allowed(paths.hide, '--watch -100 42 ' + mouse.dragHover));
const strip = elements.get('workspaces');
const target = strip.children[0];
const pointer = { target, pointerId: 1, isPrimary: true, button: 0, clientX: 10, clientY: 12 };
strip.events.pointerdown(pointer);
strip.events.pointerup(pointer);
assert.equal(reads, 0);
assert.equal(target.pointer, null);
strip.events.pointerdown(pointer);
strip.events.pointermove({ ...pointer, clientX: 20 });
assert.equal(reads, 1);
strip.events.pointercancel(pointer);
assert.equal(target.pointer, null);
assert.equal(commands.length, 0);
strip.events.pointerdown(pointer);
strip.events.pointerup(pointer);
await click('1');
assert.equal(commands.pop(), 'focus --workspace R1');
wm.allWorkspaces.push({ id: 'two', name: 'R2', parentId: 'right', isDisplayed: false });
await click('2');
assert.equal(writes.pop(), 'number R2\n');
watcher.receive('fallback number R2');
assert.equal(commands.pop(), 'focus --workspace R2');
watcher.receive('fallback number R11');
assert.equal(commands.length, 0);
wm.allWorkspaces.pop();
const letter = vm.runInContext("buttons.get('A')", context);
const press = { pointerType: 'mouse', isPrimary: true, button: 0 };
letter.events.pointerdown(press);
assert.equal(writes.pop(), 'special A\n');
letter.events.click({ detail: 1 });
assert.equal(writes.length, 0);
letter.events.pointerdown({ ...press, button: 1 });
assert.equal(writes.length, 0);
letter.events.pointerdown({ ...press, pointerType: 'touch' });
assert.equal(writes.length, 0);
await letter.events.click({ detail: 1 });
assert.equal(writes.pop(), 'special A\n');
await letter.events.click({ detail: 0 });
assert.equal(writes.pop(), 'special A\n');
await elements.get('new-workspace').events.click();
assert.equal(writes.pop(), 'new R\n');
watcher.receive('fallback special A');
assert.match(commands.pop(), /--special A$/);
watcher.receive('fallback special INVALID');
assert.equal(commands.length, 0);
const group = elements.get('special-group');
elements.get('special-workspaces').hidden = true;
group.events.pointerenter({ pointerType: 'mouse', buttons: 0 });
assert([...timers.values()].includes(mouse.menuOpen));
group.events.pointerleave();
assert(![...timers.values()].includes(mouse.menuOpen));
wm.focusedMonitor = { id: 'left' };
await click('S');
assert.equal(commands.pop(), 'focus --workspace R1');
assert.equal(writes.pop(), 'special S\n');
// A newer numbered click supersedes a special request waiting for monitor focus.
const stale = click('A');
await click('1');
await stale;
assert.equal(writes.length, 0);
assert.deepEqual(commands.splice(0), ['focus --workspace R1', 'focus --workspace R1']);
wm.focusedMonitor = wm.currentMonitor;
document.elementFromPoint = () => strip.children[1];
dragWatcher.receive('olestart 123');
const hover = () => dragWatcher.receive('oledrag 123 40 12');
hover();
now += mouse.dragHover - 1;
hover();
assert.equal(commands.length, 0);
dragWatcher.receive('leave');
now += mouse.dragHover;
hover();
assert.equal(commands.length, 0);
now += mouse.dragHover;
hover();
hover();
assert.deepEqual(commands.splice(0), ['focus --workspace R2']);
dragWatcher.receive('leave');
const transfers = [];
const shellExec = zebar.shellExec;
zebar.shellExec = async (_, args) => { transfers.push(Array.from(args)); return { code: 0 }; };
wm.allWorkspaces[0].children = [{ type: 'window', handle: 123, id: 'dragged' }];
dragWatcher.receive('gridDrop 123 1');
dragWatcher.receive('gridDrop 999 2');
dragWatcher.receive('gridDrop 123 10');
await new Promise(resolve => setImmediate(resolve));
assert.deepEqual(transfers.splice(0), [['command', '--id', 'dragged', 'move', '--workspace', 'R10']]);
assert.deepEqual(commands.splice(0), ['focus --workspace R10', 'focus --container-id dragged']);
// A populated destination can be renumbered while the move command is in flight.
wm.allWorkspaces.push({ id: 'tiles', name: 'R3', parentId: 'right', isDisplayed: false });
dragWatcher.receive('gridDrop 123 3');
wm.allWorkspaces[1].name = 'R2';
await new Promise(resolve => setImmediate(resolve));
assert.deepEqual(transfers.splice(0), [['command', '--id', 'dragged', 'move', '--workspace', 'R3']]);
assert.deepEqual(commands.splice(0), ['focus --workspace R2', 'focus --container-id dragged']);
wm.allWorkspaces.pop();
dragWatcher.receive('gridDrop 123 A');
await new Promise(resolve => setImmediate(resolve));
assert.deepEqual(transfers.splice(0), [
  ['command', '--id', 'dragged', 'move', '--workspace', 'A'],
  ['command', '--id', 'dragged', 'set-floating', '--centered'],
]);
assert.equal(writes.pop(), 'special A\n');
dragWatcher.receive('drop 123 40 12');
await new Promise(resolve => setImmediate(resolve));
assert.deepEqual(transfers.splice(0), [['command', '--id', 'dragged', 'move', '--workspace', 'R2']]);
assert.equal(commands.length, 0);
zebar.shellExec = shellExec;
delete wm.allWorkspaces[0].children;
wm.allWorkspaces[0].isDisplayed = false;
wm.allWorkspaces.push({ name: 'S', id: 's', parentId: 'right', isDisplayed: true });
updates.forEach(fn => fn());
frames.pop()();
await click('D');
assert.equal(writes.pop(), 'special D\n');
await Promise.all([click('1'), click('2'), click('10')]);
assert.deepEqual(commands.splice(0), ['focus --workspace R1', 'focus --workspace R2', 'focus --workspace R10']);
assert.equal(writes.length, 0);
wm.currentMonitor = { id: 'left', x: 0 };
for (let i = 0; i < 20; i++) updates.forEach(fn => fn());
assert.equal(frames.length, 1);
frames.pop()();
assert.equal(vm.runInContext("buttons.has('0')", context), false);
watcher.exit();
await click('W');
assert.match(commands.pop(), /--special W$/);
// A playing browser may have several windows, even on different monitors.
const browser = { type: 'window', id: 'music', processName: 'zen', handle: 20 };
const other = { ...browser, id: 'docs', handle: 21 };
const chat = { type: 'window', id: 'chat', processName: 'Discord', handle: 30, title: '(3) Discord' };
wm.focusedContainer = browser;
wm.allWorkspaces = [
  { name: 'L1', id: 'one', parentId: 'left', isDisplayed: true, children: [other] },
  { name: 'L2', id: 'two', parentId: 'left', children: [browser] },
  { name: 'S', id: 's', parentId: 'left', children: [chat] },
];
const badge = button => button.children.at(-1).children[0].dataset;
const audio = line => { dragWatcher.receive(line); frames.pop()(); };
// Separate processes and windowless audio helpers both support concurrent playback.
browser.processName = other.processName = 'ExamplePlayer';
for (const report of [
  'audio 70:exampleplayer:20: 71:exampleplayer:21:',
  'audio 70:exampleplayer::20 71:exampleplayer:999:21',
  'audio 70:exampleplayer::20,21',
]) {
  audio(report);
  assert.equal(badge(strip.children[0]).playing, 'true');
  assert.equal(badge(strip.children[1]).playing, 'true');
}
audio('audio 71:exampleplayer:999:21');
assert.equal(badge(strip.children[0]).playing, 'true');
assert.equal(badge(strip.children[1]).playing, undefined);
browser.processName = other.processName = 'zen';
// Process-only playback across workspaces must not mark silent windows.
audio('audio 50:zen:21,20');
assert.equal(badge(strip.children[0]).playing, undefined);
assert.equal(badge(strip.children[1]).playing, undefined);
audio('audio 50:zen:21,20:20 51:discord:999');
assert.equal(badge(strip.children[0]).playing, undefined);
assert.equal(badge(strip.children[1]).playing, 'true');
assert.match(strip.children[1].title, /playing audio/);
const toggle = elements.get('special');
assert.equal(badge(toggle).playing, 'true');
assert.equal(badge(toggle).badge, '3');
wm.focusedContainer = other;
audio('audio 50:zen:21,20:20');
assert.equal(badge(strip.children[1]).playing, 'true');
assert.equal(badge(toggle).playing, undefined);
assert.equal(badge(toggle).badge, '3');
audio('audio 50:zen:21,20:20,21');
assert.equal(badge(strip.children[0]).playing, 'true');
assert.equal(badge(strip.children[1]).playing, 'true');
audio('audio 50:zen:21,20:21');
assert.equal(badge(strip.children[0]).playing, 'true');
assert.equal(badge(strip.children[1]).playing, undefined);
audio('audio 50:zen:21,20:20');
assert.equal(badge(strip.children[0]).playing, undefined);
assert.equal(badge(strip.children[1]).playing, 'true');
wm.allWorkspaces[1].children = [];
wm.allWorkspaces[0].children.push(browser);
updates.forEach(fn => fn());
frames.pop()();
assert.equal(badge(strip.children[0]).playing, 'true');
audio('audio 50:zen:21,20');
assert.equal(badge(strip.children[0]).playing, 'true');
audio('audio');
assert.equal(badge(strip.children[0]).playing, undefined);
assert.doesNotMatch(strip.children[0].title, /playing audio/);
audio('audio 50:zen:20');
assert.equal(badge(strip.children[0]).playing, 'true');
dragWatcher.exit();
frames.pop()();
assert.equal(badge(strip.children[0]).playing, undefined);
console.log('Zebar routing, playback badges, render batching and command allowlists passed.');
