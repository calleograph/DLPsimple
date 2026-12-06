import { api, button, confirmAction, copy, date, disclosure, errorMessage, field, form, h, icon,
  id, link, list, listDetails, metadata, mfaKey, mono, panel, pill, roleNames, safeDownload, table, title, val } from './ui.js';
import { calendarView, dayBounds, monthStart, timelineView } from './chronology.js';

export const commonCategories = {
  session: 'Сессии Windows', application: 'Приложения', process: 'Процессы', powershell: 'PowerShell',
  administration: 'Администрирование', diagnostic: 'Диагностика', browser: 'Браузер', directory: 'Каталог',
  corporate: 'Корпоративный источник', security: 'Безопасность', 'test-screenshot': 'Тестовый снимок',
};

export const categoryName = (value) => commonCategories[value] || val(value);
const number = (value) => typeof value === 'number' ? value.toLocaleString('ru-RU') : val(value);
const bytes = (value) => Number.isFinite(value) ? `${(value / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ` : '—';
const errorColumn = (value) => value ? h('span', { class: 'problem-text' }, typeof value === 'string' ? value : JSON.stringify(value)) : '—';
const groupLabel = (group) => group || 'Общая политика';

export function deviceGroupForm(item, refresh) {
  return form([field('Группа', 'group', { value: item.group || '', maxlength: 80,
    hint: 'Оставьте пустым для общей политики.' })], 'Изменить группу', async (values) => {
    await api(`/devices/${id(item.id)}/group`, { method: 'PATCH', body: { group: values.get('group').trim() } });
    await refresh();
  });
}

function eventDescription(event) {
  const copied = h('small', { role: 'status' });
  return disclosure('Подробнее', [listDetails([
    ['Событие', mono(event.id)], ['Устройство', event.hostname || mono(event.deviceId)],
    ['Произошло', date(event.occurredAt)], ['Получено сервером', date(event.receivedAt)],
    ['Пользователь', event.account], ['Сессия', event.session], ['Источник', event.source], ['Результат', event.result],
  ]), event.id && h('div', { class: 'actions' }, button('Скопировать идентификатор', { onclick: () => copy(event.id, copied) }), copied),
  event.context && h('section', { class: 'context' }, h('h3', {}, 'Контекст'), metadata(event.context))]);
}

export function eventsTable(items) {
  return table('События', ['Время', 'Действие', 'Устройство', 'Учётная запись', 'Источник', 'Контекст'], items.map((item) => [
    h('time', { datetime: item.occurredAt, class: 'tabular' }, date(item.occurredAt)),
    h('div', { class: 'cell-stack' }, h('strong', {}, val(item.action)), h('small', {}, categoryName(item.category))),
    val(item.hostname || item.deviceId), val(item.account), val(item.source), eventDescription(item),
  ]), 'События ещё не поступили или отсутствуют в выбранном диапазоне.');
}

export async function overview(main, { canInvestigate, canManage, refresh }) {
  const [data, recent] = await Promise.all([api('/overview'), canInvestigate ? api('/events?limit=7').then(list) : []]);
  const statistics = [
    ['Устройства и источники', data.devices, 'devices', 'Активные регистрации'],
    ['На связи', data.online, 'diagnostics', 'По последнему сигналу'],
    ['События', data.events, 'events', 'Принято за 24 часа'],
    ['Расследования', data.cases, 'cases', 'Дела с вашим участием'],
  ].filter(([, amount]) => amount !== null && amount !== undefined);
  const metrics = h('dl', { class: statistics.length === 2 ? 'metrics metrics-two' : 'metrics' }, statistics.map(([label, amount, symbol, note]) =>
    h('div', { class: 'metric' }, h('dt', {}, icon(symbol, 18), label), h('dd', {}, number(amount)), h('small', {}, note))));
  const links = canManage ? [
    ['Устройства', '#devices', 'Состояние и регистрация клиентов', 'devices'],
    ['Пакеты Windows', '#releases', 'Версии и контрольные суммы', 'releases'],
    ['Диагностика', '#diagnostics', 'Состояние сервера и хранилища', 'diagnostics'],
  ] : [
    ['Хронология', '#events', 'Просмотр и поиск событий', 'events'],
    ['Расследования', '#cases', 'События, материалы и отчёты по делам', 'cases'],
  ];
  const shortcuts = h('div', { class: 'quick-links' }, links.map(([name, href, detail, symbol]) =>
    h('a', { href }, h('span', { class: 'quick-icon' }, icon(symbol, 18)), h('span', {}, h('strong', {}, name), h('small', {}, detail)), icon('arrow', 16))));
  const recentStream = recent.length ? h('ul', { class: 'recent-events' }, recent.map((item) => h('li', {},
    h('time', { datetime: item.occurredAt }, date(item.occurredAt)), h('div', {},
      h('strong', {}, val(item.action)), h('small', {}, [categoryName(item.category), item.hostname, item.account].filter(Boolean).join(' · '))),
    eventDescription(item)))) : h('p', { class: 'empty' }, 'Ожидаются первые события от зарегистрированных источников.');
  const details = listDetails([['Версия', mono(data.version)], ['Коммит', mono(data.commit)]]);
  main.replaceChildren(title('Обзор системы', 'Состояние рабочих станций, событий и расследований.',
    button('Обновить', { symbol: 'refresh', onclick: refresh })), metrics,
  h('div', { class: 'dashboard-grid' },
    canInvestigate ? panel('Последние события', recentStream, link('Открыть хронологию', '#events', { tone: 'quiet', symbol: 'arrow' }))
      : panel('Версия сервера', h('div', { class: 'panel-body' }, details)),
    h('div', { class: 'stack' }, panel('Быстрый доступ', shortcuts), canInvestigate && panel('Версия сервера', h('div', { class: 'panel-body' }, details)))));
}

export async function devices(main, { canManage, refresh }) {
  const items = list(await api('/devices'));
  const tokenForm = form([field('Срок действия, минут', 'minutes', { type: 'number', required: true, min: 1, max: 120, value: 30 }),
    field('Группа нового устройства', 'group', { maxlength: 80, hint: 'Оставьте пустым для общей политики.' })],
    'Выпустить ключ', async (data, message) => {
      const token = await api('/enrollment-tokens', { method: 'POST', body: { minutes: Number(data.get('minutes')), group: data.get('group').trim() } });
      const feedback = h('small', { role: 'status' });
      message.replaceChildren(h('div', { class: 'notice success' }, h('p', {}, `Действует до ${date(token.expiresAt)}.`),
        h('p', { class: 'mfa-value' }, mono(token.token)), button('Скопировать ключ', { onclick: () => copy(token.token, feedback) }), feedback));
    });
  const feedback = h('div', { role: 'status' });
  const deviceState = (item) => {
    if (item.revoked) return pill('Отозвано', 'bad');
    if (!item.lastSeen) return pill('Ожидает связи');
    if (Date.now() - new Date(item.lastSeen).valueOf() < 180000) return pill('На связи', 'good');
    return pill('Вне сети', 'warn');
  };
  const rows = items.map((item) => {
    const revoke = canManage && !item.revoked && button('Отозвать', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Отозвать устройство?', `${item.hostname || item.id} потеряет доступ к серверу.`, 'Отозвать устройство')) return;
      try { await api(`/devices/${id(item.id)}/revoke`, { method: 'POST' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } });
    return [h('div', { class: 'cell-stack' }, h('strong', {}, val(item.hostname)), h('small', {}, val(item.os))), deviceState(item),
      mono(item.version), date(item.lastSeen), listDetails([['Группа', groupLabel(item.group)], ['Политика', item.policyVersion], ['В очереди', item.queueDepth]]),
      disclosure('Сведения', [listDetails([['Идентификатор', mono(item.id)], ['Зарегистрировано', date(item.registeredAt)],
        ['Источник', typeof item.sourceStatus === 'object' ? metadata(item.sourceStatus) : item.sourceStatus],
        ['Ошибка', errorColumn(item.error)]]), canManage && !item.revoked && deviceGroupForm(item, refresh), revoke])];
  });
  main.replaceChildren(title('Устройства', 'Регистрация рабочих станций, статус подключения и состояние очередей.',
    button('Обновить', { symbol: 'refresh', onclick: refresh })),
    feedback, canManage && disclosure('Регистрация устройства', [
      h('p', {}, 'Выпустите временный ключ и передайте его администратору рабочей станции через защищённый канал.'), tokenForm]),
    panel('Зарегистрированные устройства', table('Рабочие станции', ['Устройство', 'Статус', 'Версия', 'Последнее подключение', 'Политика и очередь', 'Управление'], rows,
      'Устройства ещё не зарегистрированы. Для подключения установите пакет Windows и выпустите ключ регистрации.'), h('span', { class: 'count' }, number(items.length))));
}

export async function events(main, { key, canManage }) {
  const params = new URLSearchParams(location.hash.split('?')[1] || '');
  const head = title('Хронология', 'События рабочих станций и подключённых источников аудита.');
  const limit = 200;
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
  const result = h('div', { class: 'event-results' });
  const count = h('span', { class: 'count', role: 'status' });
  const rendered = h('div', {}, h('p', { class: 'loading', role: 'status' }, 'Загрузка событий…'));
  let state;
  let selected;
  let mode = 'table';
  let generation = 0;
  const modes = h('fieldset', { class: 'chronology-modes', onchange: (event) => { mode = event.target.value; render(); } },
    h('legend', { class: 'sr-only' }, 'Представление хронологии'),
    Object.entries({ table: 'Таблица', timeline: 'Временная шкала', calendar: 'Календарь' }).map(([value, name]) =>
      h('label', {}, h('input', { type: 'radio', name: 'chronology-view', value, checked: value === mode }), h('span', {}, name))));
  const devicesResult = canManage ? await Promise.all([api('/devices'), api('/sources')]) : [];
  const deviceItems = devicesResult.flatMap(list);
  const requestedDevice = params.get('deviceId');
  const deviceChoices = { '': 'Все устройства', ...Object.fromEntries(deviceItems.map((device) => [device.id, device.hostname || device.id])) };
  if (requestedDevice && !deviceChoices[requestedDevice]) deviceChoices[requestedDevice] = requestedDevice;
  const controls = form([h('div', { class: 'filter-grid' },
    field('Поиск по событиям', 'q', { type: 'search', placeholder: 'Текст события', value: params.get('q'), maxlength: 120 }),
    field('Категория', 'category', { choices: { '': 'Все категории', ...commonCategories }, value: (key || '').split('?')[0] || params.get('category') }),
    canManage ? field('Устройство или источник', 'deviceId', { choices: deviceChoices, value: requestedDevice })
      : field('Идентификатор устройства', 'deviceId', { value: params.get('deviceId'), maxlength: 36, placeholder: 'Все устройства' }),
    field('Учётная запись', 'account', { value: params.get('account'), maxlength: 160, placeholder: 'Точное имя' }),
    field('С', 'from', { type: 'datetime-local', hint: `Время браузера (${zone}).` }), field('По', 'to', { type: 'datetime-local' }))],
  'Применить фильтры', async (data) => {
    await loadEvents(Object.fromEntries(data));
  }, { compact: true });
  const reset = button('Сбросить', { tone: 'quiet', onclick: async () => {
    controls.reset();
    for (const control of controls.elements) {
      if (['q', 'category', 'deviceId', 'account', 'from', 'to'].includes(control.name)) control.value = '';
    }
    try { await loadEvents(); } catch (error) { rendered.replaceChildren(errorMessage(error)); }
  } });
  controls.querySelector('.form-actions').append(reset);
  const activity = h('div', { class: 'activity-table' });
  const activityPanel = disclosure('Активность по дням', activity);
  activityPanel.addEventListener('toggle', async () => {
    if (activityPanel.open && !activity.hasChildNodes()) await loadActivity(state);
  });
  result.replaceChildren(panel('События', [h('div', { class: 'chronology-toolbar' }, modes), rendered], count));
  main.replaceChildren(head, h('section', { class: 'surface filters', 'aria-label': 'Фильтры событий' }, controls), result, activityPanel);

  function fetchEvents(values, from, to) {
    const query = new URLSearchParams({ from, to, limit });
    for (const key of ['category', 'deviceId', 'account', 'q']) if (values[key]) query.set(key, values[key]);
    return api(`/events?${query}`).then(list);
  }

  function render() {
    if (!state) return;
    const items = selected?.items ?? state.items;
    const selection = selected && h('section', { class: 'chronology-day' }, h('h3', { tabindex: '-1' }, `Выбран день ${selected.day} (UTC)`),
      button('Снять фильтр дня', { tone: 'quiet', onclick: () => { ++generation; selected = null; render(); modes.querySelector('input:checked').focus(); } }));
    count.textContent = selected && !selected.items ? 'Выбран день UTC'
      : `Получено ${number(items.length)}${items.length === limit ? ` · предел ${limit}` : ''}`;
    const note = h('p', { class: 'chronology-note' }, `Время событий отображается по часам браузера (${zone}).`,
      items.length === limit && ` Достигнут предел выборки. Чтобы увидеть более ранние записи, сузьте период или выберите день.`);
    const display = mode === 'calendar' && !selected ? null : selected?.error ? errorMessage(selected.error)
      : selected && !selected.items ? h('p', { class: 'loading', role: 'status' }, 'Загрузка событий выбранного дня…')
      : mode === 'timeline' ? timelineView(items, categoryName, eventDescription) : eventsTable(items);
    if (mode === 'calendar') {
      const calendar = calendarView({ month: state.month, range: state.range, events: state.items, limited: state.items.length === limit,
        activeDay: selected?.day, chooseDay, changeMonth: (month) => {
          state.month = month;
          render();
          rendered.querySelector('.calendar-month').focus();
        } });
      const details = selected ? [selection, note, display] : [h('p', { class: 'chronology-note' }, 'Выберите день для просмотра событий.')];
      rendered.replaceChildren(calendar, ...details);
    } else rendered.replaceChildren(...(selected ? [selection] : []), note, display);
  }

  async function chooseDay(day) {
    const request = ++generation;
    const { start, end } = dayBounds(day, state.range);
    selected = { day };
    render();
    rendered.querySelector('.chronology-day h3').focus();
    try {
      const items = await fetchEvents(state.values, start, end);
      if (request === generation) selected = { day, items };
    } catch (error) {
      if (request === generation) selected = { day, error };
    }
    if (request !== generation) return;
    const keepFocus = rendered.contains(document.activeElement);
    render();
    if (keepFocus) rendered.querySelector('.chronology-day h3').focus();
  }

  async function loadEvents(values = {}) {
    const end = values.to ? new Date(values.to) : new Date();
    const start = values.from ? new Date(values.from) : new Date(end.valueOf() - 7 * 86_400_000);
    if (!Number.isFinite(start.valueOf()) || !Number.isFinite(end.valueOf()) || start > end)
      throw new Error('Введите корректный период: начало должно предшествовать окончанию.');
    const request = ++generation;
    rendered.setAttribute('aria-busy', 'true');
    try {
      const items = await fetchEvents(values, start.toISOString(), end.toISOString());
      if (request !== generation) return;
      state = { items, values, range: { start, end }, month: monthStart(end) };
      selected = null;
      render();
      activity.replaceChildren();
      if (activityPanel.open) await loadActivity(state);
    } finally { rendered.removeAttribute('aria-busy'); }
  }
  async function loadActivity(snapshot) {
    if (!snapshot) return;
    const { range, values } = snapshot;
    const query = new URLSearchParams({ from: range.start.toISOString(), to: range.end.toISOString() });
    for (const key of ['account', 'deviceId']) if (values[key]) query.set(key, values[key]);
    try {
      const items = list(await api(`/events/activity?${query}`));
      if (snapshot !== state) return;
      activity.replaceChildren(h('p', {}, 'Агрегация использует исходный период, устройство и учётную запись. Дни указаны по UTC.'),
        table('Активность по дням', ['День (UTC)', 'Категория', 'События'], items.map((record) =>
          [val(record.day), categoryName(record.category), number(record.count)]), 'За выбранный период данных нет.'));
    } catch (error) { if (snapshot === state) activity.replaceChildren(errorMessage(error)); }
  }
  const initial = Object.fromEntries(new FormData(controls));
  await loadEvents(initial);
}

export async function policies(main, { refresh }) {
  const items = list(await api('/policies')).sort((a, b) => Number(b.version) - Number(a.version));
  const versions = new Map();
  for (const item of items) if (!versions.has(item.group || '')) versions.set(item.group || '', item);
  const scope = new URLSearchParams(location.hash.split('?')[1] || '').get('group') || '';
  const current = versions.get(scope) || versions.get('') || {};
  const groups = [...new Set(['', ...versions.keys(), scope])];
  const scopeControl = field('Загруженная политика', 'scope', { choices: Object.fromEntries(groups.map((group) => [group, groupLabel(group)])), value: scope });
  const navigate = (group) => group ? `#policies?group=${id(group)}` : '#policies';
  scopeControl.addEventListener('change', (event) => { location.hash = navigate(event.target.value); });
  const feedback = h('div', { role: 'status' });
  const categoriesControl = h('fieldset', { class: 'checkbox-set' }, h('legend', {}, 'Категории'),
    Object.entries(commonCategories).map(([key, text]) => h('label', { class: 'checkbox' },
      h('input', { type: 'checkbox', name: 'category', value: key, checked: list(current.categories).includes(key) }), text)));
  const contentControl = h('fieldset', { class: 'checkbox-set' }, h('legend', {}, 'Поля корпоративного источника'),
    Object.entries({ messageText: 'Текст сообщения', searchQuery: 'Поисковый запрос', commandText: 'Текст команды' }).map(([key, text]) =>
      h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'content', value: key, checked: list(current.contentFields).includes(key) }), text)));
  const edit = form([field('Группа назначения', 'group', { value: scope, maxlength: 80,
    hint: 'Пустое поле обновит общую политику. Группа без собственной версии наследует общую.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'enabled', checked: current.enabled }), 'Сбор разрешён'),
    categoriesControl,
    field('Разрешённые приложения', 'applications', { type: 'textarea', rows: 3, value: list(current.applications).join('\n'),
      hint: 'Одно имя исполняемого файла на строку.' }),
    field('Контакт администратора', 'contact', { value: current.contact || '' }),
    contentControl,
    field('Описание', 'description', { type: 'textarea', value: current.description || '', required: true, rows: 3, maxlength: 360 })], 'Опубликовать политику', async (data) => {
      const group = data.get('group').trim();
      await api('/policies', { method: 'POST', body: { enabled: data.has('enabled'), categories: data.getAll('category'),
        group, contentFields: data.getAll('content'),
        applications: data.get('applications').split(/\r?\n/).map((value) => value.trim()).filter(Boolean), contact: data.get('contact'), description: data.get('description') } });
      if (group !== scope) location.hash = navigate(group);
      else await refresh();
    });
  const history = items.map((item) => [mono(item.version), groupLabel(item.group), pill(item.enabled ? 'Включён' : 'Выключен', item.enabled ? 'good' : 'neutral'),
    list(item.categories).map(categoryName).join(', ') || '—', val(item.description), item === versions.get(item.group || '') ? 'Текущая версия' : button('Вернуть', { onclick: async () => {
      if (!await confirmAction('Вернуть настройки политики?', `Версия ${item.version} станет основой действующей политики.`, 'Вернуть настройки')) return;
      try { await api(`/policies/${id(item.version)}/rollback`, { method: 'POST' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } })]);
  main.replaceChildren(title('Политики мониторинга', 'Настройте разрешённые категории и состав сбора на рабочих станциях.'), feedback,
    panel('Редактор политики', h('div', { class: 'panel-body limited stack' }, scopeControl, edit), current.version !== undefined && mono(current.version)),
    panel('История изменений', table('Версии политик', ['Версия', 'Группа', 'Сбор', 'Категории', 'Описание', 'Восстановление'], history, 'Политики ещё не опубликованы.')));
}

export async function diagnostics(main, { refresh }) {
  const data = await api('/diagnostics');
  const healthy = ['ok', 'healthy', 'ready'].includes(data.status);
  const normalized = (value) => ({ ok: 'Доступно', healthy: 'Доступно', ready: 'Готово', error: 'Ошибка',
    degraded: 'Ограниченная работа', failed: 'Сбой', warning: 'Требует внимания', unavailable: 'Недоступно' })[value] || val(value);
  const free = data.totalBytes > 0 && data.freeBytes >= 0 ? Math.round((data.freeBytes / data.totalBytes) * 100) : null;
  const details = [
    ['Состояние', pill(normalized(data.status), healthy ? 'good' : 'warn')], ['База данных', normalized(data.database)],
    ['Хранилище', normalized(data.storage)], ['Время сервера', date(data.utc)],
    ['Время работы', Number.isFinite(data.uptimeSeconds) ? `${number(data.uptimeSeconds)} с` : '—'], ['Версия', mono(data.version)], ['Коммит', mono(data.commit)],
  ];
  const storage = [['Свободно', bytes(data.freeBytes)], ['Объём', bytes(data.totalBytes)], ['Память процесса', bytes(data.workingSetBytes)],
    ['Размер базы данных', bytes(data.databaseBytes)], ['Устройства на связи', data.online], ['Всего устройств', data.devices],
    ['Принято событий за час', data.events]];
  const meter = free !== null && h('div', { class: 'capacity' }, h('label', { for: 'disk-capacity' }, `Свободное пространство ${free}%`),
    h('meter', { id: 'disk-capacity', min: 0, max: 100, low: 10, optimum: 100, value: free }, `${free}%`));
  main.replaceChildren(title('Диагностика', 'Доступность компонентов, версия сервера и использование ресурсов.',
    h('div', { class: 'actions' }, link('Скачать отчёт', apiPath('/diagnostics?download=true'),
      { symbol: 'releases', download: true }), button('Обновить', { symbol: 'refresh', onclick: refresh }))), h('div', { class: 'equal-grid' },
    panel('Компоненты', h('div', { class: 'panel-body' }, listDetails(details))),
    panel('Ресурсы', h('div', { class: 'panel-body' }, meter, listDetails(storage)))));
}

export async function audits(main, { refresh }) {
  const items = list(await api('/audit'));
  const names = {
    setup: 'Первичная настройка', login: 'Вход', logout: 'Выход', create_user: 'Создание учётной записи',
    disable_user: 'Отключение учётной записи', create_case: 'Создание расследования', view_case: 'Просмотр расследования',
    update_case: 'Изменение расследования', export_case: 'Экспорт расследования', add_case_member: 'Выдача доступа к делу',
    remove_case_member: 'Отзыв доступа к делу', create_case_comment: 'Запись по делу', link_event: 'Привязка события',
    upload_material: 'Загрузка материала', view_material: 'Просмотр материала', download_client: 'Загрузка пакета клиента',
    create_audit_source: 'Создание источника аудита', revoke_device: 'Отзыв устройства или источника', enroll: 'Регистрация устройства',
    issue_enrollment: 'Выпуск ключа регистрации', assign_device_group: 'Изменение группы устройства',
    create_content_rule: 'Создание правила', disable_content_rule: 'Отключение правила',
    view_timeline: 'Просмотр хронологии', view_activity: 'Просмотр активности', view_audit: 'Просмотр аудита',
    view_incidents: 'Просмотр инцидентов', update_incident: 'Изменение инцидента', update_settings: 'Изменение настроек',
    write_policy: 'Публикация политики', rollback_policy: 'Возврат политики', retention_delete_events: 'Удаление событий по сроку хранения',
    queue_backup: 'Запуск резервного копирования', queue_update: 'Запуск обновления', queue_rollback: 'Запуск отката',
    create_integration: 'Добавление интеграции', remove_integration: 'Удаление интеграции', test_integration: 'Проверка интеграции',
    export_configuration: 'Экспорт конфигурации', import_configuration: 'Импорт конфигурации',
  };
  main.replaceChildren(title('Аудит действий', 'История операций в административной консоли.', button('Обновить', { symbol: 'refresh', onclick: refresh })),
    panel('Журнал', table('Журнал аудита', ['Время', 'Исполнитель', 'Действие', 'Объект'], items.map((item) => [date(item.occurredAt),
      val(item.actor), h('span', { title: item.action }, names[item.action] || val(item.action)), h('span', { class: 'break-word' }, val(item.target))]), 'Действия ещё не зарегистрированы.')));
}

export async function users(main, { refresh }) {
  const items = list(await api('/users'));
  const feedback = h('div', { role: 'status' });
  const create = form([
    field('Имя пользователя', 'username', { required: true, autocomplete: 'off', maxlength: 120 }),
    field('Начальный пароль', 'password', { type: 'password', required: true, autocomplete: 'new-password' }),
    field('Роль', 'role', { choices: { analyst: roleNames.analyst, admin: roleNames.admin }, value: 'analyst' }),
  ], 'Создать учётную запись', async (data) => {
    const result = await api('/users', { method: 'POST', body: Object.fromEntries(data) });
    create.replaceWith(mfaKey(result, refresh));
    main.querySelector('.mfa-key button').focus();
  });
  const disable = (item) => item.active && item.role !== 'owner' && button('Отключить', { tone: 'danger-text', onclick: async () => {
    if (!await confirmAction('Отключить учётную запись?', `${item.username} потеряет доступ к консоли.`, 'Отключить доступ')) return;
    try { await api(`/users/${id(item.id)}/disable`, { method: 'POST' }); await refresh(); }
    catch (error) { feedback.replaceChildren(errorMessage(error)); }
  } });
  main.replaceChildren(title('Учётные записи', 'Локальные пользователи консоли и их полномочия.'),
    feedback, disclosure('Новая учётная запись', create), panel('Пользователи консоли', table('Учётные записи', ['Имя пользователя', 'Роль', 'Доступ', 'Управление'], items.map((item) => [
      h('strong', {}, item.username), roleNames[item.role] || val(item.role), pill(item.active ? 'Активна' : 'Отключена', item.active ? 'good' : 'warn'), disable(item),
    ]), 'На сервере нет учётных записей.')));
}

export async function settings(main, { session, refresh }) {
  const data = await api('/settings');
  const general = form([
    field('Организация', 'organization', { required: true, value: data.organization || '', maxlength: 120 }),
    field('Часовой пояс сервера', 'timezone', { required: true, value: data.timezone || '', placeholder: 'Europe/Moscow', maxlength: 100 }),
    field('Срок хранения, дней', 'retentionDays', { type: 'number', required: true, min: 1, max: 3650, value: data.retentionDays }),
    field('Основной адрес сервера', 'publicOrigin', { type: 'url', value: data.publicOrigin || '', placeholder: 'https://dlp.example.org' }),
  ], 'Сохранить настройки', async (values, message) => {
    const body = Object.fromEntries(values);
    body.retentionDays = Number(body.retentionDays);
    await api('/settings', { method: 'PATCH', body });
    message.replaceChildren(h('p', { class: 'notice success' }, 'Настройки сохранены.'));
  });
  main.replaceChildren(title('Настройки системы', 'Идентификация организации, адрес сервера и сроки хранения.'),
    panel('Общие настройки', h('div', { class: 'panel-body limited' }, general)),
    session.role === 'owner' && configuration(general, refresh));
}

function configuration(general, refresh) {
  const phrase = (hint) => field('Парольная фраза', 'passphrase', { type: 'password', required: true,
    minlength: 16, maxlength: 256, autocomplete: 'new-password', hint });
  const exportForm = form([phrase('От 16 символов. Сохраните фразу отдельно от архива.')], 'Скачать архив', async (values, message) => {
    const blob = await api('/configuration/export', { method: 'POST', body: { passphrase: values.get('passphrase') }, binary: true });
    const href = URL.createObjectURL(blob);
    const file = h('a', { href, download: 'dlpsimple-configuration.dlpcfg', hidden: true });
    document.body.append(file);
    file.click();
    file.remove();
    setTimeout(() => URL.revokeObjectURL(href), 30_000);
    exportForm.reset();
    message.replaceChildren(h('p', { class: 'notice success' }, 'Архив подготовлен для скачивания.'));
  });
  const importForm = form([field('Файл конфигурации', 'file', { type: 'file', accept: '.dlpcfg', required: true,
    hint: 'Зашифрованный файл .dlpcfg размером до 1 МиБ.' }), phrase()], 'Импортировать архив', async (values, message) => {
    const file = values.get('file');
    if (!file.size || file.size > 1024 * 1024) throw new Error('Выберите файл .dlpcfg размером до 1 МиБ.');
    if (!await confirmAction('Импортировать настройки?',
      'Импорт обновит организацию, часовой пояс, срок хранения и активные политики групп из архива. Адрес сервера, учётные записи и секреты останутся прежними.', 'Применить конфигурацию')) return;
    const content = await new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.addEventListener('load', () => resolve(reader.result.split(',')[1]), { once: true });
      reader.addEventListener('error', () => reject(new Error('Не удалось прочитать файл. Выберите его снова.')), { once: true });
      reader.readAsDataURL(file);
    });
    const result = await api('/configuration/import', { method: 'POST', body: { passphrase: values.get('passphrase'), content } });
    importForm.reset();
    message.replaceChildren(h('div', { class: 'notice success' }, h('p', {}, `Конфигурация применена. Обновлено политик: ${result.policies}.`),
      listDetails([['Организация', result.organization], ['Часовой пояс', result.timezone]])));
    try {
      const current = await api('/settings');
      for (const key of ['organization', 'timezone', 'retentionDays', 'publicOrigin']) general.elements.namedItem(key).value = current[key] ?? '';
    } catch (error) {
      general.querySelector('button').disabled = true;
      message.append(errorMessage(error), button('Обновить настройки', { symbol: 'refresh', onclick: refresh }));
    }
  });
  return panel('Зашифрованная конфигурация', h('div', { class: 'panel-body stack' },
    h('p', { class: 'text-block' }, 'Архив содержит настройки организации и действующие политики. Храните его отдельно от парольной фразы.'),
    disclosure('Экспорт конфигурации', exportForm), disclosure('Импорт конфигурации', importForm)));
}

export async function releases(main, { refresh }) {
  const items = list(await api('/client-releases'));
  main.replaceChildren(title('Пакеты Windows', 'Доступные версии клиента, контрольные суммы и файлы для установки.',
    button('Обновить', { symbol: 'refresh', onclick: refresh })),
    panel('Подготовленные пакеты', table('Пакеты Windows', ['Пакет', 'Версия', 'Совместимый сервер', 'Выпущен', 'Размер', 'SHA-256', 'Скачать'], items.map((item) => {
      const href = safeDownload(item.downloadUrl);
      return [h('div', { class: 'cell-stack' }, h('strong', {}, val(item.name)), item.notes && disclosure('Примечания', metadata(item.notes))),
        mono(item.version), mono(item.compatibleServer), date(item.releasedAt), bytes(item.size), mono(item.sha256), href ? link('Скачать', href, { symbol: 'releases', download: true }) : 'Файл недоступен'];
    }), 'На сервере нет опубликованных установочных пакетов Windows.')));
}

export async function operations(main, { refresh }) {
  const data = await api('/operations');
  const operationNames = { backup: 'Резервная копия', update: 'Обновление', rollback: 'Откат' };
  const states = { queued: ['В очереди', 'neutral'], running: ['Выполняется', 'info'], succeeded: ['Готово', 'good'],
    completed: ['Готово', 'good'], failed: ['Ошибка', 'bad'], cancelled: ['Отменено', 'warn'] };
  const feedback = h('div', { role: 'status' });
  const schedule = async (operation, releaseId) => {
    if (operation !== 'backup' && !await confirmAction(operationNames[operation],
      'Сервер может быть временно недоступен. Продолжить запуск операции?', 'Запустить')) return;
    await api('/operations', { method: 'POST', body: { operation, releaseId: releaseId || undefined } });
    await refresh();
  };
  const available = h('div', { class: 'stack', 'aria-live': 'polite' });
  const catalog = button('Проверить версии на GitHub', { symbol: 'external', onclick: async (event) => {
    const control = event.currentTarget;
    control.disabled = true;
    available.replaceChildren(h('p', { class: 'subtle' }, 'Проверяем каталог выпусков…'));
    try {
      const current = await api('/server-releases');
      const rows = list(current.releases).map((release) => [mono(release.tag),
        release.prerelease ? 'Тестовый' : 'Основной', date(release.publishedAt),
        disclosure('Изменения', h('p', { class: 'text-block' }, release.notes || 'Описание отсутствует.')),
        data.enabled && release.upgrade ? button('Выбрать выпуск', { onclick: async (choose) => {
          choose.currentTarget.disabled = true;
          try { await schedule('update', release.tag); }
          catch (error) { feedback.replaceChildren(errorMessage(error)); }
          finally { choose.currentTarget.disabled = false; }
        } }) : '—']);
      available.replaceChildren(listDetails([['Установлено', mono(current.installed)], ['Проверено', date(current.checkedAt)]]),
        table('Выпуски на GitHub', ['Тег', 'Канал', 'Выпущен', 'Примечания', 'Действие'], rows,
          'Подписанные выпуски в каталоге не найдены.'));
    } catch (error) {
      available.replaceChildren(errorMessage(error));
    } finally {
      control.disabled = false;
    }
  } });
  const controls = data.enabled && panel('Управление сервером', h('div', { class: 'panel-body stack' },
    h('div', { class: 'actions' }, button('Создать резервную копию', { symbol: 'document', onclick: async (event) => {
      const control = event.currentTarget;
      control.disabled = true;
      try { await schedule('backup'); } catch (error) { feedback.replaceChildren(errorMessage(error)); }
      finally { control.disabled = false; }
    } }), button('Откатить версию', { tone: 'danger-text', onclick: async (event) => {
      const control = event.currentTarget;
      control.disabled = true;
      try { await schedule('rollback'); } catch (error) { feedback.replaceChildren(errorMessage(error)); }
      finally { control.disabled = false; }
    } })),
    disclosure('Обновить сервер', form([field('Идентификатор релиза', 'releaseId', { required: true })], 'Поставить обновление в очередь',
      (values) => schedule('update', values.get('releaseId').trim())))));
  const rows = list(data.items).map((item) => [operationNames[item.operation] || val(item.operation),
    pill(...(states[item.status] || [val(item.status), 'neutral'])), date(item.createdAt), date(item.startedAt), date(item.finishedAt),
    disclosure('Сведения', listDetails([['Идентификатор', mono(item.id)], ['Релиз', mono(item.releaseId)], ['Резервная копия', mono(item.backupName)], ['Результат', item.message]]))]);
  main.replaceChildren(title('Обслуживание', 'Резервное копирование, обновление сервера и состояние операций.',
    button('Обновить состояние', { symbol: 'refresh', onclick: refresh })), feedback,
    data.enabled ? controls : h('p', { class: 'notice' }, 'Помощник обслуживания отключён на сервере.'),
    panel('Выпуски сервера', h('div', { class: 'panel-body stack' }, h('div', { class: 'actions' }, catalog), available)),
    panel('Операции', table('Обслуживание', ['Операция', 'Статус', 'В очереди с', 'Начало', 'Окончание', 'Подробнее'], rows,
      'Операции ещё не выполнялись.')));
}
