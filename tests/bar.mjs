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
assert(allowed(paths.hide, '--watch -100 42'));
assert(allowed(paths.desktop, ''));
assert(!allowed(paths.hide, '--icons -1'));

class Element {
  dataset = {};
  classList = { toggle() {}, contains() { return false; } };
  events = {};
  children = [];
  addEventListener(type, listener) { this.events[type] = listener; }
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
const wm = {
  currentMonitor: { id: 'right', x: -100 },
  focusedMonitor: { id: 'right' },
  allWorkspaces: [{ name: 'R1', id: 'one', parentId: 'right', isDisplayed: true }],
  runCommand: command => commands.push(command),
};
const providers = { outputMap: { glazewm: wm }, onOutput: fn => updates.push(fn) };
const zebar = {
  createProviderGroup: () => providers,
  currentWidget: () => ({ isPreview: true }),
  shellSpawn: async () => watcher,
  shellExec: () => new Promise(() => {}),
};
class Observer { observe() {} }
const context = vm.createContext({
  document, paths, zebar, console, MutationObserver: Observer, ResizeObserver: Observer,
  requestAnimationFrame: fn => frames.push(fn),
  window: { addEventListener() {}, setTimeout() {}, clearTimeout() {}, setInterval() {} },
});
vm.runInContext(read('bar.js').replace(/^import .*$/gm, ''), context);
await new Promise(resolve => setImmediate(resolve));
const click = label => vm.runInContext(`buttons.get('${label}').events.click()`, context);
await click('1');
assert.equal(commands.pop(), 'focus --workspace R1');
await click('A');
assert.equal(writes.pop(), 'special A\n');
await elements.get('new-workspace').events.click();
assert.equal(writes.pop(), 'new R\n');
watcher.receive('fallback special A');
assert.match(commands.pop(), /--special A$/);
watcher.receive('fallback special INVALID');
assert.equal(commands.length, 0);
wm.currentMonitor = { id: 'left', x: 0 };
for (let i = 0; i < 20; i++) updates.forEach(fn => fn());
assert.equal(frames.length, 1);
frames.pop()();
await click('0');
assert.equal(commands.pop(), 'focus --workspace L0');
watcher.exit();
await click('W');
assert.match(commands.pop(), /--special W$/);
console.log('Zebar routing, render batching and command allowlists passed.');
