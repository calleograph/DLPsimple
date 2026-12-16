const api = chrome;
const freshness = 60_000;
const scheduled = [];
let settings;
let epoch = 0;
let checkedAt = -Infinity;
let policyVersion;
let active = false;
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
    policyVersion = undefined;
    clearEvents();
  }
  if (!settings) {
    checkedAt = Date.now();
    captureTabs = false;
    await publishState('Не настроено', false);
    return;
  }
  const policy = await request(settings, 'policy');
  if (generation !== epoch) return;
  if (!Number.isSafeInteger(policy?.version) || !Array.isArray(policy.categories)) throw new Error('Invalid policy');
  const enabled = policy.enabled === true && policy.categories.includes('browser');
  captureTabs = policy.enabled === true && policy.categories.includes('screen-events');
  captureQuality = Number.isInteger(policy.screenJpegQuality) && policy.screenJpegQuality >= 40 && policy.screenJpegQuality <= 85
    ? policy.screenJpegQuality : 60;
  if (!enabled || policyVersion !== policy.version || enabled !== active) {
    settings = config;
    clearEvents();
  }
  active = enabled;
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
