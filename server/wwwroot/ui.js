export const root = document.querySelector('#app');

const icons = {
  summary: 'M3 3v18h18M8 16v-5M13 16V5M18 16V8',
  overview: 'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
  devices: 'M3 4h18v13H3z M8 21h8 M12 17v4',
  events: 'M3 5h4 M3 12h4 M3 19h4 M11 5h10 M11 12h10 M11 19h10',
  cases: 'M3 7h7l2 2h9v10H3z M3 7V5h7l2 2h7',
  policies: 'M12 22c5-2.8 8-6 8-11V5l-8-3-8 3v6c0 5 3 8.2 8 11z M9 12l2 2 4-4',
  diagnostics: 'M3 12h4l3-6 4 12 3-6h4',
  audit: 'M7 3h10v3h3v15H4V6h3z M7 6h10 M8 11h8 M8 16h8',
  users: 'M8 11a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M2 20v-2a4 4 0 0 1 4-4h4a4 4 0 0 1 4 4v2 M16 5a3 3 0 1 1 0 6 M18 14a4 4 0 0 1 4 4v2',
  releases: 'M3 14v6h18v-6 M12 3v12 M8 11l4 4 4-4',
  software: 'M3 4h18v16H3z M3 9h18 M7 6.5h1 M10 6.5h1 M8 14l2 2 4-4',
  settings: 'M3 6h18 M3 12h18 M3 18h18 M8 4v4 M16 10v4 M10 16v4',
  search: 'M11 18a7 7 0 1 0 0-14 7 7 0 0 0 0 14z M16 16l5 5',
  moon: 'M21 13A9 9 0 1 1 11 3a7 7 0 0 0 10 10z',
  sun: 'M12 16a4 4 0 1 0 0-8 4 4 0 0 0 0 8z M12 2v2 M12 20v2 M2 12h2 M20 12h2 M5 5l1 1 M18 18l1 1 M5 19l1-1 M18 6l1-1',
  exit: 'M10 4H4v16h6 M9 12h12 M17 8l4 4-4 4',
  plus: 'M12 5v14 M5 12h14',
  arrow: 'M5 12h14 M13 6l6 6-6 6',
  back: 'M19 12H5 M11 6l-6 6 6 6',
  refresh: 'M20 6v5h-5 M20 11a8 8 0 1 0-2 7',
  menu: 'M4 6h16 M4 12h16 M4 18h16',
  document: 'M6 3h8l4 4v14H6z M14 3v5h4 M9 13h6 M9 17h6',
  external: 'M13 4h7v7 M20 4l-9 9 M17 13v7H4V7h7',
  lock: 'M5 10h14v11H5z M8 10V7a4 4 0 0 1 8 0v3 M12 14v3',
  incidents: 'M12 3l10 17H2L12 3z M12 9v4 M12 16v.2',
  rules: 'M6 4v16 M18 4v16 M3 9h6 M15 15h6 M11 7l2 5-2 5',
  sources: 'M3 5h6v5H3z M15 14h6v5h-6z M6 10v6h9 M18 14V8h-6',
  integrations: 'M10 14l4-4 M8 16l-2 2a3 3 0 0 1-4-4l4-4a3 3 0 0 1 4 0 M16 8l2-2a3 3 0 0 1 4 4l-4 4a3 3 0 0 1-4 0',
  operations: 'M3 4h18v6H3z M3 14h18v6H3z M7 7h3 M7 17h3 M17 7h1 M17 17h1',
  check: 'M5 12l4 4 10-10',
  upload: 'M3 15v5h18v-5 M12 15V3 M8 7l4-4 4 4',
  monitor: 'M3 4h18v12H3z M8 20h8 M12 16v4',
  keyboard: 'M3 6h18v12H3z M6 10h.01 M10 10h.01 M14 10h.01 M18 10h.01 M7 14h10',
  browser: 'M3 5h18v14H3z M3 9h18 M7 7h.01 M10 7h.01',
  image: 'M3 5h18v14H3z M8.5 11.5a1.5 1.5 0 1 0 0-3 1.5 1.5 0 0 0 0 3z M21 15l-4.5-4.5L8 19',
  images: 'M3 7h14v12H3z M7 4h14v12 M6.5 15l3-3 2.5 2.5 2-2 3 3',
  trash: 'M4 7h16 M9 7V4h6v3 M6 7l1 13h10l1-13 M10 11v6 M14 11v6',
  density: 'M4 5h16 M7 10h10 M4 15h16 M7 20h10',
  calendar: 'M4 6h16v14H4z M4 10h16 M8 3v4 M16 3v4',
  chip: 'M7 7h10v10H7z M9 3v4 M15 3v4 M9 17v4 M15 17v4 M3 9h4 M3 15h4 M17 9h4 M17 15h4',
  history: 'M4 12a8 8 0 1 0 2.3-5.6 M4 4v4h4 M12 7v5l3 2',
  reports: 'M4 4h16v16H4z M8 9h8 M8 13h8 M8 17h5',
  notifications: 'M6 17h12l-1-2V10a5 5 0 0 0-10 0v5z M10 20h4 M12 3v2',
  retention: 'M4 7h16v13H4z M4 7l2-3h12l2 3 M9 12h6',
  'asset-groups': 'M12 3l9 5-9 5-9-5z M3 12l9 5 9-5 M3 16l9 5 9-5',
  more: 'M5 12h.01 M12 12h.01 M19 12h.01',
  'zoom-in': 'M11 18a7 7 0 1 0 0-14 7 7 0 0 0 0 14z M16 16l5 5 M11 8v6 M8 11h6',
  'zoom-out': 'M11 18a7 7 0 1 0 0-14 7 7 0 0 0 0 14z M16 16l5 5 M8 11h6',
  expand: 'M8 3H3v5 M16 3h5v5 M8 21H3v-5 M16 21h5v-5',
  collapse: 'M3 8h5V3 M21 8h-5V3 M3 16h5v5 M21 16h-5v5',
};

export function icon(name, size = 20) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  for (const [key, val] of Object.entries({ viewBox: '0 0 24 24', width: size, height: size,
    fill: 'none', stroke: 'currentColor', 'stroke-width': '1.65', 'stroke-linecap': 'round',
    'stroke-linejoin': 'round', 'aria-hidden': 'true', focusable: 'false' })) svg.setAttribute(key, val);
  const path = document.createElementNS(svg.namespaceURI, 'path');
  path.setAttribute('d', icons[name] || icons.document);
  svg.append(path);
  return svg;
}

export function h(tag, props = {}, ...items) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (value === undefined || value === null || value === false) continue;
    if (key === 'class') node.className = value;
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (value === true) node.setAttribute(key, '');
    else node.setAttribute(key, value);
  }
  for (const child of items.flat(Infinity)) {
    if (child instanceof Node) node.append(child);
    else if (typeof child === 'string' || typeof child === 'number') node.append(String(child));
  }
  return node;
}

export function fill(node, ...items) {
  node.replaceChildren(...items.flat(Infinity).filter(child => child instanceof Node ||
    typeof child === 'string' || typeof child === 'number'));
  return node;
}

export const apiPath = (path) => `/api/v1${path}`;
export const id = (value) => encodeURIComponent(value);
export const list = (value) => Array.isArray(value) ? value : [];
export const val = (value) => value === undefined || value === null || value === '' ? '—'
  : typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean' ? value : '—';
export const mono = (value) => h('code', {}, val(value));
const timestamp = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'short', timeStyle: 'medium' });
export const date = (value) => {
  const parsed = value && new Date(value);
  return parsed && !Number.isNaN(parsed.valueOf()) ? timestamp.format(parsed) : '—';
};
export const inputTime = (value) => {
  const parsed = value ? new Date(value) : new Date();
  return new Date(parsed.valueOf() - parsed.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
};
export const isoTime = (value) => value ? new Date(value).toISOString() : undefined;
export const roleNames = { admin: 'Администратор', analyst: 'Аналитик ИБ', owner: 'Владелец' };
export const severityNames = { low: 'Низкая', medium: 'Средняя', high: 'Высокая', critical: 'Критическая' };
export const statusNames = { open: 'Открыто', review: 'На рассмотрении', closed: 'Закрыто' };

export async function api(path, { method = 'GET', body, binary = false } = {}) {
  const headers = { Accept: binary ? 'application/octet-stream' : 'application/json' };
  if (method !== 'GET') headers['X-DLP-Request'] = '1';
  if (body && !(body instanceof FormData)) {
    headers['Content-Type'] = 'application/json';
    body = JSON.stringify(body);
  }
  const response = await fetch(apiPath(path), { method, headers, body, credentials: 'same-origin', cache: 'no-store' });
  if (response.status === 204) return null;
  if (response.ok && binary) return response.blob();
  const payload = (response.headers.get('content-type') || '').includes('json') ? await response.json() : null;
  if (!response.ok) {
    const descriptions = {
      400: 'Проверьте введённые данные.', 401: 'Проверьте учётные данные или войдите снова.',
      403: 'У вашей учётной записи нет доступа к этой операции.', 404: 'Запись больше недоступна.',
      409: 'Запись изменилась или уже существует. Обновите раздел и проверьте данные.',
      413: 'Размер файла превышает допустимый предел.', 422: 'Введённые данные не прошли проверку.',
      429: 'Слишком много попыток. Попробуйте позже.',
    };
    const details = payload?.detail || Object.values(payload?.errors || {}).flat().join(' ') || payload?.title;
    const localized = typeof payload?.detail === 'string' && /[А-Яа-яЁё]/.test(payload.detail) && response.status < 500;
    const error = new Error(localized ? payload.detail : descriptions[response.status] || 'Сервер не смог завершить операцию. Попробуйте снова.');
    error.status = response.status;
    error.requestId = payload?.requestId;
    if (details && !localized) error.detail = details;
    throw error;
  }
  return payload;
}

export function button(text, { tone = '', symbol, onclick, type = 'button', title, disabled } = {}) {
  return h('button', { type, class: `button${tone ? ` ${tone}` : ''}`, onclick, title, disabled }, symbol && icon(symbol, 17), text);
}

export function link(text, href, { tone = '', symbol, download } = {}) {
  return h('a', { href, class: `button${tone ? ` ${tone}` : ''}`, download }, symbol && icon(symbol, 17), text);
}

export function title(heading, description, ...actions) {
  return h('header', { class: 'page-header' }, h('div', {}, h('h1', { tabindex: '-1' }, heading),
    description && h('p', {}, description)), actions.length ? h('div', { class: 'actions' }, actions) : null);
}

export function panel(heading, content, action) {
  return h('section', { class: 'panel' }, h('header', { class: 'panel-header' }, h('h2', {}, heading), action), content);
}

const orderText = new Intl.Collator('ru', { numeric: true, sensitivity: 'base' });

function cellText(value) {
  if (value instanceof Element) {
    if (value.matches('input,button,form,details,select,textarea,svg,[hidden],[aria-hidden=true],.device-mobile-meta')) return '';
    return Array.from(value.childNodes, cellText).filter(Boolean).join(' ');
  }
  return value instanceof Node ? value.textContent.trim() : String(value ?? '');
}

function sortKey(text) {
  const match = /^(\d\d)\.(\d\d)\.(\d{4}),? (\d\d:\d\d:\d\d)$/.exec(text);
  if (match) return [match[3], match[2], match[1], match[4]].join('-');
  return /^\d[\d\s]*$/.test(text) ? text.replace(/\s/g, '') : text;
}

export function reportControl(section, caption, labels, snapshot, exportUrl, note) {
  const feedback = h('small', { role: 'status' });
  const download = button('Отчёт HTML', { symbol: 'document', onclick: async () => {
    download.disabled = true;
    feedback.textContent = '';
    try {
      const rows = exportUrl ? snapshot(await api(exportUrl, { method: 'POST' })) : snapshot();
      if (!exportUrl) await api('/admin-reports/' + section, { method: 'POST' });
      const now = new Date();
      const doc = document.implementation.createHTMLDocument(caption);
      doc.documentElement.lang = 'ru';
      doc.head.prepend(h('meta', { charset: 'utf-8' }), h('meta', { name: 'viewport', content: 'width=device-width, initial-scale=1' }),
        h('meta', { 'http-equiv': 'Content-Security-Policy', content: "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'" }));
      doc.head.append(h('style', {}, `
        :root{color-scheme:light dark;--bg:#edf4ff;--ink:#13284a;--card:#ffffffdb;--line:#c8d8ec;--accent:#2458ac}
        @media(prefers-color-scheme:dark){:root{--bg:#101c32;--ink:#edf5ff;--card:#192c49ed;--line:#415875;--accent:#9dcaff}}
        body{margin:0;padding:4vw;background:linear-gradient(125deg,#5689ff18,transparent 65%),var(--bg);color:var(--ink);font:15px/1.5 system-ui,sans-serif}
        main{max-width:1280px;margin:auto}strong{color:var(--accent)}h1{line-height:1.2;margin:.4em 0}
        section{overflow:auto;border:1px solid var(--line);border-radius:18px;background:var(--card);box-shadow:0 12px 40px #1839650f}
        table{width:100%;border-collapse:collapse;text-align:left}td,th{padding:12px;min-width:8rem;overflow-wrap:anywhere;vertical-align:top}
        th{background:#658fee16}td{border-top:1px solid var(--line)}tr{break-inside:avoid}
        @media print{body{padding:0;background:white;color:black}section{overflow:visible;box-shadow:none;background:white}td,th{min-width:0;padding:5px;font-size:9pt}table{table-layout:fixed}}
      `));
      doc.body.append(h('main', {}, h('strong', {}, 'DLPsimple · Отчёты'), h('h1', {}, caption),
        h('p', {}, date(now), ' · ', Intl.DateTimeFormat().resolvedOptions().timeZone, ' · Строк: ', rows.length),
        note && h('p', {}, note),
        h('section', {}, h('table', {}, h('thead', {}, h('tr', {}, labels.map(label => h('th', {}, label)))),
          h('tbody', {}, rows.map(row => h('tr', {}, row.map(text => h('td', {}, text))))))),
        h('p', {}, 'Текущая выборка · Для внутреннего использования')));
      const url = URL.createObjectURL(new Blob(['<!doctype html>', doc.documentElement.outerHTML], { type: 'text/html;charset=utf-8' }));
      h('a', { href: url, download: 'DLPsimple-' + section + '-' + now.toISOString().slice(0,10) + '.html' }).click();
      setTimeout(() => URL.revokeObjectURL(url), 30000);
    } catch (error) { feedback.textContent = error.message; }
    finally { download.disabled = false; }
  } });
  return h('div', { class: 'actions' }, download, feedback);
}

export function table(caption, heads, rows, emptyMessage, { report, columns = [], sortable = true, serverSort, exportUrl, exportRows, reportNote } = {}) {
  if (!rows.length) return h('p', { class: 'empty' }, emptyMessage);
  const headers = heads.map(label => h('th', { scope: 'col', role: 'columnheader' }, label));
  const body = h('tbody', { role: 'rowgroup' }, rows.map(row => h('tr', { role: 'row' }, row.map((cell, index) =>
    h('td', { role: 'cell' }, [h('span', { class: 'table-cell-label', 'aria-hidden': 'true' },
      typeof heads[index] === 'string' ? heads[index] : ''), h('div', { class: 'table-cell-value' }, cell)])))));
  const scroll = h('div', { class: 'table-scroll table-responsive', role: 'region',
    'aria-label': caption, tabindex: '0' }, h('table', { role: 'table' }, h('caption', { class: 'sr-only' }, caption),
    h('thead', { role: 'rowgroup' }, h('tr', { role: 'row' }, headers)), body));
  if (!report) return scroll;
  if (sortable) for (const index of columns) {
    const th = headers[index];
    if (serverSort?.index === index) th.setAttribute('aria-sort', serverSort.descending ? 'descending' : 'ascending');
    const control = h('button', { type: 'button', class: 'column-sort', onclick: () => {
      const ascending = th.getAttribute('aria-sort') !== 'ascending';
      if (serverSort) return serverSort.change(index, !ascending);
      for (const header of headers) header.removeAttribute('aria-sort');
      th.setAttribute('aria-sort', ascending ? 'ascending' : 'descending');
      const pairs = Array.from(body.rows, row => [row, sortKey(cellText(row.cells[index]))]);
      pairs.sort(([,a], [,b]) => (ascending ? 1 : -1) * orderText.compare(a,b));
      body.append(...pairs.map(([row]) => row));
    } }, heads[index]);
    th.replaceChildren(control);
  }
  const exportButton = reportControl(report, caption, columns.map(i => heads[i]),
    exportRows || (() => Array.from(body.rows, row => columns.map(i => cellText(row.cells[i])))), exportUrl, reportNote);
  return h('div', {}, h('div', { class: 'actions report-tools' }, exportButton,
    h('small', { class: 'subtle' }, exportUrl ? 'Полная выборка на момент выгрузки' : serverSort ? 'Сортировка всей выборки · Отчёт по текущей странице' : sortable ? 'Сортировка и отчёт по текущей странице' : 'По текущей странице')), scroll);
}

export function field(label, name, options = {}) {
  const { type = 'text', value, choices, hint, ...attrs } = options;
  const controlId = `field-${name}-${crypto.randomUUID?.() || Math.random().toString(36).slice(2)}`;
  let control;
  if (choices) {
    control = h('select', { name, ...attrs }, Object.entries(choices).map(([key, text]) =>
      h('option', { value: key, selected: key === String(value ?? '') }, text)));
  } else if (type === 'textarea') {
    control = h('textarea', { name, ...attrs }, value);
  } else {
    control = h('input', { name, type, value, ...attrs });
  }
  control.id = controlId;
  const hintId = `${controlId}-hint`;
  if (hint) control.setAttribute('aria-describedby', hintId);
  return h('div', { class: 'field' }, h('label', { for: controlId }, label), control,
    hint && h('small', { id: hintId }, hint));
}

export function form(fields, submitLabel, submit, { compact = false } = {}) {
  const message = h('div', { class: 'form-message', role: 'status' });
  const submitButton = button(submitLabel, { type: 'submit', tone: 'primary' });
  return h('form', { class: compact ? 'form compact-form' : 'form', onsubmit: async (event) => {
    event.preventDefault();
    if (submitButton.disabled) return;
    submitButton.disabled = true;
    submitButton.setAttribute('aria-busy', 'true');
    message.replaceChildren();
    try {
      await submit(new FormData(event.currentTarget), message);
    } catch (error) {
      message.append(errorMessage(error));
    } finally {
      submitButton.disabled = false;
      submitButton.removeAttribute('aria-busy');
    }
  } }, fields, h('div', { class: 'actions form-actions' }, submitButton), message);
}

export function errorMessage(error) {
  const description = error instanceof TypeError ? 'Сервер недоступен. Проверьте соединение и повторите попытку.' : error.message;
  return h('div', { class: 'notice error', role: 'alert' }, h('p', {}, description),
    error.detail && h('details', {}, h('summary', {}, 'Ответ сервера'), h('p', {}, error.detail)),
    error.requestId && h('p', {}, 'Идентификатор запроса ', mono(error.requestId)));
}

export function listDetails(pairs) {
  const display = (value) => value instanceof Node ? value
    : value === undefined || value === null || value === '' ? '—'
    : typeof value === 'object' ? '—' : value;
  return h('dl', { class: 'key-values' }, pairs.map(([key, value]) => h('div', {}, h('dt', {}, key), h('dd', {}, display(value)))));
}

export function pill(label, tone = 'neutral') {
  return h('span', { class: `pill ${tone}` }, h('span', { 'aria-hidden': 'true' }), label);
}

export function metadata(value) {
  return typeof value === 'object' && value !== null
    ? h('pre', { class: 'metadata' }, JSON.stringify(value, null, 2))
    : h('p', { class: 'text-block' }, val(value));
}

export function safeDownload(href) {
  if (!href) return null;
  try {
    const parsed = new URL(href, location.origin);
    return parsed.origin === location.origin && ['http:', 'https:'].includes(parsed.protocol) ? parsed.pathname + parsed.search : null;
  } catch { return null; }
}

export function disclosure(label, content, { open = false } = {}) {
  return h('details', { class: 'disclosure', open }, h('summary', {}, label), h('div', { class: 'disclosure-body' }, content));
}

export async function copy(value, target) {
  try {
    await navigator.clipboard.writeText(value);
    target.textContent = 'Скопировано.';
  } catch {
    target.textContent = 'Выделите значение и скопируйте его с клавиатуры.';
  }
}

export function mfaKey(details, onDone) {
  const response = h('small', { role: 'status' });
  return h('section', { class: 'mfa-key' }, h('h2', {}, 'Настройте двухфакторную защиту'),
    details.username && h('p', {}, 'Учётная запись ', h('strong', {}, details.username)),
    h('p', {}, 'Добавьте ключ в приложение-аутентификатор. После закрытия значение больше не отображается.'),
    h('p', { class: 'mfa-value' }, mono(details.totpSecret)),
    h('div', { class: 'actions' }, button('Скопировать ключ', { onclick: () => copy(details.totpSecret, response) }),
      button('Ключ сохранён', { tone: 'primary', onclick: onDone })), response);
}

export async function confirmAction(question, description, actionLabel, tone = 'danger') {
  return new Promise((resolve) => {
    const headingId = 'confirm-heading';
    const dialog = h('dialog', { class: 'dialog', 'aria-labelledby': headingId },
      h('form', { method: 'dialog' }, h('h2', { id: headingId }, question), h('p', {}, description),
        h('div', { class: 'actions' }, h('button', { class: 'button', value: 'cancel', autofocus: true }, 'Отмена'),
          h('button', { class: 'button ' + tone, value: 'confirm' }, actionLabel))));
    dialog.addEventListener('close', () => {
      const confirmed = dialog.returnValue === 'confirm';
      dialog.remove();
      resolve(confirmed);
    }, { once: true });
    document.body.append(dialog);
    dialog.showModal();
  });
}

const sidPattern = /^S-1-[0-9]+(?:-[0-9]+)+$/i;
export function accountDisplay(item) {
  if (!item) return '';
  const named = typeof item.accountName === 'string' ? item.accountName.trim() : '';
  if (named) return named;
  const account = typeof item.account === 'string' ? item.account.trim() : '';
  if (account && !sidPattern.test(account)) return account;
  const directory = typeof item.directoryName === 'string' ? item.directoryName.trim() : '';
  if (directory) return directory;
  return typeof item.configuredAccount === 'string' ? item.configuredAccount.trim() : '';
}
export const personLabel = (item, fallback = 'Пользователь не определён') => accountDisplay(item) || fallback;

const applicationNames = {
  'explorer.exe': 'Проводник', 'taskmgr.exe': 'Диспетчер задач', 'notepad.exe': 'Блокнот',
  'winword.exe': 'Microsoft Word', 'word.exe': 'Microsoft Word', 'excel.exe': 'Microsoft Excel',
  'powerpnt.exe': 'Microsoft PowerPoint', 'outlook.exe': 'Microsoft Outlook', 'chrome.exe': 'Google Chrome',
  'msedge.exe': 'Microsoft Edge', 'firefox.exe': 'Mozilla Firefox', 'yandex.exe': 'Яндекс Браузер',
  'browser.exe': 'Яндекс Браузер', 'cmd.exe': 'Командная строка', 'powershell.exe': 'PowerShell',
  'pwsh.exe': 'PowerShell', 'code.exe': 'Visual Studio Code', 'telegram.exe': 'Telegram',
};
export function applicationLabel(value) {
  const raw = String(value || '').trim();
  if (!raw) return 'Приложение не указано';
  const friendly = applicationNames[raw.toLowerCase()];
  return friendly ? `${friendly} (${raw})` : raw;
}


export function eventThumb(event, { canReadScreenshots = false, userName = '', compact = false } = {}) {
  const screenshotId = event?.context?.screenshotId;
  if (!canReadScreenshots || !screenshotId || !event.deviceId) return null;
  const src = apiPath(`/fleet/devices/${id(event.deviceId)}/screenshots/${id(screenshotId)}`);
  const image = h('img', { src, alt: '', loading: 'lazy', decoding: 'async' });
  const control = h('button', { type: 'button', class: `event-thumb${compact ? ' is-compact' : ''}`,
    title: 'Открыть снимок экрана', 'aria-label': 'Открыть снимок экрана',
    onclick: eventClick => { eventClick.stopPropagation(); openScreenshotDialog({ src,
      deviceId: event.deviceId, screenshotId,
      deviceName: event.eventHostname || event.deliveryHostname || event.hostname || '', userName,
      occurredAt: event.occurredAt }); } }, image);
  image.addEventListener('error', () => {
    control.classList.add('is-failed');
    control.replaceChildren(icon('image', compact ? 14 : 18));
    control.disabled = true;
    control.title = 'Снимок недоступен';
  });
  return control;
}

const shotAxisTime = new Intl.DateTimeFormat('ru-RU', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' });
const shotSlideTime = new Intl.DateTimeFormat('ru-RU', { hour: '2-digit', minute: '2-digit' });

function shotFormat(value, formatter) {
  const parsed = value ? new Date(value) : null;
  return parsed && !Number.isNaN(parsed.valueOf()) ? formatter.format(parsed) : '—';
}

export function openScreenshotDialog({ src, deviceId = '', screenshotId = '', deviceName = '', userName = '', occurredAt, alt = '' }) {
  const initialItem = { id: screenshotId || '', occurredAt: occurredAt || null, accountName: userName || '', account: '' };
  let items = [initialItem];
  let currentIndex = 0;
  let current = initialItem;
  let zoom = 1;
  let naturalWidth = 0;
  let naturalHeight = 0;
  let desiredSrc = src;
  let expanded = false;
  let closed = false;
  let dragging = null;
  let stripWindow = { start: -1, end: -1 };
  let fullscreenGuardUntil = 0;

  const viewport = h('div', {
    class: 'ws-lightbox-viewport', tabindex: '0', role: 'region',
    'aria-label': 'Область просмотра снимка: колесо мыши — масштаб, перетаскивание — перемещение',
  });
  const image = h('img', {
    class: 'ws-lightbox-img', src, draggable: 'false',
    alt: alt || `Снимок экрана${occurredAt ? ' за ' + date(occurredAt) : ''}`,
  });
  const stage = h('div', { class: 'ws-lightbox-stage' }, image);
  const status = h('div', { class: 'ws-lightbox-status', role: 'status' });
  viewport.append(stage);

  const subtitle = h('p', { class: 'ws-dialog-sub' });
  const prevButton = h('button', { type: 'button', class: 'icon-button', title: 'Предыдущий снимок (←)',
    'aria-label': 'Предыдущий снимок', onclick: () => selectIndex(currentIndex - 1) }, icon('back', 18));
  const nextButton = h('button', { type: 'button', class: 'icon-button', title: 'Следующий снимок (→)',
    'aria-label': 'Следующий снимок', onclick: () => selectIndex(currentIndex + 1) }, icon('arrow', 18));
  const zoomOutButton = h('button', { type: 'button', class: 'icon-button', title: 'Уменьшить (не меньше исходного размера)',
    'aria-label': 'Уменьшить снимок', onclick: () => setZoom(zoom / 1.25) }, icon('zoom-out', 18));
  const zoomResetButton = h('button', { type: 'button', class: 'button quiet ws-lightbox-zoom-value',
    title: 'Вернуть исходный масштаб (снимок целиком)', 'aria-label': 'Вернуть исходный масштаб',
    onclick: () => setZoom(1) }, '100%');
  const zoomInButton = h('button', { type: 'button', class: 'icon-button', title: 'Увеличить',
    'aria-label': 'Увеличить снимок', onclick: () => setZoom(zoom * 1.25) }, icon('zoom-in', 18));
  const fullscreenLabel = h('span', { class: 'ws-lightbox-fs-label' }, 'Во весь экран');
  const fullscreenButton = h('button', { type: 'button', class: 'button quiet', title: 'Открыть на весь экран',
    'aria-label': 'Открыть на весь экран', 'aria-pressed': 'false', onclick: () => void toggleFullscreen() },
    icon('expand', 17), fullscreenLabel);
  const closeButton = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });

  const timelineFrom = h('span', {});
  const timelineTo = h('span', {});
  const timelineLabels = h('div', { class: 'ws-lightbox-timeline-labels' }, timelineFrom, timelineTo);
  const canvas = h('canvas', { class: 'ws-lightbox-canvas', 'aria-hidden': 'true' });
  const timeline = h('div', { class: 'ws-lightbox-timeline', role: 'slider', tabindex: '0',
    'aria-label': 'Линия времени снимков', 'aria-valuemin': '1', 'aria-valuemax': '1', 'aria-valuenow': '1' },
    timelineLabels, canvas);
  const timelineNote = h('p', { class: 'ws-lightbox-note', hidden: true });
  const strip = h('div', { class: 'ws-lightbox-strip', role: 'group', 'aria-label': 'Лента снимков' });
  const footer = h('footer', { class: 'ws-lightbox-nav', hidden: true }, timeline, timelineNote, strip);
  const dialog = h('dialog', { class: 'dialog ws-modal ws-lightbox ws-shot-viewer', 'aria-label': 'Снимок экрана' },
    h('div', { class: 'ws-dialog-shell' },
      h('header', { class: 'ws-dialog-head ws-lightbox-head' },
        h('div', { class: 'ws-lightbox-title' }, h('h2', {}, 'Снимок экрана'), subtitle),
        h('div', { class: 'actions ws-lightbox-tools' },
          prevButton, nextButton, zoomOutButton, zoomResetButton, zoomInButton, fullscreenButton, closeButton)),
      h('div', { class: 'ws-lightbox-body' }, viewport, status),
      footer));

  function itemTime(item) {
    const value = Date.parse(item?.occurredAt || '');
    return Number.isFinite(value) ? value : 0;
  }
  function itemSrc(item) {
    if (item === initialItem) return src;
    if (deviceId && item?.id) return apiPath(`/fleet/devices/${id(deviceId)}/screenshots/${id(item.id)}`);
    return src;
  }
  function displayName(item) {
    return accountDisplay({ accountName: item?.accountName, account: item?.account }) ||
      (item?.id === screenshotId ? userName : '');
  }
  function updateNav() {
    prevButton.disabled = currentIndex <= 0;
    nextButton.disabled = currentIndex < 0 || currentIndex >= items.length - 1;
    if (prevButton.disabled && document.activeElement === prevButton)
      (nextButton.disabled ? zoomResetButton : nextButton).focus({ preventScroll: true });
    else if (nextButton.disabled && document.activeElement === nextButton)
      (prevButton.disabled ? zoomResetButton : prevButton).focus({ preventScroll: true });
  }
  function renderCurrent() {
    const parts = [deviceName, current ? displayName(current) : userName,
      current?.occurredAt ? date(current.occurredAt) : null].filter(Boolean);
    if (items.length > 1 && currentIndex >= 0) parts.push(`${currentIndex + 1} из ${items.length}`);
    subtitle.textContent = parts.join(' · ') || 'Снимок экрана';
    image.alt = alt || `Снимок экрана${current?.occurredAt ? ' за ' + date(current.occurredAt) : ''}`;
    updateNav();
  }
  function updateZoomUi() {
    zoomResetButton.textContent = `${Math.round(zoom * 100)}%`;
    zoomOutButton.disabled = zoom <= 1.0001;
    zoomInButton.disabled = zoom >= 7.999;
    viewport.classList.toggle('is-zoomed', zoom > 1.0001);
    if (zoomOutButton.disabled && document.activeElement === zoomOutButton)
      (zoomInButton.disabled ? zoomResetButton : zoomInButton).focus({ preventScroll: true });
    else if (zoomInButton.disabled && document.activeElement === zoomInButton)
      (zoomOutButton.disabled ? zoomResetButton : zoomOutButton).focus({ preventScroll: true });
  }
  function updateImageSize() {
    if (!naturalWidth || !naturalHeight) return;
    const style = getComputedStyle(viewport);
    const padX = (parseFloat(style.paddingLeft) || 0) + (parseFloat(style.paddingRight) || 0);
    const padY = (parseFloat(style.paddingTop) || 0) + (parseFloat(style.paddingBottom) || 0);
    const availW = Math.max(40, viewport.clientWidth - padX);
    const availH = Math.max(40, viewport.clientHeight - padY);
    const fitScale = Math.min(1, availW / naturalWidth, availH / naturalHeight);
    const width = Math.max(1, Math.round(naturalWidth * fitScale * zoom));
    const height = Math.max(1, Math.round(naturalHeight * fitScale * zoom));
    stage.style.width = `${width}px`;
    stage.style.height = `${height}px`;
    image.style.width = `${width}px`;
    image.style.height = `${height}px`;
  }
  function setZoom(value, clientX = null, clientY = null) {
    const target = Math.min(8, Math.max(1, value));
    if (!naturalWidth || !naturalHeight) {
      zoom = target;
      updateZoomUi();
      return;
    }
    if (Math.abs(target - zoom) < 0.0001) {
      updateZoomUi();
      return;
    }
    const viewportRect = viewport.getBoundingClientRect();
    const pointX = Number.isFinite(clientX) ? clientX : viewportRect.left + viewportRect.width / 2;
    const pointY = Number.isFinite(clientY) ? clientY : viewportRect.top + viewportRect.height / 2;
    const rect = image.getBoundingClientRect();
    const insideX = pointX >= rect.left && pointX <= rect.right;
    const insideY = pointY >= rect.top && pointY <= rect.bottom;
    const ratioX = insideX && rect.width ? (pointX - rect.left) / rect.width : 0.5;
    const ratioY = insideY && rect.height ? (pointY - rect.top) / rect.height : 0.5;
    zoom = target;
    updateImageSize();
    updateZoomUi();
    if (zoom <= 1.0001) {
      viewport.scrollLeft = 0;
      viewport.scrollTop = 0;
    } else {
      const nextRect = image.getBoundingClientRect();
      viewport.scrollLeft += (nextRect.left + ratioX * nextRect.width) - pointX;
      viewport.scrollTop += (nextRect.top + ratioY * nextRect.height) - pointY;
    }
  }

  function timelineRange() {
    return {
      t0: items.length ? itemTime(items[0]) : 0,
      t1: items.length ? itemTime(items[items.length - 1]) : 0,
    };
  }
  function timeFraction(time) {
    const { t0, t1 } = timelineRange();
    return t1 <= t0 ? 0.5 : Math.min(1, Math.max(0, (time - t0) / (t1 - t0)));
  }
  function cssColor(name, fallback) {
    const value = getComputedStyle(document.documentElement).getPropertyValue(name).trim();
    return value || fallback;
  }
  function resizeTimelineCanvas() {
    if (footer.hidden || !items.length) return;
    const rect = canvas.getBoundingClientRect();
    const width = Math.max(1, Math.round(rect.width || 300));
    const height = Math.max(1, Math.round(rect.height || 32));
    const dpr = window.devicePixelRatio || 1;
    const targetW = Math.round(width * dpr);
    const targetH = Math.round(height * dpr);
    if (canvas.width !== targetW || canvas.height !== targetH) {
      canvas.width = targetW;
      canvas.height = targetH;
    }
    canvas._w = width;
    canvas._h = height;
  }
  function drawTimeline() {
    if (footer.hidden || !items.length) return;
    const width = canvas._w || Math.round(canvas.getBoundingClientRect().width) || 300;
    const height = canvas._h || Math.round(canvas.getBoundingClientRect().height) || 32;
    const dpr = window.devicePixelRatio || 1;
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, width, height);
    const accent = cssColor('--accent', '#2052c2');
    const muted = cssColor('--muted', '#667085');
    const border = cssColor('--border', '#d0d5dd');
    const surface = cssColor('--muted-surface', '#eef2f7');
    ctx.fillStyle = surface;
    ctx.fillRect(0, 0, width, height);
    const pad = 8;
    const mid = height / 2;
    ctx.strokeStyle = border;
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(pad, Math.round(mid) + 0.5);
    ctx.lineTo(width - pad, Math.round(mid) + 0.5);
    ctx.stroke();
    const marks = new Set();
    for (const item of items) marks.add(Math.round(pad + timeFraction(itemTime(item)) * (width - pad * 2)));
    ctx.strokeStyle = muted;
    ctx.globalAlpha = 0.75;
    ctx.beginPath();
    for (const x of marks) {
      ctx.moveTo(x + 0.5, mid - 6);
      ctx.lineTo(x + 0.5, mid + 6);
    }
    ctx.stroke();
    ctx.globalAlpha = 1;
    if (currentIndex >= 0 && items[currentIndex]) {
      const x = Math.round(pad + timeFraction(itemTime(items[currentIndex])) * (width - pad * 2));
      ctx.strokeStyle = accent;
      ctx.lineWidth = 2;
      ctx.beginPath();
      ctx.moveTo(x + 0.5, 3);
      ctx.lineTo(x + 0.5, height - 3);
      ctx.stroke();
      ctx.fillStyle = accent;
      ctx.beginPath();
      ctx.arc(x, mid, 4, 0, Math.PI * 2);
      ctx.fill();
    }
    timeline.setAttribute('aria-valuemin', '1');
    timeline.setAttribute('aria-valuemax', String(items.length));
    timeline.setAttribute('aria-valuenow', String(currentIndex + 1));
    timeline.setAttribute('aria-valuetext', items[currentIndex] ? date(items[currentIndex].occurredAt) : '');
  }
  function pickNearest(targetTime) {
    let lo = 0;
    let hi = items.length - 1;
    while (lo < hi) {
      const mid = Math.floor((lo + hi) / 2);
      if (itemTime(items[mid]) < targetTime) lo = mid + 1;
      else hi = mid;
    }
    if (lo > 0 && Math.abs(itemTime(items[lo - 1]) - targetTime) <= Math.abs(itemTime(items[lo]) - targetTime)) return lo - 1;
    return lo;
  }
  function selectFromTimelineX(clientX) {
    if (!items.length) return;
    const rect = canvas.getBoundingClientRect();
    const pad = 8;
    const usable = Math.max(1, rect.width - pad * 2);
    const fraction = Math.min(1, Math.max(0, (clientX - rect.left - pad) / usable));
    const { t0, t1 } = timelineRange();
    if (t1 <= t0) {
      selectIndex(0);
      return;
    }
    selectIndex(pickNearest(t0 + fraction * (t1 - t0)));
  }
  function slideButton(item, index) {
    const thumb = h('img', {
      class: 'ws-lightbox-slide-img', src: itemSrc(item), alt: '',
      loading: 'lazy', decoding: 'async', draggable: 'false',
    });
    return h('button', {
      type: 'button', class: 'ws-lightbox-slide', title: date(item.occurredAt),
      'aria-label': `Открыть снимок за ${date(item.occurredAt)}`,
      'data-index': String(index),
      'aria-current': index === currentIndex ? 'true' : null,
      onclick: () => selectIndex(index),
    }, thumb, h('span', { class: 'ws-lightbox-slide-time' }, shotFormat(item.occurredAt, shotSlideTime)));
  }
  function updateStrip(recenter = false) {
    if (footer.hidden || !items.length) return;
    const start = Math.max(0, currentIndex - 20);
    const end = Math.min(items.length, currentIndex + 21);
    let changed = false;
    if (stripWindow.start !== start || stripWindow.end !== end || strip.childElementCount !== end - start) {
      stripWindow = { start, end };
      const fragment = document.createDocumentFragment();
      for (let index = start; index < end; index += 1) fragment.append(slideButton(items[index], index));
      strip.replaceChildren(fragment);
      changed = true;
    } else {
      for (const slide of strip.children) {
        const index = Number(slide.dataset.index);
        if (index === currentIndex) slide.setAttribute('aria-current', 'true');
        else slide.removeAttribute('aria-current');
      }
    }
    const active = strip.querySelector('[aria-current="true"]');
    if (active && (changed || recenter)) {
      const left = active.offsetLeft - (strip.clientWidth - active.offsetWidth) / 2;
      strip.scrollLeft = Math.max(0, left);
    }
  }
  function preloadNeighbors() {
    if (!deviceId || !items.length) return;
    for (const offset of [-1, 1]) {
      const item = items[currentIndex + offset];
      if (!item) continue;
      const preload = new Image();
      preload.src = itemSrc(item);
    }
  }
  function selectIndex(index) {
    if (!items.length) return;
    const target = Math.max(0, Math.min(items.length - 1, index));
    if (target === currentIndex) return;
    currentIndex = target;
    current = items[target];
    zoom = 1;
    naturalWidth = 0;
    naturalHeight = 0;
    stage.hidden = false;
    stage.style.width = '';
    stage.style.height = '';
    image.style.width = '';
    image.style.height = '';
    viewport.scrollLeft = 0;
    viewport.scrollTop = 0;
    status.replaceChildren();
    desiredSrc = itemSrc(current);
    if (image.getAttribute('src') !== desiredSrc) image.setAttribute('src', desiredSrc);
    updateZoomUi();
    renderCurrent();
    drawTimeline();
    updateStrip(true);
    preloadNeighbors();
  }

  function isFullscreen() {
    return expanded;
  }
  function updateFullscreenUi() {
    const active = isFullscreen();
    fullscreenButton.replaceChildren(icon(active ? 'collapse' : 'expand', 17), fullscreenLabel);
    fullscreenLabel.textContent = active ? 'Свернуть' : 'Во весь экран';
    const label = active ? 'Выйти из полноэкранного режима (Esc)' : 'Открыть на весь экран';
    fullscreenButton.title = label;
    fullscreenButton.setAttribute('aria-label', label);
    fullscreenButton.setAttribute('aria-pressed', active ? 'true' : 'false');
  }
  function refitAfterFullscreen() {
    requestAnimationFrame(() => {
      if (closed) return;
      updateImageSize();
      resizeTimelineCanvas();
      drawTimeline();
    });
  }
  async function exitFullscreen() {
    expanded = false;
    dialog.classList.remove('is-expanded');
    updateFullscreenUi();
    refitAfterFullscreen();
    if (document.fullscreenElement === document.documentElement) {
      try { await document.exitFullscreen(); } catch { /* ignore */ }
    }
  }
  async function toggleFullscreen() {
    if (expanded) {
      await exitFullscreen();
      return;
    }
    expanded = true;
    dialog.classList.add('is-expanded');
    updateFullscreenUi();
    refitAfterFullscreen();
    if (typeof document.documentElement.requestFullscreen === 'function') {
      try {
        await document.documentElement.requestFullscreen();
        if (closed || !expanded) {
          if (document.fullscreenElement === document.documentElement) await document.exitFullscreen().catch(() => {});
        }
      } catch { /* остаёмся в CSS-режиме на весь экран */ }
    }
  }
  function onFullscreenChange() {
    if (document.fullscreenElement === document.documentElement || !expanded) return;
    fullscreenGuardUntil = performance.now() + 400;
    expanded = false;
    dialog.classList.remove('is-expanded');
    updateFullscreenUi();
    refitAfterFullscreen();
  }

  image.addEventListener('load', () => {
    if (closed || image.getAttribute('src') !== desiredSrc) return;
    naturalWidth = image.naturalWidth;
    naturalHeight = image.naturalHeight;
    stage.hidden = false;
    status.replaceChildren();
    updateImageSize();
  });
  image.addEventListener('error', () => {
    if (closed || image.getAttribute('src') !== desiredSrc) return;
    naturalWidth = 0;
    naturalHeight = 0;
    stage.hidden = true;
    status.replaceChildren(h('p', { class: 'notice error' },
      'Не удалось загрузить снимок. Возможно, он удалён по сроку хранения.'));
  });
  viewport.addEventListener('wheel', event => {
    if (!naturalWidth || event.deltaY === 0) return;
    event.preventDefault();
    const factor = event.deltaMode === 1
      ? (event.deltaY < 0 ? 1.2 : 1 / 1.2)
      : Math.exp(-event.deltaY * 0.0015);
    setZoom(zoom * factor, event.clientX, event.clientY);
  }, { passive: false });
  viewport.addEventListener('pointerdown', event => {
    if (zoom <= 1.0001 || event.button !== 0) return;
    dragging = { pointerId: event.pointerId, x: event.clientX, y: event.clientY,
      left: viewport.scrollLeft, top: viewport.scrollTop };
    try { viewport.setPointerCapture(event.pointerId); } catch { /* ignore */ }
    viewport.classList.add('is-panning');
    event.preventDefault();
  });
  viewport.addEventListener('pointermove', event => {
    if (!dragging || event.pointerId !== dragging.pointerId) return;
    viewport.scrollLeft = dragging.left - (event.clientX - dragging.x);
    viewport.scrollTop = dragging.top - (event.clientY - dragging.y);
  });
  function endPan(event) {
    if (!dragging || (event && event.pointerId !== dragging.pointerId)) return;
    const pointerId = dragging.pointerId;
    dragging = null;
    viewport.classList.remove('is-panning');
    try { viewport.releasePointerCapture(pointerId); } catch { /* ignore */ }
  }
  viewport.addEventListener('pointerup', endPan);
  viewport.addEventListener('pointercancel', endPan);
  canvas.addEventListener('pointerdown', event => {
    if (event.button !== undefined && event.button !== 0) return;
    event.preventDefault();
    selectFromTimelineX(event.clientX);
  });

  function onKeydown(event) {
    if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return;
    if (event.key === 'ArrowLeft') { event.preventDefault(); selectIndex(currentIndex - 1); }
    else if (event.key === 'ArrowRight') { event.preventDefault(); selectIndex(currentIndex + 1); }
    else if (event.key === 'Home') { event.preventDefault(); selectIndex(0); }
    else if (event.key === 'End') { event.preventDefault(); selectIndex(items.length - 1); }
    else if (event.key === '+' || event.key === '=') { event.preventDefault(); setZoom(zoom * 1.25); }
    else if (event.key === '-' || event.key === '_') { event.preventDefault(); setZoom(zoom / 1.25); }
    else if (event.key === '0') { event.preventDefault(); setZoom(1); }
  }
  const resizeObserver = typeof ResizeObserver === 'function'
    ? new ResizeObserver(() => {
      if (closed) return;
      updateImageSize();
      resizeTimelineCanvas();
      drawTimeline();
    })
    : null;

  async function loadTimeline() {
    if (!deviceId || !screenshotId) return;
    try {
      const response = await api(`/fleet/devices/${id(deviceId)}/screenshots/timeline?around=${id(screenshotId)}`);
      if (closed) return;
      timelineNote.hidden = response?.truncated !== true;
      timelineNote.textContent = response?.truncated === true
        ? 'Показаны не все снимки устройства — загружены ближайшие к открытому.' : '';
      const loaded = list(response?.items)
        .filter(item => item && item.id && item.occurredAt)
        .map(item => ({ id: String(item.id), occurredAt: item.occurredAt, account: item.account || '', accountName: item.accountName || '' }));
      loaded.sort((a, b) => itemTime(a) - itemTime(b) || a.id.localeCompare(b.id));
      let index = loaded.findIndex(item => item.id.toLowerCase() === String(screenshotId).toLowerCase());
      if (index < 0) {
        const synthetic = { id: String(screenshotId), occurredAt: occurredAt || new Date().toISOString(), account: '', accountName: userName || '' };
        loaded.push(synthetic);
        loaded.sort((a, b) => itemTime(a) - itemTime(b) || a.id.localeCompare(b.id));
        index = loaded.findIndex(item => item.id === synthetic.id);
      }
      items = loaded;
      currentIndex = Math.max(0, index);
      current = items[currentIndex];
      renderCurrent();
      preloadNeighbors();
      if (items.length > 1) {
        footer.hidden = false;
        timelineFrom.textContent = shotFormat(items[0].occurredAt, shotAxisTime);
        timelineTo.textContent = shotFormat(items[items.length - 1].occurredAt, shotAxisTime);
        resizeTimelineCanvas();
        drawTimeline();
        updateStrip(true);
        requestAnimationFrame(() => {
          if (closed) return;
          resizeTimelineCanvas();
          drawTimeline();
          updateStrip(true);
          updateImageSize();
        });
      }
    } catch {
      /* без ленты остаётся одиночный просмотр */
    }
  }

  function cleanup() {
    closed = true;
    resizeObserver?.disconnect();
    document.removeEventListener('fullscreenchange', onFullscreenChange);
    if (document.fullscreenElement === document.documentElement) {
      try { void document.exitFullscreen()?.catch(() => {}); } catch { /* ignore */ }
    }
  }
  dialog.addEventListener('close', () => {
    cleanup();
    dialog.remove();
  }, { once: true });
  dialog.addEventListener('cancel', event => {
    if (isFullscreen() || performance.now() < fullscreenGuardUntil) {
      event.preventDefault();
      void exitFullscreen();
    }
  });
  dialog.addEventListener('keydown', onKeydown);
  document.addEventListener('fullscreenchange', onFullscreenChange);
  resizeObserver?.observe(viewport);
  resizeObserver?.observe(canvas);
  document.body.append(dialog);
  dialog.showModal();
  updateZoomUi();
  updateFullscreenUi();
  renderCurrent();
  if (image.complete && image.naturalWidth) {
    naturalWidth = image.naturalWidth;
    naturalHeight = image.naturalHeight;
    updateImageSize();
  }
  void loadTimeline();
}

function parseDlpMedia(buffer) {
  const view = new DataView(buffer);
  if (view.byteLength < 8 || view.getUint32(0, true) !== 0x31504C44) return null;
  const version = view.getUint8(4);
  const headerLength = view.getUint16(6, true);
  if (version !== 1 || headerLength <= 0 || 8 + headerLength > view.byteLength) return null;
  let header;
  try { header = JSON.parse(new TextDecoder().decode(new Uint8Array(buffer, 8, headerLength))); }
  catch { return null; }
  if (!header || !Number.isFinite(header.width) || !Number.isFinite(header.height)) return null;
  const frames = [];
  let offset = 8 + headerLength;
  while (offset + 8 <= view.byteLength) {
    const timestampMs = view.getUint32(offset, true);
    const length = view.getUint32(offset + 4, true);
    offset += 8;
    if (length <= 0 || offset + length > view.byteLength) break;
    const url = URL.createObjectURL(new Blob([new Uint8Array(buffer, offset, length)], { type: 'image/jpeg' }));
    frames.push({ timestampMs, url });
    offset += length;
  }
  return { width: header.width, height: header.height, durationMs: header.durationMs || 0, frames };
}

export async function openRecordingDialog({ recordingId, title = 'Запись', deviceName = '', userName = '', occurredAt, fileName = '', format = '', mediaType = '', category = '' }) {
  const dialog = h('dialog', { class: 'dialog ws-modal ws-lightbox ws-recording-dialog', 'aria-label': title });
  const body = h('div', { class: 'ws-lightbox-body stack' });
  const status = h('div', { class: 'ws-lightbox-status', role: 'status' }, h('p', { class: 'loading' }, 'Загрузка записи…'));
  const subtitle = [deviceName, userName, occurredAt ? date(occurredAt) : null].filter(Boolean).join(' · ');
  const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
  dialog.append(h('div', { class: 'ws-dialog-shell' },
    h('header', { class: 'ws-dialog-head' }, h('div', {}, h('h2', {}, title), h('p', { class: 'ws-dialog-sub' }, subtitle)), close),
    body));
  const cleanup = [];
  dialog.addEventListener('close', () => {
    for (const action of cleanup.splice(0)) {
      try { action(); } catch { /* ignore */ }
    }
    dialog.remove();
  }, { once: true });
  document.body.append(dialog);
  dialog.showModal();
  close.focus();
  try {
    const blob = await api(`/recordings/${id(recordingId)}`, { binary: true });
    const url = URL.createObjectURL(blob);
    cleanup.push(() => URL.revokeObjectURL(url));
    const actions = h('div', { class: 'actions' },
      h('a', { href: url, download: fileName || `recording-${recordingId}`, class: 'button quiet' }, icon('document', 17), 'Скачать файл'));
    status.replaceChildren();
    if (format === 'wav' || mediaType.startsWith('audio/')) {
      const audio = h('audio', { controls: true, preload: 'metadata', src: url, class: 'ws-recording-audio' });
      body.replaceChildren(audio, actions);
      return;
    }
    const parsed = parseDlpMedia(await blob.arrayBuffer());
    if (!parsed || parsed.frames.length === 0) throw new Error('Формат видеозаписи не распознан.');
    cleanup.push(() => parsed.frames.forEach(frame => URL.revokeObjectURL(frame.url)));
    const canvas = h('canvas', { class: 'ws-recording-canvas', width: parsed.width, height: parsed.height,
      'aria-label': title });
    const context = canvas.getContext('2d');
    const slider = h('input', { type: 'range', min: '0', max: String(parsed.frames.length - 1), value: '0',
      'aria-label': 'Кадр записи' });
    const play = button('Воспроизвести', { symbol: 'history' });
    const clock = h('span', { class: 'ws-recording-time' });
    const image = new Image();
    let current = 0;
    let timer = null;
    const draw = index => {
      current = Math.max(0, Math.min(parsed.frames.length - 1, index));
      const frame = parsed.frames[current];
      image.onload = () => context.drawImage(image, 0, 0, canvas.width, canvas.height);
      image.src = frame.url;
      slider.value = String(current);
      clock.textContent = `${(frame.timestampMs / 1000).toLocaleString('ru-RU', { maximumFractionDigits: 1 })} с · кадр ${current + 1} из ${parsed.frames.length}`;
    };
    const stop = () => { if (timer) clearTimeout(timer); timer = null; play.replaceChildren(icon('history', 17), 'Воспроизвести'); };
    const step = () => {
      if (current >= parsed.frames.length - 1) { stop(); return; }
      const delay = Math.max(20, parsed.frames[current + 1].timestampMs - parsed.frames[current].timestampMs);
      timer = setTimeout(() => { current++; draw(current); step(); }, delay);
    };
    play.addEventListener('click', () => {
      if (timer) { stop(); return; }
      if (current >= parsed.frames.length - 1) current = 0;
      draw(current);
      play.replaceChildren(icon('history', 17), 'Пауза');
      step();
    });
    slider.addEventListener('input', () => { stop(); draw(Number(slider.value)); });
    const duration = parsed.durationMs ? `${(parsed.durationMs / 1000).toLocaleString('ru-RU', { maximumFractionDigits: 1 })} с` : '';
    body.replaceChildren(
      h('div', { class: 'ws-recording-stage' }, canvas),
      h('div', { class: 'ws-recording-controls' }, play, slider, clock),
      h('p', { class: 'ws-muted' }, [`${parsed.width}×${parsed.height}`, `${parsed.frames.length} кадр.`, duration,
        format === 'dlpmedia' ? 'MJPEG-контейнер DLPsimple' : format].filter(Boolean).join(' · ')),
      actions);
    draw(0);
  } catch (error) {
    status.replaceChildren(h('p', { class: 'notice error' }, error?.message || 'Не удалось загрузить запись.'));
  }
}
