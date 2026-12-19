import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const manifest = JSON.parse(readFileSync(new URL('./manifest.json', import.meta.url)));
assert.ok(manifest.permissions.includes('webRequest'));
assert.ok(manifest.permissions.includes('downloads'));
assert.deepEqual(manifest.host_permissions, ['<all_urls>']);
assert.ok(!manifest.permissions.includes('tabs'));
assert.deepEqual(manifest.content_scripts[0].js, ['content.js']);

const hooks = new Map();
const calls = [];
const statuses = [];
let values = { serverUrl: 'https://dlp.example.test', deviceToken: 'a'.repeat(64) };
let policy = { enabled: true, categories: ['browser'], version: 3 };
let holdEvent;
let holdScreenshot;
const event = name => ({ addListener: (handler, filter) => hooks.set(name, { handler, filter }) });
const emit = (name, ...args) => hooks.get(name).handler(...args);
const completed = (options = {}) => emit('completed', { url: 'https://portal.example.test/synthetic-path?token=synthetic-query',
  type: 'main_frame', method: 'GET', statusCode: 200, ...options });
let downloadItem = null;
const navigate = (url, tabId = 1) => emit('navigate', { url, tabId, frameId: 0, documentLifecycle: 'active' });
const callsTo = operation => calls.filter(({ op }) => op === operation);
const delivered = () => callsTo('events').filter(call => !call.aborted).flatMap(call => call.body.events);
const tick = () => new Promise(resolve => setImmediate(resolve));
async function until(condition) {
  for (let attempt = 0; attempt < 100 && !condition(); attempt++) await tick();
  assert.ok(condition(), 'browser operations did not settle');
}

globalThis.chrome = {
  runtime: { getManifest: () => manifest, onStartup: event('startup'), onInstalled: event('install'), onMessage: event('message') },
  downloads: { onChanged: event('download'), search: async () => [downloadItem] },
  storage: { managed: { get: async () => values }, session: { set: async value => statuses.push(value) },
    onChanged: event('changed') },
  alarms: { onAlarm: event('alarm'), create: async () => {} },
  action: { setBadgeText: async () => {}, setTitle: async () => {} },
  webNavigation: { onCommitted: event('navigate'), onHistoryStateUpdated: event('history') },
  webRequest: { onCompleted: event('completed'), onErrorOccurred: event('error') },
  tabs: { onActivated: event('activated'),
    query: async () => [{ url: 'https://portal.example.test/report?x=1' }],
    captureVisibleTab: async () => 'data:image/jpeg;base64,c3ludGhldGljLWpwZWc=' }
};
globalThis.fetch = async (url, options) => {
  if (url.startsWith('data:')) return { ok: true, blob: async () => 'synthetic-jpeg' };
  const parsed = new URL(url);
  const call = { op: parsed.pathname.split('/').at(-1), origin: parsed.origin,
    screenshot: parsed.pathname.includes('/device/screenshots/'),
    pageUrl: parsed.searchParams.get('pageUrl'),
    auth: options.headers.Authorization,
    body: options.body && options.headers['Content-Type'] === 'application/json'
      ? JSON.parse(options.body) : options.body };
  calls.push(call);
  if (call.screenshot && holdScreenshot) {
    await new Promise((resolve, reject) => {
      holdScreenshot.release = resolve;
      options.signal.addEventListener('abort', () => {
        call.aborted = true;
        reject(options.signal.reason);
      }, { once: true });
    });
  }
  if (call.op === 'events' && holdEvent) {
    await new Promise((resolve, reject) => {
      holdEvent.release = resolve;
      options.signal.addEventListener('abort', () => {
        call.aborted = true;
        reject(options.signal.reason);
      }, { once: true });
    });
  }
  return { ok: true, status: call.op === 'heartbeat' ? 204 : 200, json: async () => policy };
};
await import('./worker.js');
assert.deepEqual(hooks.get('completed').filter, { urls: ['<all_urls>'] });
assert.deepEqual(hooks.get('error').filter, { urls: ['<all_urls>'] });
emit('startup');
await until(() => callsTo('heartbeat').length === 1);
await tick();

navigate('https://portal.example.test/report?token=synthetic-query');
navigate('https://search.example.test/results?q=synthetic');
completed();
completed({ statusCode: 404 });
completed({ url: 'https://search.example.test/not-in-manifest', type: 'xmlhttprequest', method: 'POST' });
emit('error', { url: 'https://portal.example.test/failed', type: 'script', method: 'GET',
  error: 'net::ERR_CONNECTION_RESET' });
await until(() => delivered().length === 6);
await new Promise(resolve => setTimeout(resolve, 20));
assert.deepEqual(delivered().map(({ action, result, context }) => [action, result, context]), [
  ['page-opened', 'observed', { pageUrl: 'https://portal.example.test/report?token=synthetic-query' }],
  ['page-opened', 'observed', { pageUrl: 'https://search.example.test/results?q=synthetic' }],
  ['request-completed', 'success', { requestUrl: 'https://portal.example.test/synthetic-path?token=synthetic-query',
    requestStatus: '200', requestType: 'main_frame', requestMethod: 'GET' }],
  ['request-completed', 'failure', { requestUrl: 'https://portal.example.test/synthetic-path?token=synthetic-query',
    requestStatus: '404', requestType: 'main_frame', requestMethod: 'GET' }],
  ['request-completed', 'success', { requestUrl: 'https://search.example.test/not-in-manifest',
    requestStatus: '200', requestType: 'xmlhttprequest', requestMethod: 'POST' }],
  ['request-completed', 'failure', { requestUrl: 'https://portal.example.test/failed',
    requestStatus: 'error', requestType: 'script', requestMethod: 'GET',
    requestError: 'net::ERR_CONNECTION_RESET' }]
]);

const burst = holdEvent = {};
let burstCount = 0;
for (let index = 0; index < 350; index++) {
  completed({ tabId: 1000 + index });
  burstCount++;
}
await until(() => Boolean(burst.release));
assert.equal(callsTo('policy').length, 1);
assert.equal(callsTo('heartbeat').length, 1);
holdEvent = undefined;
burst.release();
await new Promise(resolve => setTimeout(resolve, 100));
await until(() => delivered().length === 107);
assert.ok(callsTo('events').every(call => call.body.events.length <= 25));
assert.equal(callsTo('policy').length, 1);
assert.equal(callsTo('heartbeat').length, 1);
assert.equal(callsTo('policy').length, 1);
assert.equal(callsTo('heartbeat').length, 1);

holdEvent = {};
completed({ tabId: 10 });
completed({ tabId: 11 });
await until(() => Boolean(holdEvent.release));
values = { serverUrl: 'https://dlp-new.example.test', deviceToken: 'b'.repeat(64) };
holdEvent = undefined;
emit('changed', { serverUrl: {}, deviceToken: {} }, 'managed');
await until(() => callsTo('heartbeat').length === 2);
assert.equal(callsTo('events').filter(call => call.aborted).length, 1);
assert.equal(delivered().length, 107);
completed();
await until(() => delivered().length === 108);
assert.equal(callsTo('events').at(-1).origin, values.serverUrl);
assert.equal(callsTo('events').at(-1).auth, `Bearer ${values.deviceToken}`);

policy = { ...policy, enabled: false, version: 4 };
emit('alarm', { name: 'DLPsimple' });
await until(() => callsTo('heartbeat').length === 3);
for (let index = 0; index < 50; index++) completed({ tabId: 100 + index });
await tick();
assert.equal(callsTo('policy').length, 3);
assert.equal(delivered().length, 108);
assert.deepEqual(callsTo('heartbeat').at(-1).body.sourceStatus, { browser: 'disabled' });
assert.equal(statuses.at(-1).status, 'Сбор отключён политикой');

policy = { enabled: true, categories: ['browser', 'screen-events'], version: 5 };
emit('alarm', { name: 'DLPsimple' });
await until(() => callsTo('heartbeat').length === 4);
emit('activated', { windowId: 7 });
await until(() => calls.some(call => call.screenshot));
const shot = calls.find(call => call.screenshot);
assert.equal(shot.origin, values.serverUrl);
assert.equal(shot.auth, `Bearer ${values.deviceToken}`);
assert.equal(shot.pageUrl, 'https://portal.example.test/report?x=1');
assert.equal(shot.body, 'synthetic-jpeg');
const pendingShot = holdScreenshot = {};
emit('activated', { windowId: 7 });
await until(() => Boolean(pendingShot.release));
values = { serverUrl: 'https://dlp-third.example.test', deviceToken: 'c'.repeat(64) };
holdScreenshot = undefined;
emit('changed', { serverUrl: {}, deviceToken: {} }, 'managed');
await until(() => calls.filter(call => call.screenshot).at(-1).aborted === true);
const heartbeatBefore = callsTo('heartbeat').length;
policy = { enabled: true, categories: ['browser', 'messenger'], webCommunicationHosts: ['chat.example.test'], version: 6 };
emit('alarm', { name: 'DLPsimple' });
await until(() => callsTo('heartbeat').length === heartbeatBefore + 1);
let channelConfig;
emit('message', { type: 'dlp-config' }, {}, response => { channelConfig = response; });
assert.deepEqual(channelConfig, { browser: true, messenger: true, hosts: ['chat.example.test'] });
const contentBase = delivered().length;
downloadItem = { id: 5, state: 'complete', finalUrl: 'https://files.example.test/report.pdf', filename: 'C:\\Users\\user1\\Downloads\\report.pdf',
  totalBytes: 1024, mime: 'application/pdf' };
emit('download', { id: 5, state: { current: 'complete' } });
await until(() => delivered().length === contentBase + 1);
emit('message', { type: 'dlp-content', payload: { kind: 'form-submitted', pageUrl: 'https://portal.example.test/form',
  formAction: 'https://portal.example.test/submit', formMethod: 'POST', formFieldCount: '2', formFields: 'email,text' } }, {}, () => {});
emit('message', { type: 'dlp-content', payload: { kind: 'file-uploaded', pageUrl: 'https://portal.example.test/upload',
  fileName: 'report.pdf', fileSize: '1024', mediaType: 'application/pdf' } }, {}, () => {});
emit('message', { type: 'dlp-content', payload: { kind: 'messenger-message', pageUrl: 'https://chat.example.test/room',
  service: 'chat.example.test', direction: 'outgoing', text: 'Синтетическое сообщение', attachmentCount: 1,
  attachmentNames: 'doc.txt' } }, {}, () => {});
emit('message', { type: 'dlp-content', payload: { kind: 'messenger-message', pageUrl: 'https://other.example.test/room',
  service: 'other.example.test', direction: 'outgoing', text: 'Не должно попасть' } }, {}, () => {});
await until(() => delivered().length >= contentBase + 4);
await new Promise(resolve => setTimeout(resolve, 30));
const contentEvents = delivered().slice(contentBase);
assert.deepEqual(contentEvents.map(({ action, category, context }) => [action, category, context]), [
  ['file-downloaded', 'browser', { requestUrl: 'https://files.example.test/report.pdf', fileName: 'report.pdf',
    fileSize: '1024', mediaType: 'application/pdf' }],
  ['form-submitted', 'browser', { pageUrl: 'https://portal.example.test/form',
    formAction: 'https://portal.example.test/submit', formMethod: 'POST', formFieldCount: '2', formFields: 'email,text' }],
  ['file-uploaded', 'browser', { pageUrl: 'https://portal.example.test/upload', fileName: 'report.pdf',
    fileSize: '1024', mediaType: 'application/pdf' }],
  ['messenger-message', 'messenger', { pageUrl: 'https://chat.example.test/room', service: 'chat.example.test',
    direction: 'outgoing', messageText: 'Синтетическое сообщение', attachmentCount: '1', attachmentNames: 'doc.txt' }]
]);
console.log('managed browser request history, downloads, uploads, forms and web messenger capture passed');

// Content script: send-button click and Enter both emit messenger messages, with duplicate suppression.
{
  const vm = await import('node:vm');
  class FakeElement {
    constructor(tag, attrs = {}) {
      this.tagName = tag.toUpperCase();
      this.attrs = attrs;
      this.value = attrs.value || '';
      this.innerText = attrs.text || '';
      this.textContent = this.innerText;
      this.isContentEditable = Boolean(attrs.contenteditable);
      this.disabled = false;
      this.parentElement = null;
      this.previousElementSibling = null;
      this.children = [];
    }
    getAttribute(name) { return this.attrs[name] ?? null; }
    closest(selector) {
      if (selector.includes('button') && this.tagName === 'BUTTON') return this;
      if (selector === 'form' && this.tagName === 'FORM') return this;
      return this.parentElement ? this.parentElement.closest(selector) : null;
    }
    querySelectorAll(selector) {
      const tags = selector.split(',').map(item => item.trim());
      const result = [];
      const visit = node => {
        for (const child of node.children) {
          const matches = tags.some(tag => {
            if (tag === 'textarea') return child.tagName === 'TEXTAREA';
            if (tag === 'input[type="text"]') return child.tagName === 'INPUT' && child.type === 'text';
            if (tag === 'input:not([type])') return child.tagName === 'INPUT' && !child.type;
            if (tag === '[contenteditable="true"]') return child.getAttribute('contenteditable') === 'true';
            return false;
          });
          if (matches) result.push(child);
          visit(child);
        }
      };
      visit(this);
      return result;
    }
    append(child) {
      child.parentElement = this;
      const previous = this.children.at(-1);
      if (previous) child.previousElementSibling = previous;
      this.children.push(child);
      return child;
    }
  }
  const handlers = new Map();
  const sent = [];
  const page = {
    hostname: 'chat.example.test', href: 'https://chat.example.test/room',
    addEventListener(name, handler) { handlers.set(name, handler); }
  };
  const document = {
    activeElement: null,
    addEventListener(name, handler) { handlers.set(name, handler); },
    querySelectorAll() { return []; }
  };
  const form = new FakeElement('form');
  const area = form.append(new FakeElement('textarea'));
  area.value = 'Сообщение кнопкой 0.5.1';
  const button = form.append(new FakeElement('button'));
  const sandbox = {
    Element: FakeElement, document, location: page, setInterval: () => 0, Date, console,
    chrome: {
      runtime: {
        sendMessage(message, callback) {
          if (message.type === 'dlp-config') {
            if (callback) callback({ browser: true, messenger: true, hosts: ['chat.example.test'] });
          } else if (message.type === 'dlp-content') {
            sent.push(message.payload);
          }
        }
      }
    }
  };
  vm.runInNewContext(readFileSync(new URL('./content.js', import.meta.url), 'utf8'), sandbox);
  handlers.get('click')({ target: button });
  handlers.get('click')({ target: button });
  assert.equal(sent.length, 1);
  assert.equal(sent[0].kind, 'messenger-message');
  assert.equal(sent[0].text, 'Сообщение кнопкой 0.5.1');
  area.value = 'Сообщение Enter 0.5.1';
  handlers.get('keydown')({ key: 'Enter', target: area, shiftKey: false, ctrlKey: false, altKey: false, metaKey: false, isComposing: false });
  assert.equal(sent.length, 2);
  assert.equal(sent[1].text, 'Сообщение Enter 0.5.1');
}
console.log('content script button-click and Enter messenger capture passed');
