'use strict';

const host = window.chrome.webview;
const post = (type, data = {}) => host.postMessage({ type, ...data });
const byId = id => document.getElementById(id);
const terminalElement = byId('terminal');
const find = byId('find');
const query = byId('query');

window.addEventListener('error', event => {
  post('error', { text: '端末の表示に失敗しました。\n' + event.message });
});

const term = window.term = new Terminal({
  fontFamily: 'Consolas, "BIZ UDGothic", "BIZ UDゴシック", "MS Gothic", "ＭＳ ゴシック", monospace',
  fontSize: 16,
  lineHeight: 1.12,
  cursorBlink: true,
  cursorStyle: 'bar',
  cursorWidth: 2,
  cursorInactiveStyle: 'outline',
  scrollback: 10000,
  scrollOnUserInput: true,
  allowTransparency: false,
  rightClickSelectsWord: false,
  windowsPty: { backend: 'conpty', buildNumber: Number(new URLSearchParams(location.search).get('build')) },
  theme: {
    background: '#000000', foreground: '#cccccc', cursor: '#ffffff',
    selectionBackground: '#ffffff50', selectionInactiveBackground: '#ffffff33',
    black: '#0c0c0c', red: '#c50f1f', green: '#13a10e', yellow: '#c19c00',
    blue: '#0037da', magenta: '#881798', cyan: '#3a96dd', white: '#cccccc',
    brightBlack: '#767676', brightRed: '#e74856', brightGreen: '#16c60c',
    brightYellow: '#f9f1a5', brightBlue: '#3b78ff', brightMagenta: '#b4009e',
    brightCyan: '#61d6d6', brightWhite: '#f2f2f2'
  }
});
const fit = new FitAddon.FitAddon();
const search = new SearchAddon.SearchAddon();
term.loadAddon(fit);
term.loadAddon(search);
term.open(terminalElement);

// Read parsed cells from the active buffer (including an alternate screen).
// Trim unused rows below the cursor, keeping meaningful lines below it for TUIs.
function readScreen(count) {
  const buffer = term.buffer.active;
  let end = buffer.length;
  while (end > buffer.baseY + buffer.cursorY + 1 && !buffer.getLine(end - 1).translateToString(true)) end--;
  const rows = [];
  for (let i = Math.max(0, end - count); i < end; i++) {
    rows.push(buffer.getLine(i).translateToString(true));
  }
  return rows.join('\n');
}

// The session log may use the prompt and echo already rendered by the shell.
// Skip alternate screens and concealed text (SGR 8). Never reconstruct keystrokes.
function visibleLine() {
  const buffer = term.buffer.active;
  if (buffer.type !== 'normal') return null;
  let row = buffer.baseY + buffer.cursorY;
  if (row >= buffer.viewportY + term.rows) return null;
  let text = '';
  while (row >= buffer.viewportY && text.length < 8000) {
    const line = buffer.getLine(row--);
    if (!line) return null;
    const columns = Math.min(term.cols, line.length);
    for (let x = 0; x < columns; x++) {
      if (line.getCell(x).isInvisible()) return null;
    }
    text = line.translateToString(true, 0, columns) + text;
    if (!line.isWrapped) break;
  }
  return text.slice(-8000).replace(/^[\uDC00-\uDFFF]/, '');
}

function showFind() {
  const selected = term.getSelection();
  if (selected && !selected.includes('\n')) query.value = selected;
  find.hidden = false;
  query.focus();
  query.select();
  post('action', { text: 'find' });
}

function closeFind() {
  find.hidden = true;
  term.clearSelection();
  term.focus();
  post('action', { text: 'find.close' });
}

function navigate(backward, incremental = false) {
  const text = query.value;
  if (!text) term.clearSelection();
  const success = !text || (backward ? search.findPrevious(text) : search.findNext(text, { incremental }));
  query.classList.toggle('miss', !success);
  if (!incremental && text) post('action', { text: backward ? 'find.previous' : 'find.next' });
}

query.oninput = () => navigate(false, true);
byId('previous').onclick = () => navigate(true);
byId('next').onclick = () => navigate(false);
byId('close').onclick = closeFind;
find.onkeydown = event => {
  if (event.isComposing) return;
  if (event.key === 'Escape') closeFind();
  if (event.key === 'Enter' && event.target === query) navigate(event.shiftKey);
};

function copy() {
  if (!term.hasSelection()) return;
  post('copy', { text: term.getSelection() });
  term.clearSelection();
}

function selectAll() {
  term.selectAll();
  post('action', { text: 'selectAll' });
}

function clearScrollback() {
  term.clear();
  post('action', { text: 'clear' });
}

function zoom(delta) {
  term.options.fontSize = delta === 0 ? 16 : Math.min(40, Math.max(9, term.options.fontSize + delta));
  fit.fit();
  post('action', { text: delta === 0 ? 'zoomReset' : delta > 0 ? 'zoomIn' : 'zoomOut' });
}

// Deliver menu access keys to the native window even when WebView2 has focus.
document.addEventListener('keydown', event => {
  if (!event.altKey || event.ctrlKey || event.shiftKey || event.isComposing) return;
  const key = event.key.toLowerCase();
  if (!['f', 'e', 'v', 't', 'h'].includes(key)) return;
  event.preventDefault();
  event.stopPropagation();
  post('menu', { text: key });
}, true);

// Intercept before xterm handles control keys. Pass Ctrl+C to the shell if
// nothing is selected and leave composition / AltGr keystrokes alone.
term.attachCustomKeyEventHandler(event => {
  if (event.type !== 'keydown' || event.isComposing || event.altKey) return true;
  const key = event.key.toLowerCase();
  if (key === 'escape' && !find.hidden) closeFind();
  else if (key === 'f1') post('help');
  else if (event.shiftKey && key === 'insert') post('paste');
  else if (!event.ctrlKey) return true;
  else if ((key === 'c' && (event.shiftKey || term.hasSelection())) || key === 'insert') copy();
  else if (key === 'v') post('paste');
  else if (event.shiftKey && key === 'a') selectAll();
  else if (event.shiftKey && key === 'f') showFind();
  else if (event.shiftKey && key === 'n') post('new');
  else if (event.shiftKey && key === 'm') post('unshare');
  else if (event.shiftKey && key === 'k') clearScrollback();
  else if (key === '+' || key === '=' || key === ';') zoom(1);
  else if (key === '-') zoom(-1);
  else if (key === '0') zoom(0);
  else return true;
  event.preventDefault();
  return false;
});
terminalElement.addEventListener('wheel', event => {
  if (!event.ctrlKey) return;
  event.preventDefault();
  event.stopPropagation();
  zoom(event.deltaY < 0 ? 1 : -1);
}, { capture: true, passive: false });
terminalElement.addEventListener('contextmenu', event => {
  event.preventDefault();
  if (term.modes.mouseTrackingMode !== 'none' && !event.shiftKey) return;
  if (term.hasSelection()) copy();
  else post('paste');
}, true);
terminalElement.addEventListener('paste', event => {
  event.preventDefault();
  event.stopPropagation();
  post('paste');
}, true);

host.addEventListener('message', ({data}) => {
  switch (data.type) {
    case 'output': term.write(data.text, () => post('rendered')); break;
    case 'focus': term.focus(); break;
    case 'paste': term.focus(); term.paste(data.text); break;
    case 'copy': copy(); break;
    case 'selectAll': selectAll(); break;
    case 'clear': clearScrollback(); break;
    case 'find': showFind(); break;
    case 'zoomIn': zoom(1); break;
    case 'zoomOut': zoom(-1); break;
    case 'zoomReset': zoom(0); break;
  }
});
term.onData(text => {
  const line = /[\r\n]/.test(text) ? visibleLine() : null;
  post('input', line === null ? { text } : { text, line });
});
term.onTitleChange(text => post('title', { text }));
term.onSelectionChange(() => post('selection', { selected: term.hasSelection() }));
fit.fit();
term.onResize(({cols, rows}) => post('resize', { cols, rows }));
new ResizeObserver(() => fit.fit()).observe(terminalElement);
term.focus();
post('ready', { cols: term.cols, rows: term.rows });
