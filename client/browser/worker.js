const api = chrome;
const freshness = 60_000;
const scheduled = [];
let settings;
let epoch = 0;
let checkedAt = -Infinity;
let policyVersion;
let active = false;
let browserActive = false;
let messengerActive = false;
let webCommunicationHosts = [];
let captureTabs = false;
let captureQuality = 60;
let running = false;
let checking = false;
let refreshPending = false;
const pendingRequests = new Set();

async function configuration() {
  const values = await api.storage.managed.get(['serverUrl', 'deviceToken']);
  if (typeof values.serverUrl !== 'string' || typeof values.deviceToken !== 'string' ||
      !/^[a-f0-9]{64}$/u.test(values.deviceToken)) return undefined;
  let origin;
  try { origin = new URL(values.serverUrl); }
  catch { return undefined; }
  if (origin.protocol !== 'https:' || origin.username || origin.password || origin.pathname !== '/' ||
      origin.search || origin.hash) return undefined;
  const permissions = api.runtime.getManifest().host_permissions ?? [];
  if (!permissions.includes('<all_urls>') && !permissions.includes(`https://${origin.hostname}/*`)) return undefined;
  return { endpoint: origin.origin, token: values.deviceToken };
}

async function request(config, path, body) {
  const controller = new AbortController();
  pendingRequests.add(controller);
  const timeout = setTimeout(() => controller.abort(), 6000);
  try {
    const response = await fetch(`${config.endpoint}/api/v1/device/${path}`, {
      method: body === undefined ? 'GET' : 'POST',
      headers: {
        Authorization: `Bearer ${config.token}`,
        ...(body === undefined ? {} : { 'Content-Type': 'application/json' })
      },
      body: body === undefined ? undefined : JSON.stringify(body),
      redirect: 'error', credentials: 'omit', signal: controller.signal, cache: 'no-store'
    });
    if (!response.ok) throw new Error('DLPsimple rejected the request');
    if (response.status !== 204) return await response.json();
  } finally {
    clearTimeout(timeout);
    pendingRequests.delete(controller);
  }
}

async function publishState(status, enabled) {
  await api.action.setBadgeText({ text: enabled ? 'ИБ' : '' });
  await api.action.setTitle({ title: `DLPsimple — ${status}` });
  await api.storage.session.set({ status, server: settings?.endpoint ?? '' });
}

function clearEvents() {
  scheduled.length = 0;
}

async function checkPolicy(generation) {
  const config = await configuration();
  if (generation !== epoch) return;
  if (!config || settings?.endpoint !== config.endpoint || settings.token !== config.token) {
    settings = config;
    active = false;
    browserActive = false;
    messengerActive = false;
    webCommunicationHosts = [];
    policyVersion = undefined;
    clearEvents();
  }
  if (!settings) {
    checkedAt = Date.now();
    captureTabs = false;
    browserActive = false;
    messengerActive = false;
    webCommunicationHosts = [];
    await publishState('Не настроено', false);
    return;
  }
  const policy = await request(settings, 'policy');
  if (generation !== epoch) return;
  if (!Number.isSafeInteger(policy?.version) || !Array.isArray(policy.categories)) throw new Error('Invalid policy');
  const enabled = policy.enabled === true &&
    (policy.categories.includes('browser') || policy.categories.includes('messenger'));
  const nextBrowser = policy.enabled === true && policy.categories.includes('browser');
  const nextMessenger = policy.enabled === true && policy.categories.includes('messenger');
  const hosts = Array.isArray(policy.webCommunicationHosts)
    ? policy.webCommunicationHosts.filter(item => typeof item === 'string' && item.length <= 260)
      .map(item => item.trim().replace(/^\*\./u, '').replace(/\.$/u, '').toLowerCase()).filter(Boolean) : [];
  captureTabs = policy.enabled === true && policy.categories.includes('screen-events');
  captureQuality = Number.isInteger(policy.screenJpegQuality) && policy.screenJpegQuality >= 40 && policy.screenJpegQuality <= 85
    ? policy.screenJpegQuality : 60;
  if (!enabled || policyVersion !== policy.version || enabled !== active || nextBrowser !== browserActive ||
      nextMessenger !== messengerActive || JSON.stringify(hosts) !== JSON.stringify(webCommunicationHosts)) {
    settings = config;
    clearEvents();
  }
  active = enabled;
  browserActive = nextBrowser;
  messengerActive = nextMessenger;
  webCommunicationHosts = hosts;
  policyVersion = policy.version;
  checkedAt = Date.now();
  await publishState(active ? 'Аудит браузера включён' : 'Сбор отключён политикой', active);
  if (generation !== epoch) return;
  await request(settings, 'heartbeat', {
    version: api.runtime.getManifest().version, policyVersion, queueDepth: scheduled.length,
    error: '', sourceStatus: { browser: active ? 'ready' : 'disabled' }
  });
}

async function drain() {
  while (refreshPending || scheduled.length) {
    const generation = epoch;
    try {
      if (refreshPending || Date.now() - checkedAt >= freshness) {
        refreshPending = false;
        checking = true;
        try { await checkPolicy(generation); }
        finally { checking = false; }
      } else if (active) {
        await request(settings, 'events', { events: scheduled.splice(0, 25) });
      } else clearEvents();
    } catch {
      if (generation !== epoch) continue;
      // An unavailable policy disables capture and clears the memory queue.
      active = false;
      browserActive = false;
      messengerActive = false;
      webCommunicationHosts = [];
      captureTabs = false;
      checkedAt = Date.now();
      clearEvents();
      await publishState('Сервер аудита недоступен', false).catch(() => {});
    }
  }
}

function sync() {
  if (running) return;
  running = true;
  void drain().finally(() => {
    running = false;
    if (refreshPending || scheduled.length) sync();
  });
}

function refresh() {
  if (!checking) {
    refreshPending = true;
    sync();
  }
}

function collectionSettings() {
  if (Date.now() - checkedAt >= freshness) {
    refresh();
    return undefined;
  }
  return active ? settings : undefined;
}

function captureSetting() {
  if (Date.now() - checkedAt >= freshness) {
    refresh();
    return undefined;
  }
  return captureTabs ? settings : undefined;
}

async function captureTab(windowId) {
  const config = captureSetting();
  if (!config) return;
  const generation = epoch;
  try {
    const [tab] = await api.tabs.query({ windowId, active: true });
    if (!tab?.url?.startsWith('http')) return;
    const image = await api.tabs.captureVisibleTab(windowId, { format: 'jpeg', quality: captureQuality });
    const bytes = await (await fetch(image)).blob();
    if (generation !== epoch) return;
    const controller = new AbortController();
    pendingRequests.add(controller);
    try {
      const response = await fetch(
        `${config.endpoint}/api/v1/device/screenshots/${crypto.randomUUID()}?pageUrl=${encodeURIComponent(tab.url)}`,
        {
          method: 'POST', redirect: 'error', credentials: 'omit', cache: 'no-store',
          headers: { Authorization: `Bearer ${config.token}`, 'Content-Type': 'image/jpeg' },
          body: bytes, signal: controller.signal
        });
      if (!response.ok) throw new Error('DLPsimple rejected the screenshot');
    } finally {
      pendingRequests.delete(controller);
    }
  } catch {
    // Incognito windows and protected pages stay uncaptured; tab screenshots are best-effort.
  }
}

function recordPage(url) {
  const config = collectionSettings();
  if (!config) return;
  if (scheduled.length >= 100) scheduled.shift();
  scheduled.push({
    id: crypto.randomUUID(), occurredAt: new Date().toISOString(), category: 'browser',
    source: 'managed-browser', account: null, session: null, action: 'page-opened', result: 'observed',
    context: { pageUrl: url }
  });
  sync();
}

function recordRequest(details, failed = false) {
  const config = collectionSettings();
  if (!config) return;
  let parsed;
  try { parsed = new URL(details.url); }
  catch { return; }
  // The extension's own telemetry must not create a self-sustaining event loop.
  if (parsed.origin === config.endpoint && parsed.pathname.startsWith('/api/v1/device/')) return;
  if (scheduled.length >= 100) scheduled.shift();
  const status = failed ? 'error' : String(details.statusCode ?? 'unknown');
  scheduled.push({
    id: crypto.randomUUID(), occurredAt: new Date().toISOString(), category: 'browser',
    source: 'managed-browser', account: null, session: null, action: 'request-completed',
    result: failed || details.statusCode >= 400 ? 'failure' : 'success',
    context: {
      requestUrl: details.url, requestStatus: status, requestType: details.type, requestMethod: details.method,
      ...(failed ? { requestError: details.error } : {})
    }
  });
  sync();
}

function cleanText(value, maximum, multiline = false) {
  if (typeof value !== 'string') return '';
  const cleaned = [...value].filter(character => {
    const code = character.codePointAt(0);
    if (code < 32) return multiline && ['\n', '\r', '\t'].includes(character);
    return code !== 127;
  }).join('').trim();
  return cleaned.slice(0, maximum);
}

function httpUrl(value) {
  if (typeof value !== 'string' || value.length > 2048) return undefined;
  try {
    const parsed = new URL(value);
    return ['http:', 'https:'].includes(parsed.protocol) ? parsed : undefined;
  } catch { return undefined; }
}

function hostMatches(host) {
  const target = host.replace(/\.$/u, '').toLowerCase();
  return webCommunicationHosts.some(entry => {
    const suffix = entry.replace(/^\*\./u, '').replace(/\.$/u, '').toLowerCase();
    return suffix.length > 0 && (target === suffix || target.endsWith('.' + suffix));
  });
}

function enqueueEvent(action, category, context, result = 'observed') {
  if (scheduled.length >= 100) scheduled.shift();
  scheduled.push({
    id: crypto.randomUUID(), occurredAt: new Date().toISOString(), category,
    source: 'managed-browser', account: null, session: null, action, result, context
  });
  sync();
}

async function recordDownload(id) {
  const config = collectionSettings();
  if (!config || !browserActive || !api.downloads?.search) return;
  let item;
  try { [item] = await api.downloads.search({ id }); }
  catch { return; }
  if (!item || item.state !== 'complete') return;
  const url = item.finalUrl || item.url;
  const parsed = httpUrl(url);
  if (!parsed) return;
  if (parsed.origin === config.endpoint && parsed.pathname.startsWith('/api/v1/device/')) return;
  const fileName = cleanText(String(item.filename ?? '').split(/[\\/]/u).pop(), 200);
  if (!fileName) return;
  const context = { requestUrl: url, fileName };
  const fileSize = Number.isFinite(item.totalBytes) && item.totalBytes > 0
    ? item.totalBytes : Number.isFinite(item.fileSize) && item.fileSize > 0 ? item.fileSize : 0;
  if (fileSize > 0) context.fileSize = String(Math.min(Math.floor(fileSize), 1e15));
  if (typeof item.mime === 'string' && /^[A-Za-z0-9][A-Za-z0-9.+-]*\/[A-Za-z0-9][A-Za-z0-9.+-]*$/u.test(item.mime))
    context.mediaType = item.mime.slice(0, 128);
  enqueueEvent('file-downloaded', 'browser', context);
}

function handleContent(payload) {
  const config = collectionSettings();
  if (!config || !payload || typeof payload !== 'object') return;
  const page = httpUrl(payload.pageUrl);
  if (!page || (page.origin === config.endpoint && page.pathname.startsWith('/api/v1/device/'))) return;
  if (payload.kind === 'file-uploaded' && browserActive) {
    const fileName = cleanText(payload.fileName, 200);
    if (!fileName) return;
    const context = { pageUrl: payload.pageUrl, fileName };
    if (/^[0-9]{1,16}$/u.test(String(payload.fileSize ?? ''))) context.fileSize = String(payload.fileSize);
    if (typeof payload.mediaType === 'string' && /^[A-Za-z0-9][A-Za-z0-9.+-]*\/[A-Za-z0-9][A-Za-z0-9.+-]*$/u.test(payload.mediaType))
      context.mediaType = payload.mediaType.slice(0, 128);
    enqueueEvent('file-uploaded', 'browser', context);
  } else if (payload.kind === 'form-submitted' && browserActive) {
    const action = httpUrl(payload.formAction);
    if (!action) return;
    const count = Number(payload.formFieldCount);
    if (!Number.isInteger(count) || count < 0 || count > 500) return;
    const context = {
      pageUrl: payload.pageUrl, formAction: action.href,
      formMethod: payload.formMethod === 'POST' ? 'POST' : 'GET', formFieldCount: String(count)
    };
    if (typeof payload.formFields === 'string' && /^[a-z,]{1,300}$/u.test(payload.formFields))
      context.formFields = payload.formFields;
    enqueueEvent('form-submitted', 'browser', context);
  } else if (payload.kind === 'messenger-message' && messengerActive) {
    const host = page.hostname.toLowerCase();
    if (!hostMatches(host)) return;
    const messageText = cleanText(payload.text, 4000, true);
    if (!messageText) return;
    const context = { pageUrl: payload.pageUrl, service: host, direction: 'outgoing', messageText };
    const attachments = Number(payload.attachmentCount);
    if (Number.isInteger(attachments) && attachments > 0 && attachments <= 100) {
      context.attachmentCount = String(attachments);
      const names = cleanText(payload.attachmentNames, 1000);
      if (names) context.attachmentNames = names;
    }
    enqueueEvent('messenger-message', 'messenger', context);
  }
}

if (api.downloads?.onChanged) {
  api.downloads.onChanged.addListener(delta => {
    if (delta?.state?.current === 'complete') void recordDownload(delta.id);
  });
}
if (api.runtime.onMessage?.addListener) {
  api.runtime.onMessage.addListener((message, sender, sendResponse) => {
    if (message?.type === 'dlp-config') {
      sendResponse({ browser: browserActive, messenger: messengerActive, hosts: webCommunicationHosts });
      return;
    }
    if (message?.type === 'dlp-content') handleContent(message.payload);
  });
}

api.webNavigation.onCommitted.addListener(details => {
  if (details.frameId === 0 && details.documentLifecycle === 'active') recordPage(details.url);
});
api.webNavigation.onHistoryStateUpdated.addListener(details => {
  if (details.frameId === 0 && details.documentLifecycle === 'active') recordPage(details.url);
});
api.webRequest.onCompleted.addListener(details => recordRequest(details), { urls: ['<all_urls>'] });
api.webRequest.onErrorOccurred.addListener(details => recordRequest(details, true), { urls: ['<all_urls>'] });
api.tabs.onActivated.addListener(active => void captureTab(active.windowId));
api.alarms.onAlarm.addListener(alarm => { if (alarm.name === 'DLPsimple') refresh(); });
api.storage.onChanged.addListener((entries, area) => {
  if (area !== 'managed' || !['serverUrl', 'deviceToken'].some(key => Object.hasOwn(entries, key))) return;
  epoch++;
  active = false;
  captureTabs = false;
  checkedAt = -Infinity;
  settings = undefined;
  policyVersion = undefined;
  clearEvents();
  for (const controller of pendingRequests) controller.abort();
  refreshPending = true;
  sync();
});
api.runtime.onStartup.addListener(refresh);
api.runtime.onInstalled.addListener(() => {
  void api.alarms.create('DLPsimple', { periodInMinutes: 1 });
  refresh();
});
