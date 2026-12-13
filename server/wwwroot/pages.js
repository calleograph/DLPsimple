import { api, apiPath, button, confirmAction, copy, date, disclosure, errorMessage, field, form, h, icon, inputTime,
  id, link, list, listDetails, metadata, mfaKey, mono, panel, pill, roleNames, safeDownload, severityNames, table, title, val } from './ui.js';
import { calendarView, dayBounds, monthStart, timelineView } from './chronology.js';
import { subjectSearch, timelineHref } from './subject-search.js';

export const commonCategories = {
  session: 'Сессии Windows', application: 'Приложения', process: 'Процессы', powershell: 'PowerShell',
  administration: 'Администрирование', diagnostic: 'Диагностика', browser: 'Браузер', directory: 'Каталог',
  corporate: 'Корпоративный источник', security: 'Безопасность', 'test-screenshot': 'Тестовый снимок',
  file: 'Файлы и передача', print: 'Печать Windows', usb: 'USB-накопители',
  keyboard: 'Ввод с клавиатуры', screen: 'Снимки экрана',
};
const policyCategories = { ...commonCategories, screen: 'Периодические снимки экрана',
  'screen-events': 'Снимки при смене окна или вкладки', 'screen-continuous': 'Непрерывная запись экрана',
  'software-inventory': 'Установленные приложения Windows', 'hardware-inventory': 'Оборудование Windows' };
const eventOrigins = { browser: 'Браузер', 'windows-security': 'Журнал Windows Security', powershell: 'PowerShell',
  wef: 'Коллектор WEF', windows: 'Агент Windows', directory: 'Каталог', corporate: 'Корпоративная система',
  exchange: 'Exchange Server',
  keycloak: 'Keycloak',
  'document-gateway': 'Документный шлюз', 'windows-print': 'Журнал печати Windows',
  'windows-keyboard': 'Ввод с клавиатуры Windows', 'windows-screen': 'Снимки экрана Windows',
  'windows-file-audit': 'Доступ к файлам Windows', 'windows-usb-audit': 'USB-накопители Windows',
  'nextcloud-talk': 'Сообщения Nextcloud Talk', 'nextcloud-files-search': 'Поиск Nextcloud Files',
  'postfix-delivery': 'Доставка почты Postfix', 'postfix-milter': 'Проверка вложений Postfix',
  security: 'Система безопасности' };

export const categoryName = (value) => policyCategories[value] || val(value);
const number = (value) => typeof value === 'number' ? value.toLocaleString('ru-RU') : val(value);
const bytes = (value) => Number.isFinite(value) ? `${(value / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ` : '—';
const groupLabel = (group) => group || 'Общая политика';

export function deviceGroupForm(item, refresh) {
  return form([field('Группа', 'group', { value: item.group || '', maxlength: 80,
    hint: 'Оставьте пустым для общей политики.' })], 'Изменить группу', async (values) => {
    await api(`/devices/${id(item.id)}/group`, { method: 'PATCH', body: { group: values.get('group').trim() } });
    await refresh();
  });
}

function eventDetail(event, { caseId, forSubject, canReadScreenshots } = {}) {
  const copied = h('small', { role: 'status' });
  const device = event.subjectDeviceId ? { subjectDeviceId: event.subjectDeviceId } : { deviceId: event.deviceId };
  const materials = caseId && list(event.materials).map(item => {
    const url = apiPath(`/cases/${id(caseId)}/materials/${id(item.id)}`);
    const filename = item.filename || item.name;
    if (item.contentType !== 'image/png') return h('li', {}, h('a', { href: url, download: true }, filename));
    const preview = h('div');
    const image = disclosure(filename, [link('Скачать PNG', url, { download: true, tone: 'quiet', symbol: 'releases' }), preview]);
    image.addEventListener('toggle', () => {
      if (image.open && !preview.hasChildNodes()) preview.append(h('img', { class: 'material-preview', src: url, alt: filename }));
    });
    return h('li', {}, image);
  });
  return [listDetails([
    ['Событие', mono(event.id)], ['Компьютер события', event.eventHostname],
    ['Источник доставки', event.deliveryHostname || event.hostname || mono(event.deviceId)],
    ['Произошло', date(event.occurredAt)], ['Получено сервером', date(event.receivedAt)],
    ['Учётная запись из журнала', event.account], ['Назначенная учётная запись', event.configuredAccount],
    ['Сессия', event.session], ['Разрешённый заголовок', event.context?.windowTitle],
    ['Журнал или приложение', event.source], ['Код действия', event.action], ['Результат', event.resultLabel || event.result],
  ]), event.id && h('div', { class: 'actions' }, button('Скопировать идентификатор', { onclick: () => copy(event.id, copied) }), copied),
  forSubject && h('div', { class: 'actions' },
    event.deviceId && link(event.subjectDeviceId ? 'События компьютера' : 'События источника доставки',
      forSubject(device), { tone: 'quiet', symbol: 'devices' }),
    event.account && link('События учётной записи', forSubject({ account: event.account }), { tone: 'quiet', symbol: 'users' }),
    event.configuredAccount && link('События назначенной учётной записи',
      forSubject({ configuredAccount: event.configuredAccount }), { tone: 'quiet', symbol: 'users' }),
    event.subjectDeviceId && event.account &&
      link('Пользователь на этом ПК', forSubject({ ...device, account: event.account }), { tone: 'quiet' })),
  (materials?.length || event.moreMaterials) && h('section', { class: 'context' }, h('h3', {}, 'Материалы дела'),
    h('ul', { class: 'event-materials' }, materials), event.moreMaterials && h('a', { href: `#cases/${id(caseId)}` }, 'Открыть все материалы дела')),
  canReadScreenshots && caseId && event.context?.screenshotId && h('div', { class: 'actions' },
    link('Открыть снимок экрана', apiPath(`/screenshots/${id(event.context.screenshotId)}?caseId=${id(caseId)}`), { symbol: 'images' })),
  event.context && h('section', { class: 'context' }, h('h3', {}, 'Контекст'), metadata(event.context))];
}

function openEventDetail(event, options) {
  const heading = h('h2', { id: 'event-detail-heading' }, val(event.actionLabel || event.action));
  const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
  const dialog = h('dialog', { class: 'dialog event-detail-dialog', 'aria-labelledby': heading.id },
    h('div', { class: 'dialog-body' }, h('header', {}, heading, close), eventDetail(event, options)));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dialog);
  dialog.showModal();
  close.focus();
}

const eventDescription = (event, options) => disclosure('Подробнее', eventDetail(event, options));

export function eventsTable(items, options) {
  return table('События', ['Время', 'Действие', 'Компьютер и доставка', 'Учётная запись', 'Источник', 'Контекст'], items.map((item) => [
    h('time', { datetime: item.occurredAt, class: 'tabular' }, date(item.occurredAt)),
    h('div', { class: 'cell-stack' }, h('strong', {}, val(item.actionLabel || item.action)),
      h('small', {}, [categoryName(item.category), item.resultLabel || item.result].filter(Boolean).join(' · '))),
    h('div', { class: 'cell-stack' }, val(item.eventHostname),
      item.deliveryHostname && item.deliveryHostname !== item.eventHostname && h('small', {}, item.deliveryHostname)),
    item.configuredAccount ? h('div', { class: 'cell-stack' }, val(item.account),
      h('small', {}, `Назначено: ${item.configuredAccount}`)) : val(item.account),
    eventOrigins[item.origin] || val(item.source),
    button('Подробнее', { tone: 'quiet', onclick: () => openEventDetail(item, options) }),
  ]), 'События ещё не поступили или отсутствуют в выбранном диапазоне.', { stacked: true });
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
    h('div', { class: 'metric' }, h('dt', {}, icon(symbol, 18), label), h('dd', {}, number(amount), h('small', {}, note)))));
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

export async function events(main, { key, session }) {
  const params = new URLSearchParams(location.hash.split('?')[1] || '');
  const caseId = params.get('caseId');
  const subject = { deviceId: params.get('deviceId'), subjectDeviceId: params.get('subjectDeviceId'),
    account: params.get('account'), configuredAccount: params.get('configuredAccount') };
  const hasSubject = Object.values(subject).some(Boolean);
  const filterKeys = ['category', 'origin', 'deviceId', 'subjectDeviceId', 'account', 'configuredAccount', 'q', 'caseId', 'material'];
  const limit = 200;
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
  const count = h('span', { class: 'count', role: 'status' });
  const scope = h('div', { class: 'event-scope', hidden: true });
  const rendered = h('div', {}, h('p', { class: 'loading', role: 'status' }, 'Загрузка событий…'));
  const progress = h('div', { class: 'event-feedback', role: 'status' });
  let state;
  let selected;
  let mode = 'table';
  let generation = 0;
  const modes = h('fieldset', { class: 'chronology-modes', onchange: (event) => { mode = event.target.value; render(); } },
    h('legend', { class: 'sr-only' }, 'Представление хронологии'),
    Object.entries({ table: 'Таблица', timeline: 'Временная шкала', calendar: 'Календарь' }).map(([value, name]) =>
      h('label', {}, h('input', { type: 'radio', name: 'chronology-view', value, checked: value === mode }), h('span', {}, name))));
  const localValue = (name) => {
    const value = params.get(name);
    return value && Number.isFinite(new Date(value).valueOf()) ? inputTime(value) : '';
  };
  const dateFields = ['from', 'to'];
  const editedDates = new Set();
  function formFilters(data) {
    const values = Object.fromEntries(data);
    for (const name of dateFields) {
      // The visible input has minute precision, while case links retain the exact event range.
      if (!editedDates.has(name) && values[name] && values[name] === localValue(name)) values[name] = params.get(name);
    }
    return values;
  }
  const controls = form([h('div', { class: 'filter-grid' },
    field('Текст события', 'q', { type: 'search', placeholder: 'Действие или результат', value: params.get('q'), maxlength: 120 }),
    field('Источник', 'origin', { choices: { '': 'Все источники', ...eventOrigins }, value: params.get('origin') }),
    field('Категория', 'category', { choices: { '': 'Все категории', ...commonCategories }, value: key || params.get('category') }),
    caseId && field('Связанный материал', 'material', { choices: { '': 'Все события', png: 'Изображения PNG', pdf: 'Документы PDF', text: 'Текст TXT' }, value: params.get('material') })),
  h('fieldset', { class: 'event-period' }, h('legend', {}, `Период · ${zone}`), h('div', { class: 'filter-grid' },
    field('Начало', 'from', { type: 'datetime-local', value: localValue('from') }),
    field('Окончание', 'to', { type: 'datetime-local', value: localValue('to') })))],
  'Применить фильтры', async data => loadEvents(formFilters(data), true), { compact: true });
  controls.addEventListener('input', ({ target }) => {
    if (dateFields.includes(target.name) && target.value !== localValue(target.name)) editedDates.add(target.name);
  });
  controls.querySelector('.form-actions').append(button('Сбросить фильтры', { tone: 'quiet', onclick: async () => {
    for (const control of controls.elements) {
      if (['q', 'category', 'origin', 'material'].includes(control.name)) control.value = '';
      if (dateFields.includes(control.name)) control.value = caseId ? localValue(control.name) : '';
    }
    editedDates.clear();
    try { await loadEvents(formFilters(new FormData(controls)), true); }
    catch (error) { progress.replaceChildren(errorMessage(error)); }
  } }));
  const activity = h('div', { class: 'activity-table' });
  const activityPanel = disclosure('Активность по дням', activity);
  activityPanel.addEventListener('toggle', async () => {
    if (activityPanel.open && !activity.hasChildNodes()) await loadActivity(state);
  });
  const subjectPanel = !caseId && h('section', { class: 'surface filters', id: 'timeline-subject-search',
    hidden: hasSubject, 'aria-label': 'Поиск компьютера или пользователя' }, subjectSearch({
    period: () => currentPeriod(), destination: forSubject,
  }));
  const head = caseId ? title('Хронология дела', 'Связанные события и подтверждающие материалы.',
    link('К расследованию', `#cases/${id(caseId)}`, { tone: 'quiet', symbol: 'back' }))
    : title('Хронология', 'События рабочих станций и подключённых источников аудита.');
  const workstation = subject.subjectDeviceId && !caseId && workstationDetails(subject.subjectDeviceId);
  const coverage = !caseId && (subject.subjectDeviceId || subject.deviceId)
    ? sourceCoverage(subject.subjectDeviceId || subject.deviceId) : null;
  const related = !caseId && hasSubject ? subjectEvidence(subject) : null;
  main.replaceChildren(...[head, scope, subjectPanel, coverage?.section, related?.section, workstation,
    h('section', { class: 'surface filters', 'aria-label': 'Фильтры событий' }, controls),
    panel('События', [h('div', { class: 'chronology-toolbar' }, modes), progress, rendered], count),
    activityPanel].filter(Boolean));

  function currentPeriod() {
    if (!state) return {};
    return { from: state.range.start.toISOString(), to: state.range.end.toISOString() };
  }
  function forSubject(value) {
    const { category, origin, q, material } = state?.values || {};
    return timelineHref({ caseId, category, origin, q, material, ...currentPeriod(), ...value });
  }
  function queryFor(values, from, to) {
    const query = new URLSearchParams({ from, to });
    for (const name of filterKeys) if (values[name]) query.set(name, values[name]);
    return query;
  }
  function fetchEvents(values, from, to, before) {
    const query = queryFor(values, from, to);
    query.set('limit', limit);
    if (before) query.set('before', before);
    return api(`/events?${query}`).then(list);
  }
  function showScope(items) {
    scope.hidden = !hasSubject;
    if (scope.hidden) return;
    const observed = items.find(event => subject.subjectDeviceId
      ? event.subjectDeviceId === subject.subjectDeviceId : event.deviceId === subject.deviceId);
    const device = subject.subjectDeviceId ? observed?.eventHostname || subject.subjectDeviceId
      : observed?.deliveryHostname || subject.deviceId;
    const label = [device, subject.account, subject.configuredAccount && `Назначено: ${subject.configuredAccount}`]
      .filter(Boolean).join(' · ');
    const change = subjectPanel && button('Выбрать другой объект', { tone: 'quiet', onclick: () => {
      subjectPanel.hidden = !subjectPanel.hidden;
      change.setAttribute('aria-expanded', String(!subjectPanel.hidden));
      if (!subjectPanel.hidden) subjectPanel.querySelector('input[type="search"]').focus();
    } });
    if (change) {
      change.setAttribute('aria-controls', subjectPanel.id);
      change.setAttribute('aria-expanded', String(!subjectPanel.hidden));
    }
    const filters = { '': 'Вся хронология', application: 'Приложения', process: 'Запуск и завершение процессов',
      session: 'Сеансы Windows', browser: 'Корпоративные ресурсы', administration: 'Администрирование',
      powershell: 'PowerShell', corporate: 'Информационные системы', file: 'Файлы и передача',
      print: 'Печать', usb: 'USB-накопители', security: 'Безопасность' };
    const current = state.values.category || '';
    const shortcuts = h('nav', { class: 'actions subject-shortcuts', 'aria-label': 'Разделы событий объекта' },
      Object.entries(filters).map(([category, name]) =>
        h('a', { class: 'button quiet', 'aria-current': category === current ? 'page' : null,
          href: forSubject({ ...subject, category, origin: '', q: '', material: '' }) }, name)));
    scope.replaceChildren(h('div', {}, h('strong', {}, 'Выбранный объект'), h('p', {}, label)),
      h('div', { class: 'actions' }, change, link('Все объекты', forSubject({}), { tone: 'quiet' })), shortcuts);
  }
  function render() {
    if (!state) return;
    const current = mode === 'calendar' ? selected : state;
    const items = current?.pages?.at(-1) || [];
    const selection = selected && h('section', { class: 'chronology-day' }, h('h3', { tabindex: '-1' }, `Выбран день ${selected.day} (UTC)`),
      button('Снять фильтр дня', { tone: 'quiet', onclick: () => { ++generation; selected = null; render(); modes.querySelector('input:checked').focus(); } }));
    count.textContent = current?.loading ? 'Загрузка событий' : current ? `${number(items.length)} на странице` : 'Выберите день';
    const note = h('p', { class: 'chronology-note' }, `Время событий · ${zone}`);
    const options = { caseId, forSubject, canReadScreenshots: session?.role === 'owner' };
    const display = !current ? null : current.error ? errorMessage(current.error)
      : current.loading ? h('p', { class: 'loading', role: 'status' }, 'Загрузка событий…')
      : mode === 'timeline' ? timelineView(items, categoryName, item => eventDescription(item, options)) : eventsTable(items, options);
    const pager = current?.pages && (current.pages.length > 1 || items.length === limit) && h('div', { class: 'fleet-pages events-pager' },
      button('К более новым', { symbol: 'back', disabled: current.pages.length < 2 || current.paging, onclick: () => {
        current.pages.pop(); current.atEnd = false; render(); rendered.querySelector('.events-pager button:not(:disabled)')?.focus();
      } }),
      h('span', {}, `Страница ${number(current.pages.length)}`),
      button('К более ранним', { symbol: 'arrow', disabled: items.length < limit || current.paging || current.atEnd,
        onclick: () => earlier(current, items.at(-1)?.id) }));
    if (mode === 'calendar') {
      const sample = state.pages[0];
      const calendar = calendarView({ month: state.month, range: state.range, events: sample, limited: sample.length === limit,
        activeDay: selected?.day, chooseDay, changeMonth: month => {
          state.month = month;
          render();
          rendered.querySelector('.calendar-month').focus();
        } });
      const details = selected ? [selection, note, display, pager] : [h('p', { class: 'chronology-note' }, 'Выберите день для просмотра событий.')];
      rendered.replaceChildren(calendar, ...details.filter(Boolean));
    } else rendered.replaceChildren(...[note, display, pager].filter(Boolean));
  }
  async function earlier(current, before) {
    if (!before || current.paging) return;
    const savedGeneration = generation;
    current.paging = true;
    progress.replaceChildren(h('p', { class: 'chronology-note' }, 'Загрузка предыдущей страницы…'));
    try {
      const entries = await fetchEvents(state.values, current.from, current.to, before);
      if (savedGeneration !== generation) return;
      progress.replaceChildren();
      if (entries.length) current.pages.push(entries);
      else {
        current.atEnd = true;
        progress.append(h('p', { class: 'chronology-note' }, 'Более ранних событий нет.'));
      }
    } catch (error) {
      if (savedGeneration === generation) progress.replaceChildren(errorMessage(error),
        button('Открыть срез сначала', { tone: 'quiet', onclick: async () => {
          try { await loadEvents(Object.fromEntries(new FormData(controls))); }
          catch (failure) { progress.replaceChildren(errorMessage(failure)); }
        } }));
    } finally {
      current.paging = false;
      if (savedGeneration === generation) {
        const keepFocus = rendered.contains(document.activeElement);
        render();
        if (keepFocus) rendered.querySelector('.events-pager button:not(:disabled)')?.focus();
      }
    }
  }
  async function chooseDay(day) {
    const request = ++generation;
    const { start, end } = dayBounds(day, state.range);
    selected = { day, loading: true, from: start, to: end };
    progress.replaceChildren();
    render();
    rendered.querySelector('.chronology-day h3').focus();
    try {
      const items = await fetchEvents(state.values, start, end);
      if (request === generation) selected = { day, pages: [items], from: start, to: end };
    } catch (error) {
      if (request === generation) selected = { day, error };
    }
    if (request !== generation) return;
    const keepFocus = rendered.contains(document.activeElement);
    render();
    if (keepFocus) rendered.querySelector('.chronology-day h3').focus();
  }
  async function loadEvents(values = {}, remember = false) {
    const end = values.to ? new Date(values.to) : new Date();
    const start = values.from ? new Date(values.from) : new Date(end.valueOf() - 7 * 86_400_000);
    if (!Number.isFinite(start.valueOf()) || !Number.isFinite(end.valueOf()) || start > end)
      throw new Error('Укажите период, в котором начало предшествует окончанию.');
    const from = start.toISOString();
    const to = end.toISOString();
    const filter = { ...values, ...subject, caseId };
    const request = ++generation;
    progress.replaceChildren();
    rendered.setAttribute('aria-busy', 'true');
    try {
      const items = await fetchEvents(filter, from, to);
      if (request !== generation) return;
      state = { pages: [items], from, to, values: filter, range: { start, end }, month: monthStart(end) };
      selected = null;
      if (remember) history.replaceState(null, '', timelineHref({ ...filter, from: values.from && from, to: values.to && to }));
      showScope(items);
      render();
      coverage?.select(state);
      related?.select(state);
      activity.replaceChildren();
      if (activityPanel.open) await loadActivity(state);
    } finally { if (request === generation) rendered.removeAttribute('aria-busy'); }
  }
  async function loadActivity(snapshot) {
    if (!snapshot) return;
    const query = queryFor(snapshot.values, snapshot.from, snapshot.to);
    try {
      const items = list(await api(`/events/activity?${query}`));
      if (snapshot !== state) return;
      activity.replaceChildren(h('p', {}, 'Дни указаны по UTC. Применены фильтры текущего среза.'),
        table('Активность по дням', ['День (UTC)', 'Категория', 'События'], items.map(record =>
          [val(record.day), categoryName(record.category), number(record.count)]), 'За выбранный период данных нет.'));
    } catch (error) { if (snapshot === state) activity.replaceChildren(errorMessage(error)); }
  }
  const initial = Object.fromEntries(new FormData(controls));
  initial.from = localValue('from') ? params.get('from') : '';
  initial.to = localValue('to') ? params.get('to') : '';
  await loadEvents(initial);
}

function subjectEvidence(subject) {
  const content = h('div', { class: 'stack', 'aria-live': 'polite' });
  const section = disclosure('Компьютеры, инциденты и материалы', content);
  section.open = Boolean(subject.account || subject.configuredAccount);
  let state = subject;
  section.addEventListener('toggle', () => {
    if (section.open && state && !content.hasChildNodes()) void load(state);
  });
  return { section, select(snapshot) {
    state = snapshot;
    content.replaceChildren();
    if (section.open) void load(snapshot);
  } };

  async function load(snapshot) {
    content.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Загрузка связанных материалов и инцидентов…'));
    const range = { from: snapshot.from, to: snapshot.to };
    const parameters = new URLSearchParams(Object.entries({ ...subject, ...range }).filter(([, value]) => value));
    try {
      const { cases, incidents, devices } = await api(`/events/related?${parameters}`);
      if (snapshot !== state) return;
      content.replaceChildren(...[
        list(devices).length > 0 && table('Компьютеры с событиями объекта', ['Компьютер', 'События', 'Последнее событие'],
          list(devices).map(item => [link(item.hostname, timelineHref({ ...subject, ...range, subjectDeviceId: item.id }), { tone: 'quiet' }),
            number(item.events), date(item.lastSeenAt)]), '', { stacked: true }),
        table('Доступные расследования', ['Расследование', 'События', 'Снимки и отчёт'], list(cases).map(item => {
          const casePath = `#cases/${id(item.id)}`;
          const casePeriod = { from: new Date(Math.max(Date.parse(item.startsAt), Date.parse(range.from))).toISOString(),
            to: new Date(Math.min(Date.parse(item.endsAt), Date.parse(range.to))).toISOString() };
          const exportQuery = new URLSearchParams({ format: 'pdf', preset: 'management', ...casePeriod });
          return [link(item.title, casePath, { tone: 'quiet' }), number(item.events),
            h('div', { class: 'actions' },
              item.snapshots > 0 && link(`Снимки · ${number(item.snapshots)}`,
                timelineHref({ ...subject, ...range, caseId: item.id, material: 'png' }), { tone: 'quiet' }),
              link('PDF расследования', apiPath(`/cases/${id(item.id)}/report?${exportQuery}`),
                { download: true, tone: 'quiet' }))];
        }), 'В ваших расследованиях за этот период нет связанных событий.', { stacked: true }),
        table('Инциденты объекта', ['Время', 'Правило', 'Критичность', 'Переход'], list(incidents).map(item =>
          [date(item.occurredAt), item.label, severityNames[item.severity] || val(item.severity),
            link('К инциденту', `#incidents?eventId=${id(item.eventId)}`, { tone: 'quiet' })]),
          'Для выбранного объекта и периода инциденты не зарегистрированы.', { stacked: true })].filter(Boolean));
    } catch (error) {
      if (snapshot === state) content.replaceChildren(errorMessage(error), button('Повторить запрос', { onclick: () => void load(snapshot) }));
    }
  }
}

function sourceCoverage(deviceId) {
  const content = h('div', { class: 'stack', 'aria-live': 'polite' });
  const section = disclosure('Покрытие источников и наблюдавшееся время', content);
  let state;
  section.addEventListener('toggle', () => {
    if (section.open && state && !content.hasChildNodes()) void load(state);
  });
  return { section, select(snapshot) {
    state = snapshot;
    content.replaceChildren();
    if (section.open) void load(snapshot);
  } };

  async function load(snapshot) {
    content.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Загрузка сведений об источниках…'));
    const query = new URLSearchParams({ from: snapshot.from, to: snapshot.to });
    for (const key of ['account', 'configuredAccount']) if (snapshot.values[key]) query.set(key, snapshot.values[key]);
    try {
      const { registration, sources, observations, policy } = await api(`/events/coverage/${id(deviceId)}?${query}`);
      if (state !== snapshot) return;
      const own = row => row.id === deviceId;
      const stamp = value => value ? date(value) : '—';
      const now = Date.now();
      function current(row) {
        if (row.revoked) return 'Регистрация отозвана';
        if (!row.currentBinding) return row.kind === 'browser' ? 'Привязка действовала в прошлом' : 'Только поступившие записи';
        if (own(row) && (!policy.enabled || !list(row.categories).some(category => policy.categories.includes(category))))
          return 'Запрещено действующей политикой';
        if (!row.heartbeatAt) return 'Диагностика ещё не получена';
        if (row.kind === 'windows' && now - Date.parse(row.heartbeatAt) > 10 * 60_000) return 'Давний диагностический сигнал';
        if (own(row) && row.policyVersion !== policy.version) return 'Агент ещё не подтвердил текущую политику';
        return sourceStates[row.status] || 'Источник не сообщил своего состояния';
      }
      content.replaceChildren(...[
        h('p', {}, `${registration.name} · ${stamp(snapshot.from)} — ${stamp(snapshot.to)}. Учтены период и выбранная учётная запись. Диагностика показывает последнее известное состояние.`),
        table('Покрытие источников', ['Источник', 'События', 'Последнее событие', 'Последняя диагностика', 'Состояние'],
          list(sources).map(row => [own(row) ? sourceLabels[row.source] || row.name : row.name, number(row.count), stamp(row.lastAt),
            stamp(row.heartbeatAt), [current(row), row.queueDepth > 0 && ` · В очереди ${number(row.queueDepth)}`,
              row.error && ` · ${sourceStates[row.error] || 'Клиент сообщил об ошибке'}`].filter(Boolean).join('')]),
          'Для регистрации нет сведений об источниках.', { stacked: true }),
        registration.kind === 'windows' && h('p', { class: 'subtle' },
          'Показываются только измеренные интервалы. Время сеанса и время приложений пересекаются. Пробелы в наблюдении в расчёт не входят.'),
        registration.kind === 'windows' && table('Наблюдавшееся время',
          ['Учётная запись', 'Сеанс Windows', 'Объект', 'Состояние', 'Длительность'],
          list(observations).slice(0, 100).map(row => [mono(row.account), mono(row.session), row.application || 'Сеанс целиком',
            ({ active: 'Активность', idle: 'Простой', unknown: 'Активность не определена' })[row.activityState],
            `${number(Math.round(row.durationMs / 100) / 10)} с`]), 'Измеренных интервалов для этого среза нет.', { stacked: true }),
        observations.length > 100 && h('p', { class: 'subtle' }, 'Показано 100 самых длительных строк. Сузьте период для подробностей.')].filter(Boolean));
    } catch (error) {
      if (state === snapshot) content.replaceChildren(errorMessage(error),
        button('Повторить запрос', { onclick: () => void load(snapshot) }));
    }
  }
}

const sourceLabels = {
  session: 'Сеансы Windows', focus: 'Фокус приложений', 'windows-security': 'Процессы Windows Security',
  'windows-session-audit': 'Сеансы Windows Security',
  'windows-administration': 'Администрирование Windows Security',
  'windows-file-audit': 'Доступ к файлам Windows Security',
  'windows-usb-audit': 'Распознавание USB-накопителей',
  'windows-print': eventOrigins['windows-print'],
  'windows-powershell': 'Windows PowerShell', 'powershell-7': 'PowerShell 7', 'windows-events': 'Прочие события Windows',
  browser: 'Браузер', directory: 'Каталог', security: 'Журнал безопасности', exchange: 'Exchange', keycloak: 'Keycloak Admin Events',
  'document-gateway': 'Документный шлюз S3', 'postfix-milter': 'Проверка вложений Postfix',
  'windows-keyboard': 'Ввод с клавиатуры Windows', 'windows-screen': 'Снимки экрана Windows',
};
const sourceStates = {
  disabled: 'Выключено у источника', ready: 'Доступен по последней проверке', 'access-denied': 'Нет доступа к журналу',
  'not-installed': 'Журнал не установлен', unavailable: 'Журнал недоступен', 'bookmark-recovered': 'Позиция в журнале восстановлена',
  'queue-full': 'Очередь заполнена', 'queue-full-events-missed': 'При переполнении потеряны события',
  'waiting-for-sample': 'Ожидается измерение', 'sampling-gap': 'Обнаружен пропуск измерений',
  'non-interactive-session': 'Нет интерактивного сеанса', 'notifications-unavailable': 'Нет уведомлений о состоянии сеанса',
  'session-state-unavailable': 'Не определено состояние сеанса', 'session-disconnected': 'Сеанс отключён',
  'session-locked': 'Сеанс заблокирован', 'session-logged-off': 'Пользователь вышел',
  'input-state-unavailable': 'Нет данных об активности', 'foreground-unavailable': 'Недоступно активное окно',
  'outside-application-policy': 'Активное приложение вне политики', 'event-upload-failed': 'Ошибка доставки событий',
  'audit-disabled': 'Нативный аудит отключён', 'details-enabled': 'Подробный аудит передаёт лишние поля',
  'source-unavailable': 'Нет доступа к API источника', 'unsupported-records': 'Есть записи вне утверждённой схемы',
  'no-matching-events': 'Источник не нашёл записей в области сбора', 'matching-events-observed': 'Есть записи штатного аудита',
  'input-desktop-unavailable': 'Недоступен интерактивный рабочий стол', 'batch-limit': 'Слишком большой период импорта',
  'policy-rejected-events': 'Сервер отклонил часть записей',
};

function workstationDetails(deviceId) {
  const output = h('div', { class: 'stack', 'aria-live': 'polite' });
  let filter = '';
  const controls = form([field('Найти установленное приложение', 'q', { type: 'search',
    maxlength: 180, placeholder: 'Название приложения' })], 'Найти', async values => {
    filter = values.get('q');
    await load(1);
  }, { compact: true });
  const section = disclosure('Общее и инвентарь компьютера', [controls, output]);
  section.addEventListener('toggle', () => {
    if (section.open && !output.hasChildNodes()) void load(1);
  });
  return section;

  async function load(page) {
    output.replaceChildren(h('p', { class: 'subtle' }, 'Загрузка инвентаря…'));
    try {
      const { inventory, hardware } = await api(`/events/workstations/${id(deviceId)}?${new URLSearchParams({ q: filter, page })}`);
      output.replaceChildren(listDetails([
        ['Компьютер', inventory.hostname], ['Снимок ПО', inventory.softwareAt ? date(inventory.softwareAt) : 'Нет данных'],
        ['Архитектура', hardware?.architecture], ['Логические процессоры', hardware?.logicalCpuCount],
        ['Память', bytes(hardware?.memoryBytes)], ['Снимок оборудования', hardware && date(hardware.collectedAt)],
      ]), table('Установленное программное обеспечение', ['Приложение', 'Издатель', 'Версия'],
      list(inventory.software).map(app => [app.name, val(app.publisher), val(app.version)]),
      inventory.softwareAt ? 'Приложения по запросу не найдены.' : 'Нет действующего снимка инвентаризации.', { stacked: true }),
      inventory.softwareCount > 50 && h('div', { class: 'fleet-pages' },
        button('Предыдущая страница', { disabled: page <= 1, onclick: () => void load(page - 1) }),
        h('span', {}, `Страница ${number(page)}`),
        button('Следующая страница', { disabled: page * 50 >= inventory.softwareCount, onclick: () => void load(page + 1) })));
    } catch (error) {
      output.replaceChildren(errorMessage(error), button('Повторить запрос', { onclick: () => void load(page) }));
    }
  }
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
    Object.entries(policyCategories).map(([key, text]) => h('label', { class: 'checkbox' },
      h('input', { type: 'checkbox', name: 'category', value: key, checked: list(current.categories).includes(key) }), text)));
  const contentControl = h('fieldset', { class: 'checkbox-set' }, h('legend', {}, 'Поля корпоративного источника'),
    Object.entries({ messageText: 'Текст сообщения', searchQuery: 'Поисковый запрос', commandText: 'Текст команды' }).map(([key, text]) =>
      h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'content', value: key, checked: list(current.contentFields).includes(key) }), text)));
  const edit = form([field('Группа назначения', 'group', { value: scope, maxlength: 80,
    hint: 'Пустое поле обновит общую политику. Группа без собственной версии наследует политику ближайшей родительской группы, затем общую.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'enabled', checked: current.enabled }), 'Сбор разрешён'),
    categoriesControl,
    field('Разрешённые приложения', 'applications', { type: 'textarea', rows: 3, value: list(current.applications).join('\n'),
      hint: 'Одно имя исполняемого файла на строку.' }),
    field('Разрешённые заголовки окон', 'windowTitles', { type: 'textarea', rows: 3, value: list(current.windowTitles).join('\n'),
      hint: 'Точные пары на отдельных строках в формате имя.exe|Заголовок. Включайте только заранее известные заголовки без персональных данных.' }),
    field('Каталоги файлового аудита Windows', 'fileScopes', { type: 'textarea', rows: 3, value: list(current.fileScopes).join('\n'),
      hint: 'По одному каталогу на строку в формате код|C:\\Corporate\\Documents. Нужна политика аудита Windows и SACL каталога.' }),
    field('Разрешённые очереди печати Windows', 'printers', { type: 'textarea', rows: 3, value: list(current.printers).join('\n'),
      hint: 'Одно точное имя локальной очереди на строку. Требуется журнал PrintService/Operational.' }),
    field('Контакт администратора', 'contact', { value: current.contact || '' }),
    contentControl,
    field('Описание', 'description', { type: 'textarea', value: current.description || '', required: true, rows: 3, maxlength: 360 })], 'Опубликовать политику', async (data) => {
      const group = data.get('group').trim();
      await api('/policies', { method: 'POST', body: { enabled: data.has('enabled'), categories: data.getAll('category'),
        group, contentFields: data.getAll('content'),
        windowTitles: data.get('windowTitles').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        fileScopes: data.get('fileScopes').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        printers: data.get('printers').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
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
  const query = new URLSearchParams(location.hash.split('?')[1] || '');
  const pageSize = 50;
  query.set('limit', pageSize);
  const items = list(await api(`/audit?${query}`));
  const names = {
    setup: 'Первичная настройка', login: 'Вход', logout: 'Выход', create_user: 'Создание учётной записи',
    disable_user: 'Отключение учётной записи', update_user: 'Изменение полномочий', create_case: 'Создание расследования', view_case: 'Просмотр расследования',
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
    cancel_scheduled_update: 'Отмена обновления', schedule_update: 'Обновление по расписанию',
    schedule_windows_rollout: 'Назначение пакета Windows', stop_windows_rollout: 'Остановка развёртывания Windows',
    rotate_windows_deployment_key: 'Выдача ключа обновления Windows', view_software_inventory: 'Просмотр приложений Windows',
    view_hardware_inventory: 'Просмотр оборудования Windows', retention_delete_hardware: 'Удаление устаревших снимков оборудования',
    update_fleet_group: 'Изменение структуры групп', schedule_windows_pilot: 'Назначение пилота Windows',
    approve_windows_main: 'Подтверждение основной группы Windows',
    retention_delete_software: 'Очистка сведений о приложениях',
    create_integration: 'Добавление интеграции', remove_integration: 'Удаление интеграции', test_integration: 'Проверка интеграции',
    create_file_store: 'Добавление файлового хранилища', update_file_store: 'Изменение файлового хранилища',
    remove_file_store: 'Удаление файлового хранилища', check_file_store: 'Проверка файлового хранилища',
    assign_file_store: 'Назначение файлового хранилища', move_case_material: 'Перенос материала',
    clean_case_material_sources: 'Очистка исходных копий материалов',
    export_configuration: 'Экспорт конфигурации', import_configuration: 'Импорт конфигурации',
  };
  const filters = form([h('div', { class: 'field-row' },
    field('Исполнитель или объект', 'q', { type: 'search', maxlength: 160, value: query.get('q') }),
    field('Действие', 'action', { choices: { '': 'Все действия', ...names }, value: query.get('action') }))],
  'Найти записи', async values => change(new URLSearchParams([...values].filter(([, value]) => value.trim()))), { compact: true });
  filters.querySelector('.form-actions').append(link('Сбросить', '#audit', { tone: 'quiet' }));
  const pager = h('div', { class: 'fleet-pages' }, query.has('before') && button('К новым записям', { onclick: () => {
    query.delete('before');
    change(query);
  } }), items.length === pageSize && button('Ранние записи', { symbol: 'arrow', onclick: () => {
    query.set('before', items.at(-1).id);
    change(query);
  } }));
  main.replaceChildren(title('Аудит действий', 'Кто входил в консоль, менял настройки, открывал дела и выносил материалы.', button('Обновить', { symbol: 'refresh', onclick: refresh })),
    panel('Журнал', [h('div', { class: 'panel-body' }, filters), table('Журнал аудита', ['Время', 'Исполнитель', 'Действие', 'Объект'], items.map((item) => [date(item.occurredAt),
      val(item.actor), h('span', { title: item.action }, names[item.action] || val(item.action)), h('span', { class: 'break-word' }, val(item.target))]),
    'Записей по этим условиям нет.'), pager.children.length && pager]));

  function change(params) {
    params.delete('limit');
    location.hash = params.size ? `audit?${params}` : 'audit';
  }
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
  const accountControls = (item) => {
    if (item.role === 'owner') return 'Защищённая запись';
    const changeRole = !item.directory && form([field('Роль', 'role', { choices: { analyst: roleNames.analyst, admin: roleNames.admin }, value: item.role })],
      'Сохранить роль', async (values, message) => {
        const role = values.get('role');
        if (role === item.role) { message.textContent = 'Эта роль уже назначена.'; return; }
        if (!await confirmAction('Изменить роль?', `Назначить «${roleNames[role]}» пользователю ${item.username}. Действующие сеансы будут завершены.`, 'Изменить роль')) return;
        await update(item, { role });
      }, { compact: true });
    const action = item.active ? 'Отключить доступ' : 'Включить доступ';
    return disclosure('Управление', [changeRole, button(action, { tone: item.active ? 'danger-text' : undefined, onclick: async () => {
      const description = item.active ? `${item.username} потеряет доступ к консоли. Действующие сеансы будут завершены.`
        : `${item.username} сможет начать новый сеанс со своим паролем и кодом аутентификатора.`;
      if (!await confirmAction(`${action}?`, description, action)) return;
      try { await update(item, { active: !item.active }); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } })]);
  };
  async function update(item, body) {
    await api(`/users/${id(item.id)}`, { method: 'PATCH', body });
    await refresh();
  }
  const directoryBody = h('div', { class: 'stack' });
  const directory = disclosure('Пользователь каталога', directoryBody);
  directory.addEventListener('toggle', async () => {
    if (!directory.open || directoryBody.hasChildNodes()) return;
    directoryBody.append(h('p', { role: 'status' }, 'Загружаем профили LDAPS…'));
    try { renderDirectory(list(await api('/integrations')).filter(item => item.kind === 'ldaps')); }
    catch (error) { directoryBody.replaceChildren(errorMessage(error)); }
  });
  main.replaceChildren(title('Учётные записи', 'Пользователи консоли и их полномочия.'),
    feedback, disclosure('Новая учётная запись', create), directory, disclosure('Полномочия ролей', [table('Полномочия ролей',
      ['Действие', 'Владелец', 'Администратор', 'Специалист ИБ'], [
        ['Управлять пользователями и читать журнал администрирования', 'Да', '—', '—'],
        ['Управлять устройствами, политиками и обслуживанием', 'Да', 'Да', '—'],
        ['Читать хронологию и создавать расследования', 'Да', '—', 'Да'],
        ['Открывать материалы дела', 'По членству в деле', '—', 'По членству в деле'],
      ])]), panel('Пользователи консоли', table('Учётные записи', ['Имя пользователя', 'Вход', 'Роль', 'Доступ', 'Управление'], items.map((item) => [
      h('strong', {}, item.username), item.directory ? 'Каталог и TOTP' : 'Локальный пароль и TOTP',
      item.directory ? 'По группе каталога' : roleNames[item.role] || val(item.role),
      pill(item.active ? 'Активна' : 'Отключена', item.active ? 'good' : 'warn'), accountControls(item),
    ]), 'На сервере нет учётных записей.')));

  function renderDirectory(profiles) {
    if (!profiles.length) {
      directoryBody.replaceChildren(link('Настроить профиль LDAPS', '#integrations', { tone: 'quiet' }));
      return;
    }
    const profileField = field('Профиль LDAPS', 'profileId', { required: true,
      choices: { '': 'Выберите профиль', ...Object.fromEntries(profiles.map(item => [item.id, item.name])) } });
    const usersField = h('div', { role: 'status' });
    const selected = profileField.querySelector('select');
    let revision = 0;
    selected.addEventListener('change', async () => {
      const request = ++revision;
      usersField.replaceChildren();
      if (!selected.value) return;
      usersField.append(h('p', {}, 'Загружаем пользователей из снимка…'));
      try {
        const snapshot = await api(`/integrations/${id(selected.value)}/directory/snapshot`);
        if (request !== revision) return;
        const people = list(snapshot.users);
        usersField.replaceChildren(people.length
          ? field('Запись каталога', 'externalId', { required: true, choices: { '': 'Выберите пользователя',
            ...Object.fromEntries(people.map(person => [person.id, [person.name, person.login, person.dn].filter(Boolean).join(' · ')])) } })
          : link('Синхронизировать каталог', '#integrations', { tone: 'quiet' }));
      } catch (error) {
        if (request === revision) usersField.replaceChildren(errorMessage(error));
      }
    });
    const add = form([profileField, usersField, field('Псевдоним в DLPsimple', 'username', {
      required: true, autocomplete: 'off', maxlength: 80, hint: 'Уникальное имя для входа в консоль.',
    })], 'Создать псевдоним', async data => {
      if (!data.get('externalId')) throw new Error('Выберите пользователя из снимка каталога.');
      const result = await api('/users/directory', { method: 'POST', body: Object.fromEntries(data) });
      directoryBody.replaceChildren(mfaKey(result, refresh));
      directoryBody.querySelector('.mfa-key button').focus();
    });
    directoryBody.replaceChildren(h('p', {}, 'Пользователь входит с новым псевдонимом, своим паролем каталога и кодом аутентификатора. Роль определяется действующей группой.'), add);
  }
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
  const storage = session.role === 'owner' ? [link('Файловые хранилища', '#file-stores', { tone: 'quiet' })] : [];
  main.replaceChildren(title('Настройки системы', 'Идентификация организации, адрес сервера и сроки хранения.', ...storage),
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

export async function operations(main) {
  let snapshot = await api('/operations');
  let loading = false;
  const operationNames = { backup: 'Резервная копия', update: 'Обновление', rollback: 'Откат' };
  const states = { scheduled: ['Запланировано', 'info'], queued: ['В очереди', 'neutral'], running: ['Выполняется', 'info'],
    succeeded: ['Готово', 'good'], completed: ['Готово', 'good'], failed: ['Ошибка', 'bad'], cancelled: ['Отменено', 'warn'],
    cancellationRequested: ['Запрошена отмена', 'warn'] };
  const stages = { verifying: 'Проверка комплекта', backup: 'Резервное копирование', restoring: 'Восстановление тестовой копии',
    starting: 'Запуск и проверка версии', publishing: 'Переключение сервера', rollback: 'Откат сервера', recovering: 'Восстановление после сбоя',
    validation: 'Проверка задания', completed: 'Завершено', cancelled: 'Отменено' };
  const active = ['scheduled', 'queued', 'running', 'cancellationRequested'];
  const feedback = h('div', { role: 'status' });
  const connection = h('div', { role: 'status' });
  const history = h('div');
  const lastError = h('div', { role: 'status' });
  const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
  const updateForm = form([field('Тег релиза', 'releaseId', { required: true, maxlength: 30, placeholder: 'v0.1.1' }),
    field('Начало обновления', 'scheduledAt', { type: 'datetime-local',
      hint: `Время браузера (${timeZone}). Оставьте поле пустым для запуска сейчас.` })], 'Подтвердить обновление', async values => {
    const selected = values.get('scheduledAt');
    const dateTime = selected ? new Date(selected) : null;
    if (dateTime && (!Number.isFinite(dateTime.valueOf()) || dateTime <= new Date())) throw new Error('Выберите будущие дату и время.');
    await submit('update', values.get('releaseId').trim(), dateTime?.toISOString());
  });
  const updatePanel = disclosure('Обновить сервер', [h('p', { class: 'text-block' },
    'Для запуска по расписанию оператор Linux заранее проверяет и размещает подписанный комплект выбранного тега. Перед началом сервер повторяет проверку.'), updateForm]);
  const available = h('div', { class: 'stack', 'aria-live': 'polite' });
  const catalog = button('Проверить версии на GitHub', { symbol: 'external', onclick: async event => {
    const control = event.currentTarget;
    control.disabled = true;
    available.replaceChildren(h('p', { class: 'subtle' }, 'Проверяем каталог выпусков…'));
    try {
      const current = await api('/server-releases');
      const rows = list(current.releases).map(release => [mono(release.tag),
        release.prerelease ? 'Тестовый' : 'Основной', date(release.publishedAt),
        disclosure('Изменения', h('p', { class: 'text-block' }, release.notes || 'Описание отсутствует.')),
        snapshot.enabled && release.upgrade ? button('Выбрать выпуск', { onclick: () => {
          updatePanel.open = true;
          const input = updateForm.elements.releaseId;
          input.value = release.tag;
          input.focus();
        } }) : '—']);
      available.replaceChildren(listDetails([['Установлено', mono(current.installed)], ['Проверено', date(current.checkedAt)]]),
        table('Выпуски на GitHub', ['Тег', 'Канал', 'Выпущен', 'Примечания', 'Действие'], rows, 'Подписанные выпуски в каталоге не найдены.'));
    } catch (error) { available.replaceChildren(errorMessage(error)); }
    finally { control.disabled = false; }
  } });
  const controls = panel('Управление сервером', h('div', { class: 'panel-body stack' }, h('div', { class: 'actions' },
    runButton('Создать резервную копию', 'backup', { symbol: 'document' }),
    runButton('Откатить версию', 'rollback', { tone: 'danger-text' })), updatePanel));
  main.replaceChildren(title('Обслуживание', 'Запланируйте обновление, следите за этапами и проверяйте результат.',
    button('Обновить состояние', { symbol: 'refresh', onclick: reload })), feedback, connection,
    snapshot.enabled ? controls : h('p', { class: 'notice' }, 'Помощник обслуживания отключён на сервере.'),
    panel('Выпуски сервера', h('div', { class: 'panel-body stack' }, h('div', { class: 'actions' }, catalog), available)),
    panel('Операции', [lastError, history]));
  draw();
  if (main.isConnected && snapshot.enabled) setTimeout(tick, 6_000);

  function runButton(label, kind, props) {
    return button(label, { ...props, onclick: async (event) => {
      const control = event.currentTarget;
      control.disabled = true;
      try { await submit(kind); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
      finally { control.disabled = false; }
    } });
  }
  async function submit(operation, releaseId, scheduledAt) {
    if (operation !== 'backup' && !await confirmAction(operationNames[operation], scheduledAt
      ? `Релиз ${releaseId}. Запуск после ${date(scheduledAt)}. Сервер может быть временно недоступен.`
      : 'Сервер может быть временно недоступен. Продолжить запуск операции?', scheduledAt ? 'Запланировать' : 'Запустить')) return;
    const result = await api('/operations', { method: 'POST', body: { operation, releaseId, scheduledAt } });
    feedback.replaceChildren(h('p', { class: 'notice success' }, result.scheduledAt
      ? `Обновление запланировано на ${date(result.scheduledAt)}.` : 'Операция поставлена в очередь.'));
    await reload();
  }
  function draw() {
    const open = new Set([...history.querySelectorAll('details[open]')].map(element => element.dataset.operation));
    const rows = list(snapshot.items).map(item => {
      const journal = list(item.log).map(entry => h('li', {}, h('time', { datetime: entry.at, class: 'tabular' }, date(entry.at)),
        ' · ', h('strong', {}, stages[entry.stage] || states[entry.stage]?.[0] || val(entry.stage)), h('p', {}, entry.message)));
      const more = disclosure('Журнал и результат', [listDetails([['Идентификатор', mono(item.id)],
        ['Резервная копия', mono(item.backupName)], ['Результат', item.message], ['Ошибка', item.error]]),
      journal.length ? h('ol', { class: 'operation-log' }, journal) : h('p', { class: 'subtle' }, 'Записи появятся после начала работы помощника.')]);
      more.dataset.operation = item.id;
      more.open = open.has(item.id);
      return [h('div', { class: 'cell-stack' }, h('strong', {}, operationNames[item.operation] || val(item.operation)), item.releaseId && mono(item.releaseId)),
        h('div', { class: 'cell-stack' }, pill(...(states[item.status] || [val(item.status), 'neutral'])),
          stages[item.stage] && h('small', {}, stages[item.stage])), date(item.scheduledAt), date(item.startedAt), date(item.finishedAt),
        [more, item.status === 'scheduled' && button('Отменить расписание', { tone: 'danger-text', onclick: async () => {
          if (!await confirmAction('Отменить запланированное обновление?', 'Помощник обработает отмену до начала установки.', 'Отменить расписание')) return;
          try { await api(`/operations/${id(item.id)}`, { method: 'DELETE' }); await reload(); }
          catch (error) { feedback.replaceChildren(errorMessage(error)); }
        } })]];
    });
    lastError.replaceChildren(snapshot.lastError ? h('div', { class: 'panel-body' }, h('p', { class: 'notice error' },
      h('strong', {}, 'Последняя ошибка'), h('span', {}, `${date(snapshot.lastError.finishedAt || snapshot.lastError.createdAt)} · ${snapshot.lastError.error}`))) : '');
    history.replaceChildren(table('Операции обслуживания', ['Операция', 'Статус и этап', 'Запланировано', 'Начало', 'Окончание', 'Подробнее'],
      rows, 'Операции ещё не выполнялись.'));
  }
  async function reload() {
    if (loading) return;
    loading = true;
    try {
      const next = await api('/operations');
      if (!main.isConnected) return;
      const changed = JSON.stringify(next) !== JSON.stringify(snapshot);
      snapshot = next;
      connection.replaceChildren();
      if (changed) draw();
    } catch (error) {
      if (!main.isConnected) return;
      connection.replaceChildren(error.status === 401 || error.status === 403 ? errorMessage(error) : h('p', { class: 'notice' },
        'Сервер временно недоступен. Состояние операции обновится после восстановления связи.'));
    } finally { loading = false; }
  }
  async function tick() {
    if (!main.isConnected) return;
    if (!document.hidden && snapshot.items.some(item => active.includes(item.status))) await reload();
    if (main.isConnected) setTimeout(tick, 6_000);
  }
}
