import { api, button, confirmAction, copy, date, disclosure, errorMessage, field, fill, form, h, id,
  link, list, listDetails, metadata, mono, panel, pill, safeDownload, table, title, val } from './ui.js';
import { autoUpdateBadge } from './asset-groups.js';
import { deviceGroupForm } from './pages.js';
import { timelineHref } from './subject-search.js';
import { deleteDevice, openScreenshotsDialog, openUpdateDialog, workstation } from './workstation.js';

const deviceStates = { online: ['На связи', 'good'], offline: ['Вне сети', 'warn'],
  pending: ['Ожидает первого сигнала', 'neutral'], revoked: ['Отозвано', 'bad'] };
const number = (value) => value.toLocaleString('ru-RU');
function compareVersions(left, right) {
  const parts = value => String(value || '').replace(/^v/i, '').split(/[.+-]/).slice(0, 3).map(part => Number(part) || 0);
  const a = parts(left), b = parts(right);
  for (let index = 0; index < 3; index++) {
    const diff = (a[index] || 0) - (b[index] || 0);
    if (diff) return diff;
  }
  return 0;
}
async function downloadAgentPackage(item, feedback, trigger) {
  if (trigger) trigger.disabled = true;
  try {
    const blob = await api('/client-releases/kit', { method: 'POST', body: { package: item.name }, binary: true });
    const url = URL.createObjectURL(blob);
    h('a', { href: url, download: `DLPsimple-Agent-Package-v${item.version}-win-x64.zip` }).click();
    setTimeout(() => URL.revokeObjectURL(url), 10_000);
    feedback.replaceChildren(h('div', { class: 'notice success', role: 'status' },
      `Пакет агента v${item.version} скачан. Он одинаков для всех компьютеров: агент сам подключится к серверу, отдельные ключи не нужны.`));
  } catch (error) {
    feedback.replaceChildren(errorMessage(error));
  } finally {
    if (trigger) trigger.disabled = false;
  }
}

function sendToRemoteInstall(mode, items, feedback) {
  const hostnames = [];
  const seen = new Set();
  for (const item of items) {
    if (item.revoked || !/windows/i.test(String(item.os || ''))) continue;
    const host = String(item.hostname || '').trim();
    if (!host || !/^[A-Za-z0-9][A-Za-z0-9.-]{0,126}$/.test(host) || seen.has(host.toLowerCase())) continue;
    seen.add(host.toLowerCase());
    hostnames.push(host);
  }
  if (!hostnames.length) {
    feedback.replaceChildren(h('p', { class: 'notice' }, 'Среди выбранных устройств нет Windows-станций с подходящим именем компьютера.'));
    return;
  }
  try {
    sessionStorage.setItem('dlp-remote-install-prefill', JSON.stringify({ mode, targets: hostnames.slice(0, 50), total: hostnames.length }));
  } catch (error) {
    feedback.replaceChildren(errorMessage(error));
    return;
  }
  location.hash = 'remote-install';
}

function sourceStatusView(value) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return val(value);
  const entries = Object.entries(value);
  if (!entries.length) return '—';
  return h('div', { class: 'source-status-list' }, entries.map(([key, status]) => {
    const text = typeof status === 'string' ? status : (JSON.stringify(status) ?? '—');
    const tone = /^(ready|healthy|ok)$/i.test(String(status)) ? 'good'
      : /(?:unavailable|denied|error|missing|failed|disabled|throttled|gap)/i.test(String(status)) ? 'warn' : 'neutral';
    return h('span', { class: 'source-status-pair' }, h('code', {}, key), pill(text, tone));
  }));
}

function linuxAgentUrl(item) {
  return safeDownload(item?.linuxDownloadUrl);
}

function linuxAgentPanel(item) {
  const url = linuxAgentUrl(item);
  if (!url) return null;
  const size = Number(item.linuxSize);
  return panel('Агент Linux', h('div', { class: 'panel-body stack install-hub' },
    h('p', { class: 'text-block' }, 'Пакет агента для Linux x64. Установка выполняется с ',
      h('code', {}, '--release-key'), '; systemd-таймер обновляет агент автоматически.'),
    listDetails([
      ['Версия', mono(item.version)],
      ['Файл', mono(item.linuxName || 'DLPsimple-Agent-linux-x64.tar.gz')],
      ['Размер', Number.isFinite(size) && size > 0 ? `${(size / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ` : '—'],
      ['SHA-256', mono(item.linuxSha256)],
    ]),
    h('div', { class: 'actions' },
      link('Скачать tar.gz', url, { tone: 'primary', symbol: 'releases', download: true }))));
}

function installAgentPanel(item, feedback) {
  const toolUrl = item && safeDownload(item.toolDownloadUrl);
  const linuxUrl = item && linuxAgentUrl(item);
  return panel('Установка и удаление агента на компьютеры', h('div', { class: 'panel-body stack install-hub' },
    h('p', { class: 'text-block' }, 'Один пакет подходит для всех компьютеров. Утилита ставит и удаляет агент напрямую на Windows-хостах под локальным администратором — входить в сервер и выпускать ключи не нужно.'),
    h('ol', { class: 'install-steps' },
      h('li', {}, h('strong', {}, 'Скачайте пакет агента.'), ' ZIP с установщиком и настройками этого сервера.'),
      h('li', {}, h('strong', {}, 'Скачайте и запустите утилиту на рабочей станции администратора Windows.'), ' Для установки выберите в ней скачанный пакет; для удаления пакет не нужен.'),
      h('li', {}, h('strong', {}, 'Добавьте компьютеры и нажмите «Установить» или «Удалить агент».'), ' При установке агент сам подключится к серверу; имя берётся из имени хоста Windows.')),
    item ? h('div', { class: 'actions install-actions' },
      button('1. Скачать пакет агента', { tone: 'primary', symbol: 'releases', onclick: event => downloadAgentPackage(item, feedback, event.currentTarget) }),
      toolUrl ? link('2. Скачать утилиту установки', toolUrl, { tone: 'primary', symbol: 'releases', download: true })
        : h('span', { class: 'subtle' }, 'Утилита появится после импорта обновлённого пакета.'),
      link('Пакеты Windows и версии', '#releases', { tone: 'quiet', symbol: 'arrow' }))
    : h('p', { class: 'notice' }, 'На сервере ещё нет подготовленного пакета Windows. ',
      link('Сформировать пакет в разделе «Пакеты Windows»', '#releases')),
    linuxUrl && h('p', { class: 'subtle' }, 'Агент Linux: ',
      link('скачать tar.gz', linuxUrl, { tone: 'quiet', symbol: 'releases', download: true }),
      ' · установка с ', h('code', {}, '--release-key'), ' · обновление systemd-таймером.')));
}

function latestPackagePanel(item, feedback) {
  if (!item) return panel('Последний пакет Windows',
    h('div', { class: 'panel-body' }, h('p', { class: 'empty' }, 'На сервере нет подготовленных пакетов Windows.')));
  const exeUrl = safeDownload(item.downloadUrl);
  const msiUrl = safeDownload(item.msiDownloadUrl);
  const toolUrl = safeDownload(item.toolDownloadUrl);
  const size = value => Number.isFinite(Number(value)) && Number(value) > 0
    ? `${(Number(value) / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ` : '—';
  const secondary = [];
  if (msiUrl) secondary.push(h('div', { class: 'stack' },
    listDetails([['Размер MSI', size(item.msiSize)], ['SHA-256 MSI', mono(item.msiSha256)]]),
    h('div', { class: 'actions' }, link('Скачать MSI', msiUrl, { symbol: 'releases', download: true }))));
  if (toolUrl) secondary.push(h('div', { class: 'stack' },
    listDetails([['Размер утилиты', size(item.toolSize)], ['SHA-256 утилиты', mono(item.toolSha256)]]),
    h('div', { class: 'actions' }, link('Скачать утилиту установки', toolUrl, { symbol: 'releases', download: true }))));
  return panel('Последний пакет Windows', h('div', { class: 'panel-body stack' },
    listDetails([
      ['Версия', mono(item.version)],
      ['Совместимый сервер', mono(item.compatibleServer)],
      ['Размер EXE', size(item.size)],
      ['SHA-256 EXE', mono(item.sha256)],
      ['Подготовлен', date(item.releasedAt)],
    ]),
    h('div', { class: 'actions' },
      exeUrl && link('Скачать EXE', exeUrl, { tone: 'primary', symbol: 'releases', download: true }),
      msiUrl && link('Скачать MSI', msiUrl, { symbol: 'releases', download: true }),
      button('Скачать пакет агента', { symbol: 'releases', onclick: event => downloadAgentPackage(item, feedback, event.currentTarget) }),
      !exeUrl && h('small', { class: 'subtle' }, 'EXE недоступен в доверенном каталоге.')),
    secondary.length > 0 && disclosure('Другие форматы', secondary)));
}

export async function devices(main, options) {
  if (options.key) return workstation(main, { deviceId: options.key, refresh: options.refresh, canInvestigate: options.canInvestigate, canManage: options.canManage, canViewScreenshots: options.session?.role === 'owner' });
  main.classList.add('devices-page');
  const { refresh, canInvestigate } = options;
  const query = new URLSearchParams(location.hash.split('?')[1] || '');
  const [data, hierarchy] = await Promise.all([api(`/fleet/devices?${query}`), api('/fleet/groups')]);
  const parents = new Map(hierarchy.map(item => [item.name, item.parent]));
  const groupPath = name => {
    const path = [name];
    for (let parent = parents.get(name); parent && !path.includes(parent); parent = parents.get(parent))
      path.unshift(parent);
    return path.join(' › ');
  };
  const items = data.items;
  const groups = data.groups.filter(Boolean);
  const selectedGroup = query.has('group') ? `group:${query.get('group')}` : '';
  const selected = new Set();
  const feedback = h('div', { role: 'status' });
  const count = h('span', { class: 'count', role: 'status' });
  const filter = form([h('div', { class: 'filter-grid' },
    field('Имя устройства', 'q', { type: 'search', maxlength: 128, value: query.get('q'),
      placeholder: 'Имя или маска: WS-*', hint: 'Подстрока или маска с * и ?' }),
    field('Группа', 'group', { choices: { '': 'Все группы', 'group:': 'Без группы',
      ...Object.fromEntries(groups.map(name => [`group:${name}`, groupPath(name)])) }, value: selectedGroup }),
    field('Вложенные группы', 'includeDescendants', { choices: { '': 'Только группа', true: 'С дочерними' },
      value: query.get('includeDescendants') }),
    field('Состояние', 'status', { choices: { '': 'Все состояния',
      ...Object.fromEntries(Object.entries(deviceStates).map(([key, value]) => [key, value[0]])) }, value: query.get('status') }),
    field('Версия агента', 'version', { choices: { '': 'Все версии', ...Object.fromEntries(data.versions.map(v => [v, v])) },
      value: query.get('version') }))], 'Применить фильтры', async values => {
    const next = new URLSearchParams();
    for (const key of ['sort', 'direction', 'size']) if (query.has(key)) next.set(key, query.get(key));
    for (const key of ['q', 'status', 'version']) if (values.get(key)?.trim()) next.set(key, values.get(key).trim());
    if (values.get('group')) {
      next.set('group', values.get('group').slice('group:'.length));
      if (next.get('group') && values.get('includeDescendants')) next.set('includeDescendants', 'true');
    }
    changePage(next);
  }, { compact: true });
  filter.querySelector('.form-actions').append(link('Сбросить', '#devices', { tone: 'quiet' }));
  const groupsEditor = form([
    field('Имя группы', 'name', { required: true, maxlength: 80, list: 'fleet-group-names' }),
    field('Родитель', 'parent', { choices: { '': 'Верхний уровень',
      ...Object.fromEntries(hierarchy.map(item => [`group:${item.name}`, groupPath(item.name)])) } }),
  ], 'Сохранить группу', async (values) => {
    await api('/fleet/groups', { method: 'PUT', body: { name: values.get('name').trim(),
      parent: values.get('parent').slice('group:'.length) } });
    await refresh();
  }, { compact: true });

  const tokenForm = form([field('Срок действия, минут', 'minutes', { type: 'number', required: true, min: 1, max: 120, value: 30 }),
    field('Группа нового устройства', 'group', { maxlength: 80, list: 'fleet-group-names',
      hint: 'Устройство без группы получает общую политику.' })], 'Выпустить ключ', async (values, message) => {
    const token = await api('/enrollment-tokens', { method: 'POST', body: { minutes: Number(values.get('minutes')), group: values.get('group').trim() } });
    const copied = h('small', { role: 'status' });
    message.replaceChildren(h('div', { class: 'notice success' }, h('p', {}, `Действует до ${date(token.expiresAt)}.`),
      h('p', { class: 'mfa-value' }, mono(token.token)), button('Скопировать ключ', { onclick: () => copy(token.token, copied) }), copied));
  });
  const changeGroup = form([field('Назначить группу', 'group', { maxlength: 80, list: 'fleet-group-names',
    hint: 'Пустое поле снимает назначение и возвращает общую политику.' })], 'Изменить группу', async (values, message) => {
    if (!selected.size) return;
    const group = values.get('group').trim();
    const confirmed = await confirmAction('Изменить группу устройств?',
      `Рабочих станций: ${number(selected.size)}. ${group ? `Группа «${group}».` : 'Будет применена общая политика.'}`, 'Изменить группу');
    if (!confirmed) return;
    const result = await api('/fleet/devices/group', { method: 'PATCH', body: { ids: [...selected], group } });
    await refresh();
    main.ownerDocument.getElementById('fleet-feedback')?.append(`Группа изменена у ${number(result.updated)} устройств.`);
  }, { compact: true });
  async function uninstallAgent(item) {
    const host = String(item.hostname || '').trim();
    if (!host) { feedback.replaceChildren(errorMessage(new Error('У компьютера не указано имя для удалённого удаления.'))); return; }
    if (!await confirmAction('Удалить агент с компьютера?',
      `${host}: будут остановлены агент и служба, удалены файлы агента, задачи автообновления и автозапуск. Файл client.json и общая регистрация сохранятся.`,
      'Удалить агент')) return;
    try {
      await api('/operations', { method: 'POST', body: { operation: 'uninstall_windows', targets: [host], useSavedAccount: true } });
      feedback.replaceChildren(h('p', { class: 'notice success', role: 'status' },
        `Задание удаления агента для ${host} поставлено в очередь. `,
        link('Открыть задания', '#remote-install', { tone: 'quiet', symbol: 'arrow' })));
    } catch (error) { feedback.replaceChildren(errorMessage(error)); }
  }
  feedback.id = 'fleet-feedback';
  const bulkUpdate = button('Обновить клиенты', { tone: 'quiet', symbol: 'releases', onclick: () => {
    const chosen = items.filter(item => selected.has(item.id));
    void openUpdateDialog({ devices: chosen, refresh });
  } });
  const bulkInstall = button('Установить агент', { tone: 'quiet', symbol: 'releases', onclick: () => {
    sendToRemoteInstall('install', items.filter(item => selected.has(item.id)), feedback);
  } });
  const bulkUninstall = button('Удалить агент', { tone: 'danger-text', onclick: () => {
    sendToRemoteInstall('uninstall', items.filter(item => selected.has(item.id)), feedback);
  } });
  const bulk = h('div', { class: 'fleet-bulk', hidden: true },
    h('div', { class: 'fleet-bulk-actions' }, changeGroup, bulkUpdate, bulkInstall, bulkUninstall));
  const assignable = items.filter(item => !item.revoked);
  const selectPage = h('input', { type: 'checkbox', 'aria-label': 'Выбрать все действующие устройства на странице',
    disabled: !assignable.length, onchange: () => {
      selected.clear();
      if (selectPage.checked) for (const item of assignable) selected.add(item.id);
      for (const input of directory.querySelectorAll('input[data-station]')) input.checked = selectPage.checked;
      updateSelection();
    } });
  const rows = items.map(item => {
    const revoke = !item.revoked && button('Отозвать', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Отозвать устройство?', `${item.hostname || item.id} потеряет доступ к серверу.`, 'Отозвать устройство')) return;
      try { await api(`/devices/${id(item.id)}/revoke`, { method: 'POST' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } });
    const checkbox = !item.revoked && h('input', { type: 'checkbox', 'data-station': item.id,
      'aria-label': `Выбрать ${item.hostname}`, onchange: event => {
        if (event.currentTarget.checked) selected.add(item.id);
        else selected.delete(item.id);
        updateSelection();
      } });
    return [checkbox, h('div', { class: 'cell-stack' }, canInvestigate
      ? h('a', { class: 'table-link', href: `#devices/${id(item.id)}` }, val(item.hostname))
      : h('strong', {}, val(item.hostname)), h('small', {}, val(item.os)),
      h('small', { class: 'device-mobile-meta' }, [
        item.group ? groupPath(item.group) : 'Без группы',
        `версия ${val(item.version)}`,
        `сигнал ${item.lastSeen ? date(item.lastSeen) : '—'}`,
        `политика ${val(item.policyVersion)}`,
        `очередь ${val(item.queueDepth)}`,
      ].join(' · '))),
      item.group ? groupPath(item.group) : 'Без группы', pill(...(deviceStates[item.status] || [val(item.status), 'neutral'])), mono(item.version),
      date(item.lastSeen), val(item.policyVersion), val(item.queueDepth),
      disclosure('Сведения', [listDetails([['Идентификатор', mono(item.id)], ['Зарегистрировано', date(item.registeredAt)],
        ['Событий', number(item.eventCount ?? 0)],
        ['Снимки экрана', `${number(item.screenshotCount ?? 0)} · ${(Number(item.screenshotBytes || 0) / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ${item.caseScreenshotCount ? ` · в делах: ${number(item.caseScreenshotCount)}` : ''}`],
        ['Видео, камера и звук', `${number(item.recordingCount ?? 0)} · ${(Number(item.recordingBytes || 0) / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ${item.caseRecordingCount ? ` · в делах: ${number(item.caseRecordingCount)}` : ''}`],
        ['Источники', sourceStatusView(item.sourceStatus)], ['Автообновление', autoUpdateBadge(item.sourceStatus?.['auto-update'])],
        ['Ошибка', item.error]]),
      !item.revoked && hardwareDetails(item.id),
      !item.revoked && deviceGroupForm(item, refresh), !item.revoked && item.group && deploymentKey(item), revoke,
      !item.revoked && /windows/i.test(String(item.os || '')) && button('Удалить агент', { tone: 'danger-text', onclick: async () => {
        await uninstallAgent(item);
      } }),
      button('Снимки и очистка', { tone: 'quiet', onclick: () => void openScreenshotsDialog({ device: item, canViewScreenshots: options.session?.role === 'owner' }) }),
      button('Удалить компьютер', { tone: 'danger-text', onclick: async () => {
        if (await deleteDevice(item, feedback)) await refresh();
      } })])];
  });
  const sortFields = [null, 'hostname', 'group', 'status', 'version', 'lastSeen', 'policyVersion', 'queueDepth'];
  const serverSort = {
    index: sortFields.indexOf(query.get('sort') ?? 'hostname'),
    descending: query.get('direction') === 'desc',
    change(index, descending) {
      const next = new URLSearchParams(query);
      next.set('sort', sortFields[index]);
      next.set('direction', descending ? 'desc' : 'asc');
      next.delete('page');
      changePage(next);
    },
  };
  const directory = data.total === 0 && !query.size
    ? h('div', { class: 'panel-body stack' },
        h('p', { class: 'empty' }, 'Рабочие станции ещё не зарегистрированы. Скачайте пакет агента и утилиту — ключи не нужны.'),
        link('Установить первого агента', '#remote-install', { tone: 'primary', symbol: 'releases' }))
    : table('Рабочие станции', [selectPage, 'Устройство', 'Группа', 'Статус', 'Версия', 'Последний сигнал',
        'Политика', 'В очереди', 'Управление'], rows, query.size ? 'Подходящих рабочих станций нет.' :
        'Устройства ещё не зарегистрированы.', { report: 'stations', columns: [1,2,3,4,5,6,7], serverSort });
  directory.querySelectorAll('tbody tr').forEach((row, index) => {
    const item = items[index];
    if (!item) return;
    row.tabIndex = 0;
    row.setAttribute('aria-label', `${item.hostname || item.id}. Enter, правый клик или Shift+F10 — действия.`);
    row.addEventListener('contextmenu', event => {
      event.preventDefault();
      openDeviceMenu(item, event.clientX, event.clientY);
    });
    row.addEventListener('keydown', event => {
      if (event.target !== row) return;
      const menuKey = event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10');
      const activate = event.key === 'Enter' || event.key === ' ';
      if (!menuKey && !activate) return;
      event.preventDefault();
      const rect = row.getBoundingClientRect();
      openDeviceMenu(item, rect.left + 32, rect.top + 32);
    });
  });
  const pageCount = Math.max(1, Math.ceil(data.total / data.size));
  const pages = h('div', { class: 'fleet-pages' },
    button('Назад', { symbol: 'back', disabled: data.page === 1, onclick: () => goTo(data.page - 1) }),
    h('span', {}, `Страница ${number(data.page)} из ${number(pageCount)}`),
    button('Далее', { symbol: 'arrow', disabled: data.page >= pageCount, onclick: () => goTo(data.page + 1) }));
  updateSelection();
  main.replaceChildren(title('Устройства', 'Найдите рабочую станцию, проверьте связь и назначьте группу политики. Правый клик по строке открывает быстрые действия.',
    button('Обновить клиенты', { tone: 'quiet', symbol: 'releases', onclick: () => {
      const chosen = items.filter(item => !selected.size || selected.has(item.id));
      void openUpdateDialog({ devices: chosen, refresh });
    } }),
    link('Группы активов', '#asset-groups', { tone: 'quiet', symbol: 'devices' }),
    link('Установка агента', '#remote-install', { tone: 'quiet', symbol: 'releases' }),
    button('Обновить', { symbol: 'refresh', onclick: refresh })), feedback,
    h('datalist', { id: 'fleet-group-names' }, groups.map(value => h('option', { value }))),
    disclosure('Структура групп', [groupsEditor, table('Иерархия', ['Группа', 'Путь'],
      hierarchy.map(item => [item.name, groupPath(item.name)]), 'Именованных групп пока нет.')]),
    disclosure('Регистрация устройства', [h('p', {}, 'Для установки на компьютеры скачайте «Пакет агента» в разделе «Пакеты Windows» и выберите его в утилите удалённой установки: пакет одинаков для всех ПК, агент сам подключится к серверу. Для ручной регистрации отдельного профиля можно выпустить временный ключ.'), tokenForm]),
    panel('Рабочие станции', [h('div', { class: 'panel-body' }, filter), bulk, directory, (pageCount > 1 || data.page > 1) && pages], count));

  function openDeviceMenu(item, x, y) {
    document.querySelectorAll('.context-menu').forEach(node => node.remove());
    const previousFocus = document.activeElement;
    const menu = h('div', { class: 'context-menu', role: 'menu', 'aria-label': `Действия компьютера ${item.hostname || item.id}` });
    const close = () => {
      if (!menu.isConnected) return;
      menu.remove();
      document.removeEventListener('pointerdown', outside, true);
      document.removeEventListener('keydown', escape, true);
      window.removeEventListener('scroll', close, true);
      if (previousFocus instanceof HTMLElement && previousFocus.isConnected) previousFocus.focus();
    };
    const outside = event => { if (!menu.contains(event.target)) close(); };
    const escape = event => { if (event.key === 'Escape') { event.preventDefault(); close(); } };
    const addItem = (label, action, danger = false) => {
      const control = h('button', { type: 'button', role: 'menuitem', tabindex: '-1', class: danger ? 'danger' : null,
        onclick: () => { close(); action(); } }, label);
      menu.append(control);
      return control;
    };
    if (canInvestigate) addItem('Открыть компьютер', () => { location.hash = `#devices/${id(item.id)}`; });
    addItem('Обновить клиент', () => void openUpdateDialog({ device: item, refresh }));
    if (/windows/i.test(String(item.os || ''))) addItem('Удалить агент', () => void uninstallAgent(item), true);
    addItem('Снимки и очистка', () => void openScreenshotsDialog({ device: item, canViewScreenshots: options.session?.role === 'owner' }));
    addItem('Удалить компьютер', async () => {
      if (await deleteDevice(item, feedback)) await refresh();
    }, true);
    menu.addEventListener('keydown', event => {
      if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
      event.preventDefault();
      const controls = [...menu.querySelectorAll('button')];
      const index = controls.indexOf(document.activeElement);
      controls[(index + (event.key === 'ArrowDown' ? 1 : -1) + controls.length) % controls.length]?.focus();
    });
    document.body.append(menu);
    menu.style.left = `${Math.max(8, Math.min(x, window.innerWidth - menu.offsetWidth - 8))}px`;
    menu.style.top = `${Math.max(8, Math.min(y, window.innerHeight - menu.offsetHeight - 8))}px`;
    document.addEventListener('pointerdown', outside, true);
    document.addEventListener('keydown', escape, true);
    window.addEventListener('scroll', close, true);
    menu.querySelector('button')?.focus();
  }
  function updateSelection() {
    count.textContent = `Найдено ${number(data.total)}${selected.size ? ` · выбрано ${number(selected.size)} на странице` : ''}`;
    bulk.hidden = !selected.size;
    selectPage.checked = selected.size > 0 && selected.size === assignable.length;
    selectPage.indeterminate = selected.size > 0 && selected.size < assignable.length;
  }
  function goTo(page) {
    const next = new URLSearchParams(query);
    if (page === 1) next.delete('page');
    else next.set('page', page);
    changePage(next);
  }
  function changePage(next) {
    location.hash = next.size ? `devices?${next}` : 'devices';
  }
  function hardwareDetails(deviceId) {
    const body = h('div', { role: 'status' });
    const details = disclosure('Оборудование', body);
    let loading = false;
    details.addEventListener('toggle', async () => {
      if (!details.open || loading) return;
      loading = true;
      body.textContent = 'Загрузка снимка';
      try {
        const { snapshot } = await api(`/fleet/devices/${id(deviceId)}/hardware`);
        body.replaceChildren(snapshot ? listDetails([
          ['Архитектура', snapshot.architecture],
          ['Логические процессоры', number(snapshot.logicalCpuCount)],
          ['Установленная память', `${(snapshot.memoryBytes / 1024 ** 3).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} ГиБ`],
          ['Время сбора', date(snapshot.collectedAt)],
        ]) : h('p', {}, 'Актуального снимка оборудования нет.'));
      } catch (error) {
        body.replaceChildren(errorMessage(error));
      } finally {
        loading = false;
      }
    });
    return details;
  }
  function deploymentKey(item) {
    let issued = item.updateKeyIssued;
    return form([], 'Выдать ключ обновления', async (_, message) => {
      if (issued && !await confirmAction('Перевыпустить ключ станции?', `${item.hostname} потребует новый ключ для получения заданий обновления.`, 'Перевыпустить')) return;
      const result = await api('/fleet/windows-rollouts/key', { method: 'POST', body: { deviceId: item.id } });
      issued = true;
      const copied = h('small', { role: 'status' });
      message.append(h('div', { class: 'notice success' }, h('p', {}, `Ключ обновления ${item.hostname}. Сохраните его для защищённой доставки на эту станцию.`),
        h('p', { class: 'mfa-value' }, mono(result.token)), button('Скопировать ключ', { onclick: () => copy(result.token, copied) }), copied));
    }, { compact: true });
  }
}

export async function releases(main) {
  const [packages, versions, initial, fleetGroups] = await Promise.all([
    api('/client-releases'), api('/fleet/versions'), api('/fleet/windows-rollouts'), api('/fleet/groups'),
  ]);
  const groupNames = [...new Set(versions.map(item => item.group).filter(Boolean))].sort((a, b) => a.localeCompare(b, 'ru'));
  const groups = Object.fromEntries(groupNames.map(name => [name, name]));
  const fleetParents = new Map(list(fleetGroups).filter(item => item?.name).map(item => [item.name, item.parent || null]));
  const fleetPath = name => {
    const path = [];
    const seen = new Set();
    let current = name;
    while (current && !seen.has(current)) { seen.add(current); path.unshift(current); current = fleetParents.get(current); }
    return path.join(' › ');
  };
  const bundleGroupNames = [...new Set([...list(fleetGroups).map(item => item?.name).filter(Boolean), ...groupNames])]
    .sort((a, b) => a.localeCompare(b, 'ru'));
  const bundleGroupChoices = Object.fromEntries(bundleGroupNames.map(name => [name, fleetPath(name)]));
  const rolloutStates = { scheduled: ['Запланировано', 'info'], active: ['Доступно группе', 'info'],
    expired: ['Срок истёк', 'neutral'], stopped: ['Остановлено', 'neutral'] };
  const history = h('div');
  const feedback = h('div', { role: 'status' });
  let deployments = initial;
  let loading = false;


  const available = h('div', { class: 'stack', 'aria-live': 'polite' });
  const catalogMessage = h('div', { role: 'status' });
  const refreshCatalog = button('Обновить список', { symbol: 'refresh', onclick: () => loadCatalog() });
  const targets = Object.fromEntries(packages.map(item => [item.name, `DLPsimple ${item.version}`]));
  const rolloutForm = form([field('Группа Windows', 'group', { choices: groups, required: true }),
    field('Подготовленный пакет', 'packageName', { choices: targets, required: true }),
    field('Начало развёртывания', 'startsAt', { type: 'datetime-local', hint: 'Время браузера. Пустое поле делает пакет доступным сразу.' })],
  'Назначить группе', async (values, message) => {
    const group = values.get('group');
    const packageName = values.get('packageName');
    const starts = values.get('startsAt');
    if (!deployments.configuredGroups.includes(group)) throw new Error('Сначала выдайте ключ обновления хотя бы одной станции через раздел «Устройства».');
    if (starts && !Number.isFinite(new Date(starts).valueOf())) throw new Error('Укажите корректные дату и время.');
    if (!await confirmAction('Назначить пакет группе?', `${targets[packageName]} · ${group}. Задание будет доступно семь дней.`, 'Назначить группе')) return;
    await api('/fleet/windows-rollouts', { method: 'POST', body: { group, packageName, startsAt: starts ? new Date(starts).toISOString() : undefined } });
    message.append(h('p', { class: 'notice success' }, 'Задание назначено. Прогресс появится по сигналам агентов группы.'));
    await reload();
  });
  const pilotForm = form([
    field('Пилотная группа', 'pilotGroup', { choices: groups, required: true }),
    field('Основная группа', 'mainGroup', { choices: groups, required: true }),
    field('Подготовленный пакет', 'packageName', { choices: targets, required: true }),
    field('Начало пилота', 'startsAt', { type: 'datetime-local', hint: 'Время браузера. Пустое поле запускает пилот сразу.' }),
  ], 'Назначить пилот', async (values, message) => {
    const pilotGroup = values.get('pilotGroup');
    const mainGroup = values.get('mainGroup');
    if (pilotGroup === mainGroup) throw new Error('Выберите две разные группы.');
    if (![pilotGroup, mainGroup].every(group => deployments.configuredGroups.includes(group)))
      throw new Error('Подготовьте ключи обновления Windows для обеих групп.');
    const choice = values.get('startsAt');
    await api('/fleet/windows-rollouts/pilot', { method: 'POST', body: { pilotGroup, mainGroup,
      packageName: values.get('packageName'), startsAt: choice ? new Date(choice).toISOString() : undefined } });
    message.append(h('p', { class: 'notice success' }, 'Пилот назначен. Основная группа ждёт подтверждения.'));
    await reload();
  });

  const latestPackage = [...packages].sort((a, b) => new Date(b.releasedAt || 0) - new Date(a.releasedAt || 0))[0] || null;
  const linuxPanel = linuxAgentPanel(latestPackage);
  const bundleForm = form([
    field('Группа для новых устройств', 'bundleGroup', {
      choices: { '': 'Без группы (общая политика)', ...bundleGroupChoices } }),
    h('label', { class: 'checkbox' },
      h('input', { type: 'checkbox', name: 'bundleHidden', value: 'true' }),
      'Тихий режим (без значка в трее у пользователя)'),
  ], 'Скачать комплект для AD / GPO (MSI + client.json + скрипт)', async (values, message) => {
    const params = new URLSearchParams();
    const group = values.get('bundleGroup');
    if (group) params.set('group', group);
    params.set('hidden', values.get('bundleHidden') ? 'true' : 'false');
    const blob = await api(`/client-releases/ad-bundle?${params}`, { binary: true });
    const fileName = latestPackage?.version ? `DLPsimple-AD-GPO-v${latestPackage.version}-win-x64.zip` : 'DLPsimple-AD-GPO.zip';
    const url = URL.createObjectURL(blob);
    h('a', { href: url, download: fileName }).click();
    setTimeout(() => URL.revokeObjectURL(url), 10_000);
    message.replaceChildren(h('p', { class: 'notice success', role: 'status' }, `Комплект для AD / GPO скачан: ${fileName}.`));
  }, { compact: true });
  bundleForm.classList.add('ag-bundle-form');
  const bundlePanel = panel('Комплект для Active Directory / GPO', h('div', { class: 'panel-body stack install-hub' },
    h('p', { class: 'text-block' }, 'ZIP-комплект для установки агента через групповую политику (GPO): внутри MSI, client.json с ключом регистрации, сценарий install-gpo.ps1 для GPO и инструкция README-GPO.txt.'),
    latestPackage && !safeDownload(latestPackage.msiDownloadUrl) && h('p', { class: 'subtle' }, 'В каталоге нет MSI — комплект будет доступен после формирования пакета с MSI.'),
    bundleForm));
  const autoUpdateNote = h('p', { class: 'subtle' },
    'Агенты 0.36+ скачивают и ставят последний пакет из каталога автоматически: Windows — каждые 5 минут (при потере связи — сразу после восстановления), Linux — каждые 15 минут по таймеру systemd. На сервере хранится только последний пакет.');
  const content = [
    title('Пакеты Windows', 'Пакет агента, версии клиентов и развёртывание DLPsimple по группам.',
      link('Устройства', '#devices', { tone: 'quiet', symbol: 'devices' }), button('Обновить задания', { symbol: 'refresh', onclick: reload })),
    feedback,
    autoUpdateNote,
    latestPackagePanel(latestPackage, feedback),
    bundlePanel,
    linuxPanel,
    panel('Развёртывание DLPsimple', h('div', { class: 'panel-body stack' },
      h('p', { class: 'text-block' }, 'Компьютеры забирают задания через задачу Windows, установленную ИТ. Итоговая версия в таблице подтверждается сигналом агента.'),
      !groupNames.length ? h('p', { class: 'notice' }, 'Назначьте действующим устройствам именованную группу.') : [
        disclosure('Подключить задачу Windows', h('p', { class: 'text-block' }, 'Откройте сведения о станции в разделе «Устройства», выдайте индивидуальный ключ обновления и передайте его через корпоративное средство управления.')),
        packages.length ? disclosure('Назначить пакет группе', rolloutForm) : h('p', { class: 'notice' }, 'Импортируйте готовый пакет DLPsimple в доверенный каталог сервера.'),
        packages.length && groupNames.length > 1 && disclosure('Пилотное развёртывание', pilotForm)],
      history)),
    panel('Версии в группах', table('Распределение версий агентов', ['Группа', 'Версия', 'Устройств', 'На связи', 'Без первого сигнала'],
      versions.map(item => [item.group || 'Без группы', mono(item.version), number(item.total), number(item.online), number(item.pending)]),
      'Пока нет действующих устройств Windows.')),
    panel('Получить из GitHub', h('div', { class: 'panel-body stack' }, available, catalogMessage), refreshCatalog),
    panel('Подготовленные пакеты', [h('div', { class: 'panel-body' }, h('p', { class: 'text-block' },
      '«Пакет агента» — один ZIP-архив с установщиком и настройкой подключения к этому серверу. Скачивание и форматы собраны в панели «Последний пакет Windows» выше.')),
    table('Пакеты Windows', ['Пакет', 'Версия', 'Совместимый сервер', 'Подготовлен', 'Размер', 'SHA-256'],
      packages.map(item => {
        const exeUrl = safeDownload(item.downloadUrl);
        const msiUrl = safeDownload(item.msiDownloadUrl);
        const toolUrl = safeDownload(item.toolDownloadUrl);
        return [h('div', { class: 'cell-stack' }, h('strong', {}, val(item.name)),
            h('small', {}, [exeUrl && 'EXE для ручной установки',
              msiUrl && 'MSI для GPO/SCCM', toolUrl && 'портативная утилита удалённой установки'].filter(Boolean).join(' · ')),
            item.notes && disclosure('Примечания', metadata(item.notes))),
          mono(item.version), mono(item.compatibleServer), date(item.releasedAt),
          h('div', { class: 'cell-stack' }, `${(item.size / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ`,
            item.msiSize && h('small', {}, `MSI ${(item.msiSize / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ`),
            item.toolSize && h('small', {}, `Утилита ${(item.toolSize / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ`)),
          h('div', { class: 'cell-stack' }, mono(item.sha256), item.msiSha256 && h('small', {}, `MSI ${item.msiSha256}`),
            item.toolSha256 && h('small', {}, `Утилита ${item.toolSha256}`))];
      }), 'На сервере нет опубликованных установочных пакетов Windows.')]),
  ].filter(Boolean);
  main.replaceChildren(...content);
  draw();
  loadCatalog();
  if (main.isConnected) setTimeout(tick, 10_000);

  function draw() {
    history.replaceChildren(table('Задания развёртывания', ['Группа', 'Версия', 'Состояние', 'Начало', 'Доступно до', 'Выданы ключи', 'Подтверждённая версия', 'Управление'],
      deployments.items.map(item => [h('div', { class: 'cell-stack' }, item.group,
        item.mainGroup && h('small', {}, `Пилот перед «${item.mainGroup}»`)), mono(item.version),
        pill(...(rolloutStates[item.status] || [item.status, 'neutral'])),
        date(item.startsAt), date(item.expiresAt), `${number(item.eligible)} из ${number(item.total)}`, `${number(item.reported)} из ${number(item.total)}`,
        h('div', { class: 'cell-stack' }, item.mainGroup && (item.mainRolloutId ? h('small', {}, 'Основная группа назначена') :
          item.pilotReady ? approveMain(item) : h('small', {}, 'Основная группа ждёт подтверждения')),
        ['scheduled', 'active'].includes(item.status) && button('Остановить', { tone: 'danger-text', onclick: async () => {
          if (!await confirmAction('Остановить развёртывание?', 'Windows-задача перестанет получать этот пакет. Выполненная установка останется в силе.', 'Остановить')) return;
          try { await api(`/fleet/windows-rollouts/${id(item.id)}`, { method: 'DELETE' }); await reload(); }
          catch (error) { feedback.replaceChildren(errorMessage(error)); }
        } }))]), 'Задания ещё не назначены.'));
  }
  function approveMain(item) {
    return disclosure('Подтвердить основную группу', form([
      field('Начало основной фазы', 'startsAt', { type: 'datetime-local', hint: 'Пустое поле запускает установку сразу.' }),
    ], 'Подтвердить', async values => {
      if (!await confirmAction('Подтвердить основную группу?', `Версия ${item.version} будет назначена группе «${item.mainGroup}».`,
        'Подтвердить')) return;
      const choice = values.get('startsAt');
      await api(`/fleet/windows-rollouts/${id(item.id)}/approve-main`, { method: 'POST',
        body: { startsAt: choice ? new Date(choice).toISOString() : undefined } });
      await reload();
    }, { compact: true }));
  }
  async function loadCatalog() {
    refreshCatalog.disabled = true;
    catalogMessage.replaceChildren();
    available.replaceChildren(h('p', { class: 'subtle' }, 'Загружаем выпуски с GitHub…'));
    try {
      const catalog = await api('/server-releases');
      if (!main.isConnected) return;
      const installed = String(catalog.installed || '');
      const sorted = [...list(catalog.releases)].sort((left, right) =>
        compareVersions(right.version, left.version) || new Date(right.publishedAt || 0) - new Date(left.publishedAt || 0));
      const newest = sorted[0] || null;
      const releases = newest ? sorted.filter(item => item === newest || compareVersions(item.version, installed) > 0) : [];
      const rows = releases.map(item => {
        const newer = !installed || compareVersions(item.version, installed) > 0;
        const current = item.version === installed;
        const importable = item.hasWindowsPackage && newer && item.upgrade !== false;
        const action = importable
          ? h('div', { class: 'cell-stack' },
              current ? h('small', {}, 'Текущая версия') : null,
              button('Сформировать пакет', { onclick: event => importPackage(item, event.currentTarget) }))
          : h('div', { class: 'cell-stack' },
              current ? h('small', {}, 'Текущая версия')
                : !newer ? h('small', {}, 'Не новее установленной')
                : !item.hasWindowsPackage ? h('small', {}, 'Пакет Windows не опубликован') : null);
        return [mono(item.version), item.prerelease ? pill('предрелиз', 'warn') : 'Основной',
          date(item.publishedAt), action];
      });
      available.replaceChildren(listDetails([['Установлено', mono(catalog.installed)], ['Проверено', date(catalog.checkedAt)]]),
        table('Выпуски на GitHub', ['Версия', 'Канал', 'Выпущен', 'Действие'], rows, 'Выпуски на GitHub не найдены.'));
    } catch (error) {
      if (main.isConnected) available.replaceChildren(errorMessage(error));
    } finally {
      refreshCatalog.disabled = false;
    }
  }
  async function importPackage(item, control) {
    control.disabled = true;
    catalogMessage.replaceChildren();
    try {
      await api('/operations', { method: 'POST', body: { operation: 'import_client_package', releaseId: item.tag } });
      if (!main.isConnected) return;
      catalogMessage.replaceChildren(h('p', { class: 'notice success' }, 'Пакет формируется заданием обслуживания — раздел „Обслуживание“'));
    } catch (error) {
      if (main.isConnected) catalogMessage.replaceChildren(errorMessage(error));
    } finally {
      control.disabled = false;
    }
  }
  async function reload() {
    if (loading) return;
    loading = true;
    try {
      const latest = await api('/fleet/windows-rollouts');
      if (!main.isConnected) return;
      const changed = JSON.stringify(latest.items) !== JSON.stringify(deployments.items);
      deployments = latest;
      if (changed) draw();
      feedback.replaceChildren();
    } catch (error) { if (main.isConnected) feedback.replaceChildren(errorMessage(error)); }
    finally { loading = false; }
  }
  async function tick() {
    if (!main.isConnected) return;
    if (!document.hidden && deployments.items.some(item => ['scheduled', 'active'].includes(item.status))) await reload();
    if (main.isConnected) setTimeout(tick, 10_000);
  }
}

export async function software(main, { refresh }) {
  const query = new URLSearchParams(location.hash.split('?')[1] || '');
  const data = await api(`/fleet/software?${query}`);
  const sortFields = ['name', 'publisher', 'version', 'devices', 'lastReportedAt'];
  const serverSort = {
    index: sortFields.indexOf(query.get('sort') || 'name'),
    descending: query.get('direction') === 'desc',
    change(index, descending) {
      query.set('sort', sortFields[index]);
      query.set('direction', descending ? 'desc' : 'asc');
      goTo(1);
    },
  };
  const groups = Object.fromEntries(data.groups.filter(Boolean).map(name => [`group:${name}`, name]));
  const filter = form([h('div', { class: 'field-row' }, field('Название приложения', 'q', { type: 'search', maxlength: 180, value: query.get('q') }),
    field('Группа', 'group', { choices: { '': 'Все группы', 'group:': 'Без группы', ...groups },
      value: query.has('group') ? `group:${query.get('group')}` : '' }))], 'Найти приложения', async values => {
    const next = new URLSearchParams(query);
    for (const key of ['page', 'group', 'q']) next.delete(key);
    if (values.get('q').trim()) next.set('q', values.get('q').trim());
    if (values.get('group')) next.set('group', values.get('group').slice('group:'.length));
    change(next);
  }, { compact: true });
  filter.querySelector('.form-actions').append(link('Сбросить', '#software', { tone: 'quiet' }));
  const pageCount = Math.max(1, Math.ceil(data.total / data.size));
  const pages = h('div', { class: 'fleet-pages' },
    button('Назад', { symbol: 'back', disabled: data.page === 1, onclick: () => goTo(data.page - 1) }),
    h('span', {}, `Страница ${number(data.page)} из ${number(pageCount)}`),
    button('Далее', { symbol: 'arrow', disabled: data.page >= pageCount, onclick: () => goTo(data.page + 1) }));
  main.replaceChildren(title('Приложения Windows', 'Названия, издатели и версии из последних разрешённых снимков Windows.',
    link('Управлять политиками', '#policies', { tone: 'quiet', symbol: 'policies' }), button('Обновить', { symbol: 'refresh', onclick: refresh })),
    panel('Инвентарь приложений', [h('div', { class: 'panel-body stack' }, filter,
      h('p', { class: 'subtle' }, 'Один компьютер может иметь несколько зарегистрированных профилей. Для новых данных включите «Установленные приложения Windows» в политике группы.')),
      table('Установленные приложения', ['Приложение', 'Издатель', 'Версия', 'Профилей Windows', 'Последний снимок'], data.items.map(item => [
        h('strong', {}, item.name), val(item.publisher), mono(item.version), number(item.devices), date(item.lastReportedAt),
      ]), 'Подходящих снимков инвентаризации нет.', { report: 'inventory', columns: [0,1,2,3,4], serverSort, stacked: true }),
      (pageCount > 1 || data.page > 1) && pages], h('span', { class: 'count' }, `Найдено ${number(data.total)}`)));

  function goTo(page) {
    if (page === 1) query.delete('page');
    else query.set('page', page);
    change(query);
  }
  function change(params) {
    location.hash = params.size ? `software?${params}` : 'software';
  }
}

function parseIpv4(value) {
  const parts = String(value ?? '').trim().split('.');
  if (parts.length !== 4 || parts.some(part => !/^\d{1,3}$/.test(part))) return null;
  const numbers = parts.map(Number);
  return numbers.every(part => part >= 0 && part <= 255) ? numbers : null;
}

function ipv4Number(parts) {
  return (((parts[0] * 256 + parts[1]) * 256 + parts[2]) * 256 + parts[3]) >>> 0;
}

function ipv4Text(value) {
  return [value >>> 24, (value >>> 16) & 255, (value >>> 8) & 255, value & 255].join('.');
}

function expandIpRange(fromText, toText) {
  const from = parseIpv4(fromText);
  const to = parseIpv4(toText);
  if (!from || !to) return { error: 'Укажите корректные IPv4-адреса начала и конца диапазона.' };
  const first = ipv4Number(from);
  const last = ipv4Number(to);
  if (first > last) return { error: 'Начальный адрес диапазона больше конечного.' };
  const count = last - first + 1;
  if (count > 50) return { error: 'В одном задании можно установить агент не более чем на 50 адресов. Сузьте диапазон.' };
  const targets = [];
  for (let current = first; current <= last; current++) targets.push(ipv4Text(current));
  return { targets };
}

function expandIpCidr(cidrText) {
  const match = /^(\d{1,3}(?:\.\d{1,3}){3})\/(\d{1,2})$/.exec(String(cidrText ?? '').trim());
  if (!match) return { error: 'Укажите CIDR в формате 192.168.1.0/28.' };
  const base = parseIpv4(match[1]);
  const prefix = Number(match[2]);
  if (!base || prefix < 0 || prefix > 32) return { error: 'Некорректный IPv4-адрес или маска CIDR.' };
  const mask = prefix === 0 ? 0 : (0xffffffff << (32 - prefix)) >>> 0;
  let first = ipv4Number(base) & mask;
  let last = (first | (~mask >>> 0)) >>> 0;
  if (prefix <= 30) { first += 1; last -= 1; }
  if (first > last) return { error: 'В этой подсети нет адресов для установки.' };
  const count = last - first + 1;
  if (count > 50) return { error: 'В подсети больше 50 адресов. Используйте маску /27 или меньшее количество адресов.' };
  const targets = [];
  for (let current = first; current <= last; current++) targets.push(ipv4Text(current));
  return { targets };
}

export async function remoteInstalls(main) {
  const [packages, initial, initialAccount, integrations, groups] = await Promise.all([
    api('/client-releases'), api('/operations'), api('/operations/install-account'), api('/integrations'), api('/fleet/groups'),
  ]);
  let prefill = null;
  try {
    const raw = sessionStorage.getItem('dlp-remote-install-prefill');
    if (raw) {
      sessionStorage.removeItem('dlp-remote-install-prefill');
      const parsed = JSON.parse(raw);
      if (parsed && Array.isArray(parsed.targets)) {
        const targets = parsed.targets.map(value => String(value || '').trim()).filter(Boolean).slice(0, 50);
        if (targets.length) prefill = { mode: parsed.mode === 'uninstall' ? 'uninstall' : 'install',
          targets, total: Number(parsed.total) || targets.length, skipped: Number(parsed.skipped) || 0 };
      }
    }
  } catch { /* Ignore unavailable storage or malformed prefill. */ }
  const sortedPackages = [...list(packages)].sort((a, b) => {
    const byDate = new Date(b.releasedAt || 0) - new Date(a.releasedAt || 0);
    return byDate || String(b.version || '').localeCompare(String(a.version || ''), 'ru', { numeric: true });
  });
  const latest = sortedPackages[0] || null;
  const ldaps = list(integrations).filter(item => item.kind === 'ldaps');
  const states = { scheduled: ['Запланировано', 'info'], queued: ['В очереди', 'neutral'], running: ['Выполняется', 'info'],
    succeeded: ['Готово', 'good'], completed: ['Готово', 'good'], failed: ['Ошибка', 'bad'], cancelled: ['Отменено', 'warn'],
    cancellationRequested: ['Запрошена отмена', 'warn'] };
  const stages = { validation: 'Проверка задания', importing: 'Загрузка и проверка пакета',
    installing: 'Удалённое действие на целевых компьютерах', completed: 'Завершено', cancelled: 'Отменено' };
  const number = (value) => Number(value || 0).toLocaleString('ru-RU');
  let snapshot = initial;
  let account = initialAccount || { configured: false, username: null, updatedAt: null };
  let loading = false;
  let reloadQueued = false;
  let guidedSync = null;
  const feedback = h('div', { role: 'status', class: 'stack' });
  const history = h('div');
  const jobsFeedback = h('div', { role: 'status' });
  const groupNames = [...new Set(list(groups).map(item => item.name).filter(Boolean))].sort((a, b) => a.localeCompare(b, 'ru'));
  const groupParents = new Map(list(groups).filter(item => item?.name).map(item => [item.name, item.parent || null]));
  const groupPath = name => {
    const path = [];
    const seen = new Set();
    let current = name;
    while (current && !seen.has(current)) { seen.add(current); path.unshift(current); current = groupParents.get(current); }
    return path.join(' › ');
  };
  const groupChoices = Object.fromEntries(groupNames.map(name => [name, groupPath(name)]));
  const quickOptions = h('div', { class: 'filter-grid remote-options' },
    field('Группа новых устройств', 'quickGroup', { maxlength: 80, list: 'remote-group-names',
      hint: 'Необязательно. Пустое поле оставляет устройство без группы.' }),
    field('Срок кодов регистрации, минут', 'quickMinutes', { type: 'number', required: true, min: 15, max: 120, value: 90,
      hint: 'Коды создаются на каждое имя из задания и действуют до указанного срока.' }));
  quickOptions.id = 'remote-quick-options';
  const quickGroup = quickOptions.querySelector('input[name="quickGroup"]');
  const quickMinutes = quickOptions.querySelector('input[name="quickMinutes"]');

  function readOptions() {
    const group = quickGroup.value.trim();
    if (group.length > 80) throw new Error('Название группы должно быть не длиннее 80 символов.');
    const minutes = Number(quickMinutes.value);
    if (!Number.isInteger(minutes) || minutes < 15 || minutes > 120) throw new Error('Срок кодов регистрации должен быть от 15 до 120 минут.');
    return { group, minutes };
  }

  function parseTargets(text) {
    const targets = [];
    const seen = new Set();
    for (const raw of String(text || '').split(/\r?\n|,|;/)) {
      const target = raw.trim();
      if (!target) continue;
      if (target.length > 128 || !/^[A-Za-z0-9][A-Za-z0-9.-]{0,126}$/.test(target))
        throw new Error(`Некорректное имя компьютера: «${target.slice(0, 60)}». Укажите имя или IPv4-адрес латиницей, цифрами, точками и дефисами.`);
      const key = target.toLowerCase();
      if (!seen.has(key)) { seen.add(key); targets.push(target); }
    }
    if (!targets.length) throw new Error('Укажите хотя бы один компьютер.');
    if (targets.length > 50) throw new Error('В одном задании можно указать не более 50 компьютеров.');
    return targets;
  }

  const accountBody = h('div', { class: 'panel-body stack' });
  const accountFeedback = h('div', { role: 'status' });

  function renderAccount(editing = false) {
    accountFeedback.replaceChildren();
    if (account.configured && !editing) {
      fill(accountBody,
        h('div', { class: 'remote-saved' },
          h('span', { class: 'remote-saved-main' }, h('strong', {}, account.username),
            h('small', {}, account.updatedAt ? `Сохранена ${date(account.updatedAt)} · пароль не отображается` : 'Пароль не отображается')),
          pill('Сохранена', 'good')),
        h('p', { class: 'subtle' }, 'Учётная запись используется для удалённых установки и удаления через SMB и планировщик заданий Windows. Пароль хранится зашифрованным и не возвращается API.'),
        h('div', { class: 'actions' },
          button('Изменить', { tone: 'quiet', symbol: 'settings', onclick: () => renderAccount(true) }),
          button('Удалить', { tone: 'danger-text', onclick: async () => {
            if (!await confirmAction('Удалить учётную запись?', 'Удалённые задания перестанут запускаться, пока вы не сохраните новую учётную запись.', 'Удалить')) return;
            try {
              await api('/operations/install-account', { method: 'DELETE' });
              account = { configured: false, username: null, updatedAt: null };
              renderAccount();
              accountFeedback.replaceChildren(h('p', { class: 'notice success', role: 'status' }, 'Учётная запись удалена.'));
              renderInstallPanels();
              renderUninstallHint();
              schedulePrecheck(0);
            } catch (error) { accountFeedback.replaceChildren(errorMessage(error)); }
          } })));
      return;
    }
    const accountForm = form([
      field('Учётная запись', 'username', { required: true, maxlength: 120, autocomplete: 'off',
        value: account.configured ? account.username : '', placeholder: 'DOMAIN\\admin или .\\Администратор' }),
      field('Пароль', 'password', { type: 'password', required: true, maxlength: 256, autocomplete: 'off',
        hint: 'Локальный администратор целевых компьютеров или доменная учётная запись с правами администратора.' }),
    ], 'Сохранить учётную запись', async (values) => {
      account = await api('/operations/install-account', { method: 'PUT', body: {
        username: values.get('username').trim(), password: values.get('password'),
      } });
      accountForm.elements.namedItem('password').value = '';
      renderAccount();
      accountFeedback.replaceChildren(h('p', { class: 'notice success', role: 'status' }, 'Учётная запись сохранена на сервере в зашифрованном виде.'));
      renderInstallPanels();
      renderUninstallHint();
      schedulePrecheck(0);
    });
    if (account.configured)
      accountForm.querySelector('.form-actions')?.prepend(button('Отмена', { tone: 'quiet', onclick: () => renderAccount(false) }));
    fill(accountBody,
      h('p', { class: 'text-block' }, account.configured
        ? 'Измените сохранённую учётную запись администратора для удалённых установки и удаления.'
        : 'Сохраните один раз учётную запись администратора для удалённых установки и удаления. Она подставляется автоматически в задания сервера.'),
      accountForm);
  }

  const packageBody = h('div', { class: 'panel-body stack' });
  const manualBody = h('div', { class: 'remote-method-body stack' });
  const domainBody = h('div', { class: 'remote-method-body stack' });
  const ipBody = h('div', { class: 'remote-method-body stack' });

  function renderPackage() {
    if (!latest) {
      fill(packageBody, h('p', { class: 'notice' }, 'На сервере нет подготовленного пакета Windows. ',
        link('Сформировать пакет в разделе «Пакеты Windows»', '#releases')));
      return;
    }
    const exeUrl = safeDownload(latest.downloadUrl);
    const msiUrl = safeDownload(latest.msiDownloadUrl);
    const toolUrl = safeDownload(latest.toolDownloadUrl);
    const packageFeedback = h('div', { class: 'stack', role: 'status' });
    const formats = h('div', { class: 'actions' },
      button('Пакет агента', { tone: 'primary', symbol: 'releases', title: 'Скачать сформированный пакет агента', onclick: event => downloadAgentPackage(latest, packageFeedback, event.currentTarget) }),
      exeUrl && link('Скачать EXE', exeUrl, { symbol: 'releases', download: true }),
      msiUrl && link('Скачать MSI', msiUrl, { symbol: 'releases', download: true }),
      toolUrl && link('Скачать утилиту установки', toolUrl, { symbol: 'releases', download: true }));
    fill(packageBody,
      h('div', { class: 'remote-package-head' },
        h('div', {}, h('strong', {}, latest.version ? `DLPsimple ${latest.version}` : latest.name),
          h('small', {}, latest.name)),
        pill(msiUrl ? 'EXE + MSI' : 'EXE', msiUrl ? 'good' : 'neutral')),
      listDetails([
        ['Версия', mono(latest.version)], ['Совместимый сервер', mono(latest.compatibleServer)],
        ['Размер EXE', `${(latest.size / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ`],
        ['Подготовлен', date(latest.releasedAt)], ['SHA-256 EXE', mono(latest.sha256)],
        ...(latest.msiSize ? [['Размер MSI', `${(latest.msiSize / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ`]] : []),
        ...(latest.msiSha256 ? [['SHA-256 MSI', mono(latest.msiSha256)]] : []),
        ...(latest.toolSize ? [['Размер утилиты', `${(latest.toolSize / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ`]] : []),
        ['Форматы', formats],
      ]),
      h('p', { class: 'subtle' }, 'Этот же последний пакет используют задания сервера. ZIP — для всех ПК без ключей, EXE — ручная установка, MSI — GPO/SCCM/Intune, утилита — удалённая установка с рабочей станции администратора.'),
      h('div', { class: 'actions' }, link('Импортировать новый пакет', '#releases', { tone: 'quiet', symbol: 'upload' })),
      packageFeedback);
  }

  async function queueInstall(targets, control, message) {
    if (!latest) { message.replaceChildren(errorMessage(new Error('На сервере нет подготовленного пакета Windows. Сформируйте его в разделе «Пакеты Windows».'))); return; }
    if (!account.configured) { message.replaceChildren(errorMessage(new Error('Сначала сохраните учётную запись установки.'))); return; }
    let options;
    try { options = readOptions(); }
    catch (error) { message.replaceChildren(errorMessage(error)); return; }
    if (!Array.isArray(targets) || !targets.length) { message.replaceChildren(errorMessage(new Error('Не выбраны компьютеры.'))); return; }
    if (control) control.disabled = true;
    message.replaceChildren(h('p', { class: 'subtle', role: 'status' }, 'Отправляем задание установки…'));
    try {
      await api('/operations', { method: 'POST', body: {
        operation: 'install_windows', releaseId: latest.name, targets, useSavedAccount: true,
        group: options.group, tokenMinutes: options.minutes,
      } });
      message.replaceChildren(h('p', { class: 'notice success', role: 'status' },
        `Задание установки поставлено в очередь: ${targets.join(', ')}. Статус появится в разделе «Задания установки и удаления».`));
      await reload();
    } catch (error) {
      message.replaceChildren(errorMessage(error));
    } finally {
      if (control) control.disabled = false;
    }
  }

  async function queueUninstall(targets, control, message) {
    if (!account.configured) { message.replaceChildren(errorMessage(new Error('Сначала сохраните учётную запись для удалённых заданий.'))); return; }
    if (!Array.isArray(targets) || !targets.length) { message.replaceChildren(errorMessage(new Error('Не выбраны компьютеры.'))); return; }
    if (control) control.disabled = true;
    message.replaceChildren(h('p', { class: 'subtle', role: 'status' }, 'Отправляем задание удаления агента…'));
    try {
      await api('/operations', { method: 'POST', body: { operation: 'uninstall_windows', targets, useSavedAccount: true } });
      message.replaceChildren(h('p', { class: 'notice success', role: 'status' },
        `Задание удаления агента поставлено в очередь: ${targets.join(', ')}. Статус появится в разделе «Задания установки и удаления».`));
      await reload();
    } catch (error) {
      message.replaceChildren(errorMessage(error));
    } finally {
      if (control) control.disabled = false;
    }
  }

  const manualForm = form([
    field('Компьютеры', 'targets', { type: 'textarea', rows: 4, required: true,
      hint: 'По одному имени или IPv4-адресу в строке, до 50 целей. Дубликаты удаляются автоматически.' }),
  ], 'Установить на компьютеры', async (values, message) => {
    let targets;
    try { targets = parseTargets(values.get('targets')); }
    catch (error) { message.replaceChildren(errorMessage(error)); return; }
    await queueInstall(targets, null, message);
  });

  const uninstallHint = h('p', { class: 'subtle' });
  const uninstallForm = form([
    field('Компьютеры', 'uninstallTargets', { type: 'textarea', rows: 4, required: true,
      hint: 'По одному имени или IPv4-адресу в строке, до 50 целей. Дубликаты удаляются автоматически.' }),
  ], 'Удалить агент', async (values, message) => {
    let targets;
    try { targets = parseTargets(values.get('uninstallTargets')); }
    catch (error) { message.replaceChildren(errorMessage(error)); return; }
    if (!account.configured) { message.replaceChildren(errorMessage(new Error('Сначала сохраните учётную запись выше.'))); return; }
    if (!await confirmAction('Удалить агент с компьютеров?',
      `Будут остановлены агент и служба, удалены файлы агента, задачи автообновления и автозапуск: ${targets.join(', ')}. Файл client.json и общая регистрация сохранятся.`,
      'Удалить агент')) return;
    await queueUninstall(targets, null, message);
  });
  const uninstallSubmit = uninstallForm.querySelector('button[type="submit"]');
  if (uninstallSubmit) { uninstallSubmit.classList.remove('primary'); uninstallSubmit.classList.add('danger'); }
  function renderUninstallHint() {
    uninstallHint.textContent = account.configured
      ? `Задание выполнится с сохранённой учётной записью ${account.username}. Пакет для удаления не требуется.`
      : 'Сначала сохраните учётную запись для удалённых заданий выше. Пакет для удаления не требуется.';
  }

  const ipPreview = h('div', { class: 'remote-ip-preview', role: 'status' });
  const ipForm = form([
    field('Режим диапазона', 'ipMode', { choices: { range: 'Диапазон от–до', cidr: 'Подсеть CIDR' }, value: 'range' }),
    field('Первый IPv4-адрес', 'ipFrom', { placeholder: '192.168.1.10', inputmode: 'decimal', maxlength: 15 }),
    field('Последний IPv4-адрес', 'ipTo', { placeholder: '192.168.1.20', inputmode: 'decimal', maxlength: 15 }),
    field('Подсеть CIDR', 'ipCidr', { placeholder: '192.168.1.0/28', maxlength: 18 }),
  ], 'Проверить диапазон', async (values, message) => {
    const mode = values.get('ipMode');
    const result = mode === 'cidr'
      ? expandIpCidr(values.get('ipCidr'))
      : expandIpRange(values.get('ipFrom'), values.get('ipTo'));
    if (result.error) { message.replaceChildren(errorMessage(new Error(result.error))); fill(ipPreview); return; }
    const installButton = button(`Установить на ${number(result.targets.length)} адресов`, { tone: 'primary', symbol: 'releases',
      onclick: event => void queueInstall(result.targets, event.currentTarget, message) });
    fill(ipPreview,
      h('p', { class: 'notice' }, `Проверено адресов: ${number(result.targets.length)}. Установка выполняется по SMB на каждый адрес; убедитесь, что это рабочие станции, а не сетевое оборудование.`),
      h('div', { class: 'remote-target-chips' }, result.targets.map(host => h('span', { class: 'remote-chip' }, host))),
      h('div', { class: 'actions' }, installButton));
    message.replaceChildren();
  }, { compact: true });
  const ipMode = ipForm.elements.namedItem('ipMode');
  const syncIpFields = () => {
    const cidr = ipMode.value === 'cidr';
    for (const name of ['ipFrom', 'ipTo']) ipForm.elements.namedItem(name).closest('.field').hidden = cidr;
    ipForm.elements.namedItem('ipCidr').closest('.field').hidden = !cidr;
  };
  ipMode.addEventListener('change', () => { syncIpFields(); if (ipPreview.hasChildNodes()) fill(ipPreview); });
  syncIpFields();
  ipForm.addEventListener('input', () => { if (ipPreview.hasChildNodes()) fill(ipPreview); });

  function renderInstallPanels() {
    renderPackage();
    if (!account.configured) {
      fill(manualBody, h('p', { class: 'notice' }, 'Сначала сохраните учётную запись для удалённых заданий выше.'),
        !latest ? h('p', { class: 'notice' }, 'Также нужен подготовленный пакет Windows.') : null);
    } else {
      fill(manualBody, manualForm);
    }
  }

  function renderDomainPanel() {
    if (!ldaps.length) {
      fill(domainBody,
        h('p', { class: 'notice' }, 'Каталог LDAPS не подключён. Настройте подключение к домену, чтобы искать компьютеры по имени.'),
        link('Настроить LDAPS', '#integrations?kind=ldaps', { tone: 'quiet', symbol: 'integrations' }));
      return;
    }
    const profileField = field('Профиль LDAPS', 'profileId', { required: true,
      choices: Object.fromEntries(ldaps.map(item => [item.id, item.name])), value: ldaps[0].id });
    const queryField = field('Поиск компьютера', 'q', { type: 'search', maxlength: 100, placeholder: 'Начало имени, например PC-' });
    const results = h('div', { class: 'stack', role: 'status' });
    const searchForm = form([profileField, queryField], 'Найти', async (values) => {
      const q = values.get('q').trim();
      if (q.length < 2) throw new Error('Введите минимум два символа имени компьютера.');
      results.replaceChildren(h('p', { class: 'subtle', role: 'status' }, 'Ищем компьютеры в каталоге…'));
      try {
        const found = await api(`/integrations/${id(values.get('profileId'))}/directory?${new URLSearchParams({ kind: 'computers', q })}`);
        const items = list(found.items);
        if (!items.length) { results.replaceChildren(h('p', { class: 'empty' }, 'Компьютеры по запросу не найдены.')); return; }
        fill(results, table('Компьютеры домена', ['Компьютер', 'DNS-имя', 'Расположение', 'Установка'],
          items.map(item => {
            const target = String(item.name || '').replace(/\$$/, '').trim();
            return [h('strong', {}, val(target)), val(item.login && item.login !== target ? item.login : null),
              h('code', { class: 'break-word' }, val(item.dn)),
              button('Установить', { tone: 'primary', onclick: event => {
                if (!target) { results.replaceChildren(errorMessage(new Error('В записи каталога нет имени компьютера.'))); return; }
                void queueInstall([target], event.currentTarget, results);
              } })];
          }), 'Компьютеры не найдены.', { sortable: false }),
          found.truncated && h('p', { class: 'subtle' }, 'Показаны первые 25 компьютеров. Уточните запрос.'));
      } catch (error) {
        results.replaceChildren(errorMessage(error));
      }
    }, { compact: true });
    fill(domainBody,
      h('p', { class: 'text-block' }, 'Найдите компьютер в домене и нажмите «Установить». Задание использует сохранённую учётную запись и последний пакет Windows.'),
      searchForm, results);
  }

  renderAccount();
  renderInstallPanels();
  renderUninstallHint();
  renderDomainPanel();
  fill(ipBody, ipForm, ipPreview);

  const refreshHistory = button('Обновить', { symbol: 'refresh', onclick: () => reload() });
  const accountPanel = panel('Учётная запись для удалённых заданий', [accountBody, accountFeedback]);
  const uninstallPanel = panel('Удалённое удаление агента через задания сервера',
    h('div', { class: 'panel-body stack' },
      h('p', { class: 'text-block' }, 'Удаление выполняется обработчиком на сервере по SMB с сохранённой учётной записью: останавливаются агент и служба, удаляются файлы агента, задачи автообновления и автозапуск. Файл client.json и общая регистрация сохраняются.'),
      uninstallHint,
      uninstallForm));
  const legacySteps = disclosure('Установка через задания сервера (старый способ)', [
    h('datalist', { id: 'remote-group-names' }, groupNames.map(name => h('option', { value: name }))),
    h('div', { class: 'remote-steps' },
      panel(h('span', { class: 'remote-step-title' }, h('span', { class: 'remote-step-number' }, '1'), 'Пакет Windows'), packageBody),
      panel(h('span', { class: 'remote-step-title' }, h('span', { class: 'remote-step-number' }, '2'), 'Параметры установки'),
        h('div', { class: 'panel-body stack' }, quickOptions,
          h('p', { class: 'subtle' }, 'Агент устанавливается сразу и запускается после следующего входа пользователя Windows. Автоматическая перезагрузка целевых компьютеров не выполняется.'))),
      panel(h('span', { class: 'remote-step-title' }, h('span', { class: 'remote-step-number' }, '3'), 'Выбор компьютеров'),
        h('div', { class: 'remote-methods' },
          h('section', { class: 'remote-method' }, h('h3', {}, 'Из каталога LDAPS'), domainBody),
          h('section', { class: 'remote-method' }, h('h3', {}, 'По списку имён'), manualBody),
          h('section', { class: 'remote-method' }, h('h3', {}, 'По диапазону IPv4'), ipBody)))),
    h('p', { class: 'subtle' }, 'Установленный клиент получает задачу автообновления «DLPsimple Agent Update» и далее обновляется подписанным пакетом с сервера.'),
  ]);
  const jobsPanel = panel('Задания установки и удаления',
    [h('div', { class: 'panel-body stack' }, jobsFeedback, history)], refreshHistory);

  const latestVersion = latest?.version || '';
  const hasMsi = Boolean(latest && (latest.msiName || safeDownload(latest.msiDownloadUrl)));
  let prefillNotified = false;
  const guidedState = {
    actionKind: prefill?.mode === 'uninstall' ? 'uninstall' : 'install',
    sourceMode: prefill ? 'list' : 'group',
    sourceGroup: groupNames[0] || '',
    includeChildren: false,
    mask: '',
    listText: prefill ? prefill.targets.join('\n') : '',
    format: 'exe',
    group: prefill ? '' : (groupNames[0] || ''),
    minutes: 90,
  };
  let candidates = [];
  let candidateMeta = { loading: false, total: 0, fetched: 0, excluded: 0, error: null, message: '' };
  const checkedHosts = new Map();
  let candidateSeq = 0;
  let precheck = null;
  let precheckError = null;
  let precheckLoading = false;
  let precheckStale = true;
  let precheckTimer = null;
  let precheckSeq = 0;
  let submitting = false;
  let guidedMounted = false;
  let lastActiveKey = '';
  let listTextarea = null;
  let regGroupSelect = null;
  let minutesInput = null;
  let candidateSummaryEl = null;
  let candidateAllCheckbox = null;

  const guidedFeedback = h('div', { class: 'stack', role: 'status' });
  const actionField = field('Действие', 'guidedAction', {
    choices: { install: 'Установка или обновление агента', uninstall: 'Удаление агента' }, value: guidedState.actionKind });
  const actionSelect = actionField.querySelector('select');
  const sourceField = field('Способ выбора целей', 'guidedSource', {
    choices: { group: 'По группе активов', mask: 'По маске имени', list: 'Список или адреса вручную' }, value: guidedState.sourceMode });
  const sourceSelect = sourceField.querySelector('select');
  const modeHost = h('div', { class: 'stack' });
  const candidateHost = h('div', { class: 'stack' });

  const formatField = field('Формат пакета', 'guidedFormat', {
    choices: { exe: 'EXE (установщик Inno Setup)', msi: 'MSI (Windows Installer)' }, value: guidedState.format });
  const formatSelect = formatField.querySelector('select');
  if (!hasMsi) {
    const msiOption = formatSelect.querySelector('option[value="msi"]');
    if (msiOption) msiOption.disabled = true;
  }
  const regGroupField = field('Группа регистрации новых устройств', 'guidedRegGroup', {
    choices: { '': 'Общая политика (без группы)', ...groupChoices }, value: guidedState.group,
    hint: 'Необязательно. Группа назначается новым устройствам при регистрации агента.' });
  regGroupSelect = regGroupField.querySelector('select');
  const minutesField = field('Срок кодов регистрации, минут', 'guidedMinutes', {
    type: 'number', required: true, min: 15, max: 120, value: guidedState.minutes, hint: 'От 15 до 120 минут.' });
  minutesInput = minutesField.querySelector('input');
  formatSelect.addEventListener('change', () => { guidedState.format = formatSelect.value; schedulePrecheck(0); });
  regGroupSelect.addEventListener('change', () => { guidedState.group = regGroupSelect.value; });
  minutesInput.addEventListener('input', () => { guidedState.minutes = minutesInput.value; });

  const step2 = h('section', { class: 'ag-guide-step stack' },
    h('h3', {}, 'Шаг 2 — Параметры пакета и регистрации'),
    h('div', { class: 'filter-grid' }, formatField, regGroupField, minutesField),
    !latest && h('p', { class: 'notice' }, 'На сервере нет подготовленного пакета Windows. ',
      link('Сформировать пакет в разделе «Пакеты Windows»', '#releases')),
    latest && !hasMsi && h('p', { class: 'subtle' }, 'В каталоге нет MSI — доступна установка только в формате EXE.'),
    h('p', { class: 'subtle' }, 'Агенты после установки сами регистрируются на сервере и далее автоматически обновляются на последний пакет. Для уже установленного актуального агента повторная установка не нужна — такие цели сняты с отметки по умолчанию.'));

  const readyHost = h('div', { class: 'stack' });
  const issuesHost = h('div', { class: 'stack' });
  const targetStats = h('p', { class: 'subtle', role: 'status' });
  const inputNotice = h('div', { class: 'stack', role: 'status' });
  const busyNoticeHost = h('div', { class: 'stack' });
  const primaryButton = button('Установить агент (0)', { tone: 'primary', symbol: 'releases',
    onclick: () => void submitGuided() });
  const precheckButton = button('Проверить готовность', { tone: 'quiet', symbol: 'refresh', onclick: () => {
    clearTimeout(precheckTimer);
    precheckTimer = null;
    void runPrecheck();
  } });
  const step3 = h('section', { class: 'ag-guide-step stack' },
    h('div', { class: 'ag-step-head' }, h('h3', {}, 'Шаг 3 — Проверка готовности сервера'), precheckButton),
    readyHost, issuesHost, targetStats, inputNotice, busyNoticeHost,
    h('div', { class: 'actions' }, primaryButton));

  const guidedPanel = panel('Удалённая установка и удаление через сервер',
    h('div', { class: 'panel-body stack install-hub' },
      h('p', { class: 'text-block' }, 'Сформируйте список целей по группе активов или маске, проверьте готовность сервера и поставьте задание. Пакет устанавливается по SMB под учётной записью администратора без входа в консоль на целевом ПК.'),
      h('section', { class: 'ag-guide-step stack' },
        h('h3', {}, 'Шаг 1 — Цели'),
        h('div', { class: 'filter-grid' }, actionField, sourceField),
        modeHost, candidateHost),
      step2, step3, guidedFeedback));

  guidedSync = () => updatePrimaryButton();
  actionSelect.addEventListener('change', () => {
    guidedState.actionKind = actionSelect.value;
    applyActionUi();
    if (guidedState.sourceMode !== 'list' && !candidateMeta.loading) {
      applyDefaultChecks();
      renderCandidates();
    }
    schedulePrecheck(0);
  });
  sourceSelect.addEventListener('change', () => {
    guidedState.sourceMode = sourceSelect.value;
    candidateSeq += 1;
    guidedState.group = guidedState.sourceMode === 'group' ? (guidedState.sourceGroup || groupNames[0] || '') : '';
    if (regGroupSelect) regGroupSelect.value = guidedState.group;
    renderModeControls();
    if (guidedState.sourceMode === 'group') {
      if (groupNames.length) void loadGroupCandidates();
      else schedulePrecheck(0);
    } else schedulePrecheck(0);
  });

  renderModeControls();
  applyActionUi();
  updatePrimaryButton();
  lastActiveKey = activeOperation() ? String(activeOperation().id || activeOperation().operation) : '';
  guidedMounted = true;
  if (guidedState.sourceMode === 'group') {
    if (groupNames.length) void loadGroupCandidates();
    else schedulePrecheck(0);
  } else schedulePrecheck(0);

  function isWindowsItem(item) {
    return item?.sourceKind ? item.sourceKind === 'windows' : /windows/i.test(String(item?.os || ''));
  }

  function parseListText(text) {
    const tokens = [];
    const invalid = [];
    const seen = new Set();
    for (const raw of String(text || '').split(/\r?\n|,|;/)) {
      const token = raw.trim();
      if (!token) continue;
      if (token.length > 128 || !/^[A-Za-z0-9][A-Za-z0-9.-]{0,126}$/.test(token)) {
        if (!invalid.includes(token)) invalid.push(token);
        continue;
      }
      const key = token.toLowerCase();
      if (seen.has(key)) continue;
      seen.add(key);
      tokens.push(token);
    }
    return { tokens, invalid };
  }

  function readTargets() {
    if (guidedState.sourceMode === 'list') {
      if (listTextarea) guidedState.listText = listTextarea.value;
      const parsed = parseListText(guidedState.listText);
      return { targets: parsed.tokens, invalid: parsed.invalid };
    }
    const targets = [];
    const seen = new Set();
    for (const entry of checkedHosts.values()) {
      const host = String(entry?.hostname || '').trim();
      if (!host || seen.has(host.toLowerCase())) continue;
      seen.add(host.toLowerCase());
      targets.push(host);
    }
    return { targets, invalid: [] };
  }

  function activeOperation() {
    return list(snapshot.items).find(item => (item.operation === 'install_windows' || item.operation === 'uninstall_windows')
      && ['scheduled', 'queued', 'running'].includes(item.status)) || null;
  }

  function applyActionUi() {
    step2.hidden = guidedState.actionKind !== 'install';
    updatePrimaryButton();
  }

  function renderGuidedBusyNotice(active) {
    const key = active ? String(active.id || active.operation) : '';
    const changed = key !== lastActiveKey;
    lastActiveKey = key;
    busyNoticeHost.replaceChildren(...(active
      ? [h('p', { class: 'notice' }, 'На сервере уже выполняется задание — дождитесь завершения.')] : []));
    if (changed && guidedMounted) schedulePrecheck(0);
  }

  function updatePrimaryButton() {
    const { targets, invalid } = readTargets();
    const count = targets.length;
    const label = guidedState.actionKind === 'uninstall' ? 'Удалить агент' : 'Установить агент';
    primaryButton.replaceChildren(`${label} (${number(count)})`);
    primaryButton.className = `button ${guidedState.actionKind === 'uninstall' ? 'danger' : 'primary'}`;
    const active = activeOperation();
    renderGuidedBusyNotice(active);
    const notices = [];
    if (invalid.length) {
      notices.push(h('p', { class: 'notice error' },
        `Некорректные цели: ${invalid.slice(0, 5).map(value => `«${value.slice(0, 60)}»`).join(', ')}${invalid.length > 5 ? ` и ещё ${invalid.length - 5}` : ''}. Укажите имя компьютера или IPv4-адрес латиницей, цифрами, точками и дефисами.`));
    }
    if (count > 50) {
      notices.push(h('p', { class: 'notice' }, `Выбрано ${number(count)} целей — максимум 50 в одном задании. Снимите лишние отметки.`));
    }
    inputNotice.replaceChildren(...notices);
    const blocked = submitting || precheckLoading || precheckStale || count < 1 || count > 50 || invalid.length > 0
      || !precheck || precheck.ok !== true || Boolean(active)
      || (guidedState.sourceMode !== 'list' && candidateMeta.loading);
    primaryButton.disabled = blocked;
  }

  function schedulePrecheck(delay = 300) {
    precheckStale = true;
    clearTimeout(precheckTimer);
    precheckTimer = setTimeout(() => { precheckTimer = null; void runPrecheck(); }, delay);
    if (guidedMounted) { renderPrecheck(); updatePrimaryButton(); }
  }

  async function runPrecheck() {
    if (!main.isConnected) return;
    const { targets: initialTargets } = readTargets();
    if (!initialTargets.length) {
      clearTimeout(precheckTimer);
      precheckTimer = null;
      precheck = null;
      precheckError = null;
      precheckLoading = false;
      precheckStale = false;
      precheckSeq += 1;
      renderPrecheck();
      updatePrimaryButton();
      return;
    }
    const seq = ++precheckSeq;
    clearTimeout(precheckTimer);
    precheckTimer = null;
    precheckLoading = true;
    precheckError = null;
    precheckStale = false;
    renderPrecheck();
    updatePrimaryButton();
    const { targets } = readTargets();
    const body = {
      operation: guidedState.actionKind === 'uninstall' ? 'uninstall_windows' : 'install_windows',
      targets: targets.slice(0, 200),
    };
    if (guidedState.actionKind === 'install') {
      body.releaseId = guidedState.format === 'msi' ? (latest?.msiName || latest?.name || '') : (latest?.name || '');
    }
    try {
      const result = await api('/operations/install-precheck', { method: 'POST', body });
      if (seq !== precheckSeq || !main.isConnected) return;
      precheck = result;
      precheckError = null;
    } catch (error) {
      if (seq !== precheckSeq || !main.isConnected) return;
      precheck = null;
      precheckError = error;
    } finally {
      if (seq === precheckSeq) {
        precheckLoading = false;
        if (main.isConnected) { renderPrecheck(); updatePrimaryButton(); }
      }
    }
  }

  function readyItem(label, badge) {
    return h('div', { class: 'ag-ready-item' }, h('span', { class: 'ag-ready-label' }, label), badge);
  }

  function statsText(result = precheck) {
    const { targets } = readTargets();
    let text = `Выбрано целей: ${number(targets.length)} (допустимо 1–50)`;
    const infos = list(result?.targetInfos);
    const offlineCount = infos.filter(info => info?.status === 'offline').length;
    const oldOsCount = infos.filter(info => info?.osSupported === false).length;
    if (guidedState.actionKind === 'install') {
      const latestCount = infos.filter(info => {
        if (!info) return false;
        if (typeof info.latestAgent === 'boolean') return info.latestAgent;
        if (latestVersion && info.version === latestVersion) return true;
        return Boolean(info.latestAgent && info.version && info.latestAgent === info.version);
      }).length;
      text += ` · уже на версии ${latestVersion || '—'}: ${number(latestCount)} · вне сети: ${number(offlineCount)} · устаревшая ОС: ${number(oldOsCount)}`;
    } else {
      text += ` · вне сети: ${number(offlineCount)} · устаревшая ОС: ${number(oldOsCount)}`;
    }
    return text;
  }

  function renderPrecheck() {
    if (!precheck && !precheckError && (precheckLoading || precheckStale)) {
      readyHost.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Проверка готовности…'));
      issuesHost.replaceChildren();
      targetStats.textContent = statsText();
      return;
    }
    if (precheckError) {
      readyHost.replaceChildren(errorMessage(precheckError),
        button('Проверить готовность', { tone: 'quiet', symbol: 'refresh', onclick: () => void runPrecheck() }));
      issuesHost.replaceChildren();
      targetStats.textContent = statsText();
      return;
    }
    if (!precheck) {
      readyHost.replaceChildren(h('p', { class: 'subtle' }, 'Выберите цели, чтобы проверить готовность сервера.'));
      issuesHost.replaceChildren();
      targetStats.textContent = statsText();
      return;
    }
    const result = precheck;
    const items = [
      readyItem('Обработчик заданий', result.workerRecent ? pill('На связи', 'good') : pill('Не на связи', 'bad')),
      readyItem('Impacket на сервере', result.impacketKnown
        ? (result.impacketAvailable ? pill('Доступен', 'good') : pill('Не установлен', 'bad'))
        : pill('Нет данных', 'neutral')),
      readyItem('Учётная запись', result.accountConfigured
        ? pill(`Сохранена: ${result.accountUsername || ''}`, 'good') : pill('Не сохранена', 'warn')),
      readyItem('Пакет', result.package?.available
        ? pill(`Пакет ${result.package.version || result.package.releaseId || ''}`, 'good') : pill('Нет пакета', 'bad')),
      readyItem('Очередь обслуживания', result.conflictActive
        ? pill('Занята другой операцией', 'warn') : pill('Свободна', 'good')),
    ];
    const loadingNote = precheckLoading || precheckStale
      ? h('p', { class: 'subtle', role: 'status' }, 'Обновление проверки…') : null;
    readyHost.replaceChildren(h('div', { class: 'ag-ready-row' }, items));
    if (loadingNote) readyHost.append(loadingNote);
    const issues = [...list(result.issues)].sort((a, b) => (a?.level === 'error' ? 0 : 1) - (b?.level === 'error' ? 0 : 1));
    const issueNodes = issues.map(issue => {
      const isError = issue?.level === 'error';
      const code = String(issue?.code || '');
      const node = h('div', { class: isError ? 'notice error' : 'notice' },
        h('p', {}, h('strong', {}, isError ? 'Ошибка: ' : 'Предупреждение: '), String(issue?.message || '')));
      if (code === 'account-missing') {
        node.append(button('Перейти к учётной записи', { tone: 'quiet', symbol: 'settings', onclick: () => {
          accountPanel?.scrollIntoView({ behavior: 'smooth', block: 'center' });
        } }));
      }
      if (code === 'helper-offline') {
        node.append(link('Открыть обслуживание', '#operations', { tone: 'quiet', symbol: 'arrow' }));
      }
      return node;
    });
    const warningInfos = list(result.targetInfos).filter(info => info?.warning);
    if (warningInfos.length) {
      issueNodes.push(h('div', { class: 'notice' }, h('p', {}, 'Замечания по выбранным целям:'),
        h('ul', { class: 'ag-target-warnings' }, warningInfos.map(info => h('li', {},
          h('strong', {}, info.hostname || info.target || '—'), ' — ', String(info.warning))))));
    }
    issuesHost.replaceChildren(...issueNodes);
    targetStats.textContent = statsText(result);
  }

  async function fetchAllPages(buildParams) {
    const items = [];
    let total = 0;
    for (let pageIndex = 1; pageIndex <= 5; pageIndex++) {
      const params = buildParams(pageIndex);
      params.set('page', String(pageIndex));
      params.set('size', '100');
      params.set('status', 'active');
      params.set('sort', 'hostname');
      params.set('direction', 'asc');
      const data = await api(`/fleet/devices?${params}`);
      total = Number(data.total) || 0;
      const pageItems = list(data.items);
      items.push(...pageItems);
      if (items.length >= total || !pageItems.length) break;
    }
    return { items, total };
  }

  function applyDefaultChecks() {
    checkedHosts.clear();
    for (const item of candidates) {
      const host = String(item.hostname || '').trim();
      if (!host) continue;
      const latestOn = Boolean(latestVersion) && item.version === latestVersion;
      if (guidedState.actionKind === 'install' ? !latestOn : true) checkedHosts.set(host.toLowerCase(), { hostname: host, item });
    }
  }

  function applyCandidates(items, total) {
    const windows = [];
    let excluded = 0;
    for (const item of list(items)) {
      if (!item || item.revoked) continue;
      if (!isWindowsItem(item)) { excluded += 1; continue; }
      const host = String(item.hostname || '').trim();
      if (!host || !/^[A-Za-z0-9][A-Za-z0-9.-]{0,126}$/.test(host)) { excluded += 1; continue; }
      windows.push(item);
    }
    candidates = windows;
    candidateMeta = { loading: false, total: Number(total) || windows.length, fetched: list(items).length, excluded, error: null, message: '' };
    applyDefaultChecks();
    renderCandidates();
    updatePrimaryButton();
    schedulePrecheck(0);
  }

  async function loadGroupCandidates() {
    const group = guidedState.sourceGroup;
    const desc = guidedState.includeChildren;
    candidateSeq += 1;
    const gen = candidateSeq;
    candidates = [];
    checkedHosts.clear();
    if (!group) {
      candidateMeta = { loading: false, total: 0, fetched: 0, excluded: 0, error: null, message: '' };
      renderCandidates();
      schedulePrecheck(0);
      return;
    }
    candidateMeta = { loading: true, total: 0, fetched: 0, excluded: 0, error: null, message: '' };
    candidateSummaryEl = null;
    candidateAllCheckbox = null;
    precheckStale = true;
    renderCandidates();
    updatePrimaryButton();
    try {
      const { items, total } = await fetchAllPages(() => {
        const params = new URLSearchParams({ group });
        if (desc) params.set('includeDescendants', 'true');
        return params;
      });
      if (gen !== candidateSeq || !main.isConnected) return;
      applyCandidates(items, total);
    } catch (error) {
      if (gen !== candidateSeq || !main.isConnected) return;
      candidateMeta = { loading: false, total: 0, fetched: 0, excluded: 0, error, message: '' };
      candidates = [];
      checkedHosts.clear();
      renderCandidates();
      updatePrimaryButton();
    }
  }

  async function loadMaskCandidates(term) {
    const mask = String(term || '').trim();
    guidedState.mask = mask;
    candidateSeq += 1;
    const gen = candidateSeq;
    candidates = [];
    checkedHosts.clear();
    candidateSummaryEl = null;
    candidateAllCheckbox = null;
    if (!mask) {
      candidateMeta = { loading: false, total: 0, fetched: 0, excluded: 0, error: null, message: 'Введите маску имени, например WS-*.' };
      renderCandidates();
      schedulePrecheck(0);
      return;
    }
    candidateMeta = { loading: true, total: 0, fetched: 0, excluded: 0, error: null, message: '' };
    precheckStale = true;
    renderCandidates();
    updatePrimaryButton();
    try {
      const { items, total } = await fetchAllPages(() => new URLSearchParams({ q: mask }));
      if (gen !== candidateSeq || !main.isConnected) return;
      applyCandidates(items, total);
    } catch (error) {
      if (gen !== candidateSeq || !main.isConnected) return;
      candidateMeta = { loading: false, total: 0, fetched: 0, excluded: 0, error, message: '' };
      candidates = [];
      checkedHosts.clear();
      renderCandidates();
      updatePrimaryButton();
    }
  }

  function updateCandidateSummary() {
    if (!candidateSummaryEl) return;
    const chosen = candidates.filter(item => checkedHosts.has(String(item.hostname || '').trim().toLowerCase())).length;
    candidateSummaryEl.textContent = `Найдено активов: ${number(candidateMeta.total || candidates.length)} · показано Windows: ${number(candidates.length)} · выбрано: ${number(chosen)}.`;
    if (candidateAllCheckbox) {
      candidateAllCheckbox.checked = chosen > 0 && chosen === candidates.length;
      candidateAllCheckbox.indeterminate = chosen > 0 && chosen < candidates.length;
    }
  }

  function renderCandidates() {
    candidateSummaryEl = null;
    candidateAllCheckbox = null;
    if (guidedState.sourceMode === 'list') { candidateHost.replaceChildren(); return; }
    if (candidateMeta.loading) {
      candidateHost.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Загрузка активов…'));
      return;
    }
    if (candidateMeta.error) {
      candidateHost.replaceChildren(h('div', { class: 'stack' }, errorMessage(candidateMeta.error),
        button('Повторить попытку', { symbol: 'refresh', onclick: () => {
          if (guidedState.sourceMode === 'group') void loadGroupCandidates();
          else void loadMaskCandidates(guidedState.mask);
        } })));
      return;
    }
    if (!candidates.length) {
      const emptyMessage = guidedState.sourceMode === 'mask' && !guidedState.mask
        ? (candidateMeta.message || 'Введите маску имени и нажмите «Найти активы».')
        : 'Windows-активы не найдены.';
      candidateHost.replaceChildren(h('p', { class: guidedState.sourceMode === 'mask' && !guidedState.mask ? 'notice' : 'empty' }, emptyMessage));
      return;
    }
    candidateSummaryEl = h('p', { class: 'count ag-candidates-summary', role: 'status' });
    const nodes = [candidateSummaryEl];
    const notes = [];
    if (candidateMeta.total > candidateMeta.fetched) {
      notes.push(`Показаны первые ${number(candidateMeta.fetched)} из ${number(candidateMeta.total)} активов. Сузьте группу или используйте маску.`);
    }
    if (candidateMeta.excluded) notes.push(`Исключено не-Windows или некорректных активов: ${number(candidateMeta.excluded)}.`);
    if (notes.length) nodes.push(h('p', { class: 'notice' }, notes.join(' ')));
    candidateAllCheckbox = h('input', { type: 'checkbox', 'aria-label': 'Выбрать все показанные активы', onchange: () => {
      for (const item of candidates) {
        const host = String(item.hostname || '').trim();
        const key = host.toLowerCase();
        if (candidateAllCheckbox.checked) checkedHosts.set(key, { hostname: host, item });
        else checkedHosts.delete(key);
      }
      for (const box of candidateHost.querySelectorAll('input[data-cand-index]')) {
        const item = candidates[Number(box.dataset.candIndex)];
        box.checked = checkedHosts.has(String(item?.hostname || '').trim().toLowerCase());
      }
      updateCandidateSummary();
      updatePrimaryButton();
      schedulePrecheck(300);
    } });
    const rows = candidates.map((item, index) => {
      const host = String(item.hostname || '').trim();
      const key = host.toLowerCase();
      const checkbox = h('input', { type: 'checkbox', 'data-cand-index': String(index), 'aria-label': `Выбрать ${host}`,
        onchange: event => {
          if (event.currentTarget.checked) checkedHosts.set(key, { hostname: host, item });
          else checkedHosts.delete(key);
          updateCandidateSummary();
          updatePrimaryButton();
          schedulePrecheck(300);
        } });
      checkbox.checked = checkedHosts.has(key);
      const isLatest = Boolean(latestVersion) && item.version === latestVersion;
      return [checkbox,
        h('div', { class: 'cell-stack' }, h('strong', {}, host), item.hostDomain && h('small', {}, item.hostDomain)),
        item.group ? groupPath(item.group) : 'Без группы',
        val(item.os),
        h('div', { class: 'cell-stack' }, item.version ? mono(item.version) : '—'),
        pill(...(deviceStates[item.status] || [val(item.status), 'neutral'])),
        isLatest ? pill('уже последняя версия', 'good') : '—'];
    });
    nodes.push(h('div', { class: 'ag-candidates' }, table('Активы Windows',
      [candidateAllCheckbox, 'Актив', 'Группа', 'ОС', 'Версия', 'Связь', 'Примечание'], rows,
      'Windows-активы не найдены.', { sortable: false })));
    candidateHost.replaceChildren(...nodes);
    updateCandidateSummary();
  }

  function renderModeControls() {
    modeHost.replaceChildren();
    candidates = [];
    checkedHosts.clear();
    candidateSeq += 1;
    candidateMeta = { loading: false, total: 0, fetched: 0, excluded: 0, error: null, message: '' };
    candidateHost.replaceChildren();
    candidateSummaryEl = null;
    candidateAllCheckbox = null;
    if (guidedState.sourceMode === 'list') {
      if (prefill && !prefillNotified) {
        prefillNotified = true;
        const parts = [`Список целей перенесён из другого раздела: ${number(prefill.targets.length)}.`];
        if (prefill.total > prefill.targets.length) {
          parts.push(`Показаны первые ${number(prefill.targets.length)} из ${number(prefill.total)} выбранных активов — в одно задание помещается не более 50 целей.`);
        }
        if (prefill.skipped > 0) {
          parts.push(`Пропущено активов без Windows-агента или с некорректным именем компьютера: ${number(prefill.skipped)}.`);
        }
        modeHost.append(h('p', { class: 'notice' }, parts.join(' ')));
      }
      const listField = field('Компьютеры или адреса', 'guidedList', { type: 'textarea', rows: 5,
        value: guidedState.listText, placeholder: 'По одному имени или IPv4 в строке, до 50 целей',
        hint: 'По одному имени или IPv4-адресу в строке, до 50 целей. Дубликаты удаляются автоматически.' });
      listTextarea = listField.querySelector('textarea');
      listTextarea.addEventListener('input', () => {
        guidedState.listText = listTextarea.value;
        updatePrimaryButton();
        schedulePrecheck(300);
      });
      const addMaskField = field('Добавить активы по маске', 'guidedAddMask', { type: 'search', maxlength: 128, placeholder: 'PC-*' });
      const addMaskForm = form([addMaskField], 'Добавить по маске', async (values, message) => {
        const term = values.get('guidedAddMask').trim();
        if (!term) throw new Error('Введите маску имени, например PC-*.');
        message.replaceChildren(h('p', { class: 'subtle', role: 'status' }, 'Ищем активы по маске…'));
        const found = await fetchAllPages(() => new URLSearchParams({ q: term }));
        const hostnames = [];
        const seen = new Set();
        for (const item of found.items) {
          if (!item || item.revoked || !isWindowsItem(item)) continue;
          const host = String(item.hostname || '').trim();
          if (!host || !/^[A-Za-z0-9][A-Za-z0-9.-]{0,126}$/.test(host) || seen.has(host.toLowerCase())) continue;
          seen.add(host.toLowerCase());
          hostnames.push(host);
        }
        if (!hostnames.length) {
          message.replaceChildren(h('p', { class: 'notice' }, 'По маске активы Windows не найдены.'));
          return;
        }
        const rawLines = listTextarea.value.split(/\r?\n|,|;/).map(token => token.trim()).filter(Boolean);
        const existing = new Set(rawLines.map(token => token.toLowerCase()));
        const added = [];
        for (const host of hostnames) {
          if (existing.has(host.toLowerCase())) continue;
          existing.add(host.toLowerCase());
          added.push(host);
        }
        if (added.length) {
          listTextarea.value = [...rawLines, ...added].join('\n');
          guidedState.listText = listTextarea.value;
          updatePrimaryButton();
          schedulePrecheck(300);
        }
        message.replaceChildren(...[
          h('p', { class: added.length ? 'notice success' : 'notice', role: 'status' },
            added.length ? `Добавлено активов по маске: ${number(added.length)}.` : 'Все найденные активы уже есть в списке.'),
          found.total > found.items.length
            ? h('p', { class: 'subtle' }, `Найдено ${number(found.total)} активов, показаны первые ${number(found.items.length)}.`) : null,
        ].filter(Boolean));
      }, { compact: true });
      modeHost.append(listField, addMaskForm);
      return;
    }
    listTextarea = null;
    if (guidedState.sourceMode === 'group') {
      if (!groupNames.length) {
        modeHost.append(h('p', { class: 'notice' },
          'Именованных групп нет. Создайте группу в разделе «Группы активов» или выберите другой способ выбора целей. ',
          link('Группы активов', '#asset-groups', { tone: 'quiet', symbol: 'arrow' })));
        return;
      }
      const groupField = field('Группа активов', 'guidedGroup', { choices: groupChoices,
        value: guidedState.sourceGroup || groupNames[0] });
      const groupSelect = groupField.querySelector('select');
      guidedState.sourceGroup = groupSelect.value;
      const descField = field('Вложенные группы', 'guidedDescendants', {
        choices: { false: 'Только эта группа', true: 'Вместе с дочерними' }, value: String(guidedState.includeChildren) });
      const descSelect = descField.querySelector('select');
      groupSelect.addEventListener('change', () => {
        guidedState.sourceGroup = groupSelect.value;
        guidedState.group = guidedState.sourceGroup;
        if (regGroupSelect) regGroupSelect.value = guidedState.group;
        void loadGroupCandidates();
      });
      descSelect.addEventListener('change', () => {
        guidedState.includeChildren = descSelect.value === 'true';
        void loadGroupCandidates();
      });
      modeHost.append(h('div', { class: 'filter-grid' }, groupField, descField));
      return;
    }
    const maskField = field('Маска имени активов', 'guidedMask', { type: 'search', maxlength: 128,
      value: guidedState.mask, placeholder: 'WS-*' });
    const maskForm = form([maskField], 'Найти активы', async values => {
      guidedState.mask = values.get('guidedMask').trim();
      await loadMaskCandidates(guidedState.mask);
    }, { compact: true });
    modeHost.append(maskForm);
  }

  async function afterQueued(targets) {
    const preview = targets.slice(0, 3).join(', ') + (targets.length > 3 ? ` и ещё ${targets.length - 3}` : '');
    guidedFeedback.replaceChildren(h('div', { class: 'notice success', role: 'status' },
      h('p', {}, `Задание поставлено в очередь: ${number(targets.length)} целей (${preview}). Статус появится в таблице «Задания установки и удаления» ниже.`),
      button('К заданиям ниже', { tone: 'quiet', symbol: 'arrow', onclick: () => jobsPanel.scrollIntoView({ behavior: 'smooth', block: 'start' }) })));
    if (guidedState.sourceMode === 'list') {
      if (listTextarea) listTextarea.value = '';
      guidedState.listText = '';
    } else {
      checkedHosts.clear();
      renderCandidates();
    }
    await reload();
    schedulePrecheck(0);
    updatePrimaryButton();
  }

  async function submitGuided() {
    if (submitting) return;
    guidedFeedback.replaceChildren();
    const { targets, invalid } = readTargets();
    if (invalid.length) {
      guidedFeedback.replaceChildren(errorMessage(new Error(`Некорректное имя компьютера: «${invalid[0].slice(0, 60)}». Укажите имя или IPv4-адрес латиницей, цифрами, точками и дефисами.`)));
      return;
    }
    if (!targets.length) {
      guidedFeedback.replaceChildren(errorMessage(new Error('Не выбраны цели для задания.')));
      return;
    }
    if (targets.length > 50) {
      guidedFeedback.replaceChildren(errorMessage(new Error('В одном задании можно указать не более 50 компьютеров.')));
      return;
    }
    const active = activeOperation();
    if (active) {
      guidedFeedback.replaceChildren(errorMessage(new Error('На сервере уже выполняется задание — дождитесь завершения.')));
      return;
    }
    if (precheckStale || precheckLoading) {
      guidedFeedback.replaceChildren(errorMessage(new Error('Дождитесь завершения проверки готовности сервера.')));
      return;
    }
    if (!precheck || precheck.ok !== true) {
      guidedFeedback.replaceChildren(errorMessage(new Error('Проверка готовности сервера не пройдена. Исправьте ошибки в списке выше.')));
      return;
    }
    const preview = targets.slice(0, 3).join(', ') + (targets.length > 3 ? ` и ещё ${targets.length - 3}` : '');
    if (guidedState.actionKind === 'install') {
      if (!latest) {
        guidedFeedback.replaceChildren(errorMessage(new Error('На сервере нет подготовленного пакета Windows. Сформируйте его в разделе «Пакеты Windows».')));
        return;
      }
      const minutes = Number(minutesInput.value);
      if (!Number.isInteger(minutes) || minutes < 15 || minutes > 120) {
        guidedFeedback.replaceChildren(errorMessage(new Error('Срок кодов регистрации должен быть от 15 до 120 минут.')));
        return;
      }
      if (guidedState.format === 'msi' && !latest.msiName) {
        guidedFeedback.replaceChildren(errorMessage(new Error('В каталоге нет MSI-пакета для установки.')));
        return;
      }
      const releaseId = guidedState.format === 'msi' ? (latest.msiName || latest.name) : latest.name;
      const group = regGroupSelect.value;
      if (!await confirmAction('Поставить задание удалённой установки?',
        `Целей: ${number(targets.length)} (${preview}). Пакет: ${releaseId}. Группа регистрации: ${group ? `«${group}»` : 'общая политика (без группы)'}. Способ: SMB с сохранённой учётной записью.`,
        'Установить агент', 'primary')) return;
      submitting = true;
      updatePrimaryButton();
      guidedFeedback.replaceChildren(h('p', { class: 'subtle', role: 'status' }, 'Отправляем задание установки…'));
      try {
        await api('/operations', { method: 'POST', body: { operation: 'install_windows', releaseId, targets,
          useSavedAccount: true, group: group || undefined, tokenMinutes: minutes } });
        await afterQueued(targets);
      } catch (error) {
        guidedFeedback.replaceChildren(errorMessage(error));
        await reload();
        schedulePrecheck(0);
      } finally {
        submitting = false;
        updatePrimaryButton();
      }
      return;
    }
    if (!await confirmAction('Удалить агент на выбранных компьютерах?',
      `Компьютеры (${number(targets.length)}): ${targets.join(', ')}. Удаляются файлы агента, служба, задачи обновления и автозапуск. Файл client.json и общая регистрация сохраняются; запись устройства в консоли остаётся со статусом «Вне сети».`,
      'Удалить агент')) return;
    submitting = true;
    updatePrimaryButton();
    guidedFeedback.replaceChildren(h('p', { class: 'subtle', role: 'status' }, 'Отправляем задание удаления агента…'));
    try {
      await api('/operations', { method: 'POST', body: { operation: 'uninstall_windows', targets, useSavedAccount: true } });
      await afterQueued(targets);
    } catch (error) {
      guidedFeedback.replaceChildren(errorMessage(error));
      await reload();
      schedulePrecheck(0);
    } finally {
      submitting = false;
      updatePrimaryButton();
    }
  }

  main.replaceChildren(
    title('Установка и удаление агента', 'Основной сценарий — задания сервера по группе или маске (панель ниже). Локальная установка утилитой и прежние формы расположены под учётной записью.',
      link('Пакеты Windows', '#releases', { tone: 'quiet', symbol: 'releases' }),
      link('Устройства', '#devices', { tone: 'quiet', symbol: 'devices' })),
    guidedPanel,
    accountPanel,
    installAgentPanel(latest, feedback),
    feedback,
    uninstallPanel,
    legacySteps,
    jobsPanel);
  draw();

  function targetResults(item) {
    const targets = [];
    let total = null;
    let installed = null;
    for (const entry of list(item.log)) {
      const message = String(entry?.message || '');
      const target = /^TARGET (.+?):\s*(.+)$/.exec(message);
      if (target) targets.push({ host: target[1], message: target[2],
        ok: target[2].startsWith('агент установлен') || target[2].startsWith('агент удалён') });
      const summary = /^Компьютеров обработано: (\d+), (?:установлено|удалено): (\d+)/.exec(message);
      if (summary) { total = Number(summary[1]); installed = Number(summary[2]); }
    }
    if (total === null && targets.length) { total = targets.length; installed = targets.filter(item => item.ok).length; }
    return { targets, total, installed, removed: item.operation === 'uninstall_windows' };
  }

  function draw() {
    const openJobIds = new Set([...history.querySelectorAll('details[data-job-id][open]')].map(el => el.dataset.jobId));
    const focused = history.contains(document.activeElement) ? document.activeElement : null;
    const focusJobId = focused?.closest('[data-job-id]')?.dataset?.jobId || '';
    const focusKind = focused?.tagName === 'SUMMARY' ? 'summary' : focused?.tagName === 'BUTTON' ? 'button' : '';
    const jobs = list(snapshot.items).filter(item => item.operation === 'install_windows' || item.operation === 'uninstall_windows')
      .sort((a, b) => new Date(b.createdAt) - new Date(a.createdAt)).slice(0, 20);
    const rows = jobs.map(item => {
      const log = list(item.log);
      const result = targetResults(item);
      const failedTargets = result.targets.filter(entry => !entry.ok).map(entry => entry.host);
      const version = item.operation === 'uninstall_windows'
        ? 'Удаление агента'
        : /v(\d+\.\d+\.\d+)/.exec(String(item.releaseId || ''))?.[1] || val(item.releaseId);
      const progress = result.total
        ? h('div', { class: 'remote-progress' },
            h('progress', { max: result.total, value: result.installed || 0, 'aria-label': result.removed ? 'Прогресс удаления' : 'Прогресс установки' }),
            h('small', {}, `${result.removed ? 'Удалено' : 'Установлено'} ${number(result.installed || 0)} из ${number(result.total)}`))
        : h('small', {}, 'Ожидает результатов по компьютерам');
      const targetList = result.targets.length
        ? h('ul', { class: 'remote-target-results' }, result.targets.map(entry => h('li', {},
            h('strong', {}, entry.host), h('span', { class: entry.ok ? 'remote-target-ok' : 'remote-target-fail' }, entry.message))))
        : null;
      const logEntries = log.map(entry => h('li', {}, h('time', { datetime: entry.at, class: 'tabular' }, date(entry.at)),
        ' · ', h('strong', {}, stages[entry.stage] || states[entry.stage]?.[0] || val(entry.stage)), h('p', {}, val(entry.message))));
      const journal = disclosure('Журнал задания', [targetList, logEntries.length ? h('ol', { class: 'operation-log' }, logEntries)
        : h('p', { class: 'subtle' }, 'Подробные записи появятся после выполнения.')]);
      journal.dataset.jobId = item.id;
      journal.open = openJobIds.has(item.id);
      const actions = h('div', { class: 'cell-stack', 'data-job-id': item.id },
        failedTargets.length > 0 && ['failed', 'succeeded'].includes(item.status)
          ? button('Повторить для неуспешных', { tone: 'quiet', symbol: 'refresh',
              onclick: event => {
                if (item.operation === 'uninstall_windows') void queueUninstall(failedTargets, event.currentTarget, jobsFeedback);
                else void queueInstall(failedTargets, event.currentTarget, jobsFeedback);
              } })
          : null,
        journal);
      return [h('div', { class: 'cell-stack' }, h('span', {}, date(item.createdAt)), mono(item.id.slice(0, 8))),
        val(item.actor || '—'),
        h('div', { class: 'cell-stack' }, h('strong', {}, version),
          h('small', {}, item.operation === 'uninstall_windows' ? 'Задание сервера' : String(item.releaseId || '').endsWith('.msi') ? 'MSI' : 'EXE')),
        h('div', { class: 'cell-stack' }, progress, result.targets.length
          ? h('small', {}, `Неуспешных: ${number(failedTargets.length)}`) : null),
        h('div', { class: 'cell-stack' }, pill(...(states[item.status] || [val(item.status), 'neutral'])),
          item.stage && h('small', {}, stages[item.stage] || val(item.stage)),
          item.error && h('small', { class: 'remote-target-fail' }, item.error)),
        actions];
    });
    fill(history, table('Задания установки и удаления',
      ['Создано', 'Инициатор', 'Пакет', 'Компьютеры и прогресс', 'Статус', 'Управление'],
      rows, 'Заданий ещё нет. Сохраните учётную запись, укажите компьютеры выше и нажмите «Установить» или «Удалить агент».', { sortable: false }));
    if (focusJobId && focusKind) {
      const scope = history.querySelector(`[data-job-id="${CSS.escape(focusJobId)}"]`);
      (focusKind === 'summary' ? scope?.querySelector('summary') : scope?.querySelector('button'))?.focus();
    }
  }
  async function reload() {
    if (loading) { reloadQueued = true; return; }
    loading = true;
    try {
      const next = await api('/operations');
      if (!main.isConnected) return;
      const changed = JSON.stringify(next.items) !== JSON.stringify(snapshot.items);
      snapshot = next;
      guidedSync?.();
      if (changed) draw();
      jobsFeedback.replaceChildren();
    } catch (error) {
      if (main.isConnected) jobsFeedback.replaceChildren(errorMessage(error));
    } finally {
      loading = false;
      if (reloadQueued) {
        reloadQueued = false;
        if (main.isConnected) void reload();
      }
    }
  }
  function tick() {
    if (!main.isConnected) return;
    if (!document.hidden && list(snapshot.items).some(item => (item.operation === 'install_windows' || item.operation === 'uninstall_windows') &&
      ['scheduled', 'queued', 'running'].includes(item.status))) void reload();
    if (main.isConnected) setTimeout(tick, 5000);
  }
  if (main.isConnected) setTimeout(tick, 5000);
}
