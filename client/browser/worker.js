import { navigationHost } from './domain.mjs';

const scheduled = [];
let syncing = Promise.resolve();
let state = 'Не настроено';
let settings;
let recent;
let live;
const api = chrome;

async function configuration() {
  const values = await api.storage.managed.get(['serverUrl', 'deviceToken', 'domains']);
  if (!values.serverUrl || !/^[a-f0-9]{64}$/u.test(values.deviceToken ?? '') ||
      !Array.isArray(values.domains) || values.domains.length < 1 || values.domains.length > 200 ||
      !values.domains.every(value => typeof value === 'string' &&
        /^(?=.{1,253}$)[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?$/iu.test(value))) return null;
  const origin = new URL(values.serverUrl);
  const permissions = api.runtime.getManifest().host_permissions;
  if (origin.protocol !== 'https:' || origin.username || origin.password ||
      origin.pathname !== '/' || origin.search || origin.hash ||
      !permissions.includes(`https://${origin.hostname}/*`)) return null;
  return { endpoint: origin.origin, token: values.deviceToken, domains: values.domains };
}

async function request(path, body) {
  const response = await fetch(`${settings.endpoint}/api/v1/device/${path}`, {
    method: body === undefined ? 'GET' : 'POST',
    headers: {
      Authorization: `Bearer ${settings.token}`,
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' })
    },
    body: body === undefined ? undefined : JSON.stringify(body),
    redirect: 'error',
    credentials: 'omit',
    signal: AbortSignal.timeout(6000),
    cache: 'no-store'
  });
  if (!response.ok) throw new Error('DLPsimple rejected the request');
  return response.status === 204 ? undefined : response.json();
}

async function publishState(next, active) {
  state = next;
  await api.action.setBadgeText({ text: active ? 'ИБ' : '' });
  await api.action.setTitle({ title: `DLPsimple — ${state}` });
  await api.storage.session.set({ status: state, server: settings?.endpoint ?? '' });
}

async function send() {
  try {
    const configured = await configuration();
    if (!configured) {
      settings = undefined;
      live = undefined;
      scheduled.length = 0;
      await publishState('Не настроено', false);
      return;
    }
    settings = configured;
    const policy = await request('policy');
    const active = policy.enabled && policy.categories?.includes('browser');
    live = active ? { endpoint: settings.endpoint, token: settings.token, checkedAt: Date.now() } : undefined;
    await publishState(active ? 'Аудит разрешённых доменов включён' : 'Сбор отключён политикой', active);
    if (!active) scheduled.length = 0;
    while (active && scheduled.length > 0) {
      const events = scheduled.filter(event => settings.domains.some(host =>
        host.toLowerCase() === event.context.domain)).slice(0, 25);
      if (!events.length) {
        scheduled.length = 0;
        break;
      }
      await request('events', { events });
      scheduled.splice(0, scheduled.length, ...scheduled.filter(event => !events.includes(event) &&
        settings.domains.some(host => host.toLowerCase() === event.context.domain)));
    }
    await request('heartbeat', {
      version: api.runtime.getManifest().version, policyVersion: policy.version, queueDepth: scheduled.length,
      error: '', sourceStatus: { browser: active ? 'ready' : 'disabled' }
    });
  } catch {
    // Drop browser metadata when policy cannot be checked. Never spool page activity to disk.
    scheduled.length = 0;
    live = undefined;
    await publishState('Сервер аудита недоступен', false);
  }
}

function sync() {
  syncing = syncing.then(send, send);
}

async function observe(url, tabId) {
  try {
    const configured = await configuration();
    if (!configured) return;
    if (!live || configured.endpoint !== live.endpoint || configured.token !== live.token ||
        Date.now() - live.checkedAt > 60_000) {
      sync();
      return;
    }
    const tab = await api.tabs.get(tabId);
    if (!tab.active || tab.incognito || tab.discarded) return;
    const host = navigationHost(url, configured.domains);
    if (host === null || (recent?.tab === tabId && recent.host === host && Date.now() - recent.time < 1500)) return;
    recent = { tab: tabId, host, time: Date.now() };
    if (scheduled.length >= 100) scheduled.shift();
    scheduled.push({
      id: crypto.randomUUID(), occurredAt: new Date().toISOString(), category: 'browser',
      source: 'managed-browser', account: null, session: null, action: 'active-domain', result: 'observed',
      context: { domain: host }
    });
    sync();
  } catch {
    // Browser can close or move a tab before its event is processed.
  }
}

api.webNavigation.onCommitted.addListener(details => {
  if (details.frameId === 0 && details.documentLifecycle === 'active') void observe(details.url, details.tabId);
});
api.tabs.onActivated.addListener(async details => {
  try {
    const tab = await api.tabs.get(details.tabId);
    if (tab.url) await observe(tab.url, details.tabId);
  } catch {
    // No corresponding tab remains.
  }
});
api.alarms.onAlarm.addListener(alarm => { if (alarm.name === 'DLPsimple') sync(); });
api.storage.onChanged.addListener((_entries, area) => { if (area === 'managed') sync(); });
api.runtime.onStartup.addListener(sync);
api.runtime.onInstalled.addListener(() => {
  void api.alarms.create('DLPsimple', { periodInMinutes: 1 });
  sync();
});
