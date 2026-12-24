import { api, apiPath, button, confirmAction, copy, date, disclosure, errorMessage, field, form, h, icon, inputTime,
  id, link, list, listDetails, metadata, mfaKey, mono, panel, pill, reportControl, roleNames, safeDownload, severityNames,
  table, title, val, accountDisplay, applicationLabel, eventThumb, openScreenshotDialog, openRecordingDialog, personLabel } from './ui.js';
import { calendarView, dayBounds, monthStart, timelineView } from './chronology.js';
import { subjectSearch, timelineHref } from './subject-search.js';
import { openAddToCaseDialog } from './case-link.js';

export const commonCategories = {
  session: 'Сессии Windows', application: 'Приложения', process: 'Процессы', powershell: 'PowerShell',
  administration: 'Администрирование', diagnostic: 'Диагностика', browser: 'Браузер', directory: 'Каталог',
  corporate: 'Корпоративный источник', security: 'Безопасность', 'test-screenshot': 'Тестовый снимок',
  file: 'Файлы и передача', print: 'Печать Windows', usb: 'USB-накопители',
  keyboard: 'Ввод с клавиатуры', clipboard: 'Буфер обмена', screen: 'Снимки экрана',
  video: 'Видео рабочего стола', camera: 'Веб-камера', microphone: 'Микрофон', ai: 'Контроль ИИ',
  network: 'Сеть', mail: 'Почта', messenger: 'Мессенджеры', conference: 'ВКС-контроль', watermark: 'Водяные знаки',
};
const policyCategories = { ...commonCategories, screen: 'Периодические снимки экрана',
  'screen-events': 'Снимки при смене окна или вкладки', 'screen-continuous': 'Непрерывная запись экрана (1 кадр/с)',
  'software-inventory': 'Установленные приложения Windows', 'hardware-inventory': 'Оборудование Windows' };
const eventOrigins = { browser: 'Браузер', 'windows-security': 'Журнал Windows Security', powershell: 'PowerShell',
  wef: 'Коллектор WEF', windows: 'Агент Windows', directory: 'Каталог', corporate: 'Корпоративная система',
  exchange: 'Exchange Server',
  keycloak: 'Keycloak',
  'document-gateway': 'Документный шлюз', 'windows-print': 'Журнал печати Windows',
  'windows-keyboard': 'Ввод с клавиатуры Windows', 'windows-clipboard': 'Буфер обмена Windows',
  'windows-screen': 'Снимки экрана Windows', 'windows-video': 'Видео рабочего стола Windows',
  'windows-camera': 'Веб-камера Windows', 'windows-microphone': 'Микрофон Windows',
  'linux-preload': 'Файлы Linux (preloader)', 'linux-file': 'Файловый монитор Linux',
  'linux-logfile': 'Лог-файлы Linux', 'linux-window': 'Окна Linux (WM_CLASS)',
  'linux-tty': 'Терминал Linux', 'linux-clipboard': 'Буфер обмена Linux', 'linux-session': 'Сеансы Linux',
  'macos-file': 'Файловый монитор macOS', 'macos-logfile': 'Лог-файлы macOS',
  'macos-window': 'Окна macOS', 'macos-tty': 'Терминал macOS', 'macos-clipboard': 'Буфер обмена macOS',
  'macos-session': 'Сеансы macOS',
  'windows-file-audit': 'Доступ к файлам Windows', 'windows-file-ops': 'Файловые операции Windows',
  'windows-usb-audit': 'USB-накопители Windows', 'windows-usb-device': 'Съёмные носители Windows',
  'windows-print-spool': 'Спулер печати Windows', 'windows-usb-control': 'Управление USB и ВНИ',
  'windows-ai': 'Контроль ИИ Windows', 'windows-network': 'Сетевые соединения и DNS Windows',
  'windows-conference': 'ВКС-контроль Windows', 'windows-watermark': 'Водяные знаки Windows',
  'windows-mail': 'Почта Windows', 'managed-browser': 'Управляемый браузер',
  'nextcloud-talk': 'Сообщения Nextcloud Talk', 'nextcloud-files-search': 'Поиск Nextcloud Files',
  'postfix-delivery': 'Доставка почты Postfix', 'postfix-milter': 'Проверка вложений Postfix',
  security: 'Система безопасности' };

export const categoryName = (value) => policyCategories[value] || val(value);
const number = (value) => typeof value === 'number' ? value.toLocaleString('ru-RU') : val(value);
const bytes = (value) => Number.isFinite(value) ? `${(value / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ` : '—';
const eventPerson = (item) => (item?.account || item?.accountName || item?.configuredAccount) ? personLabel(item) : '—';
const durationLabel = (value) => {
  const ms = Number(value || 0);
  if (!Number.isFinite(ms) || ms <= 0) return '—';
  const seconds = Math.round(ms / 100) / 10;
  if (seconds < 60) return `${seconds.toLocaleString('ru-RU')} с`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes} мин ${Math.floor(seconds % 60)} с`;
  return `${Math.floor(minutes / 60)} ч ${minutes % 60} мин`;
};
const groupLabel = (group) => group || 'Общая политика';
const defaultAiClients = ['chatgpt.exe', 'claude.exe', 'cursor.exe', 'windsurf.exe', 'codex.exe',
  'opencode.exe', 'ollama.exe', 'lm studio.exe', 'jan.exe', 'gemini.exe'];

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
  const person = eventPerson(event);
  const assigned = event.configuredAccount && event.configuredAccount !== accountDisplay(event) ? event.configuredAccount : null;
  const userFilter = event.accountName ? { accountName: event.accountName }
    : event.account && !/^S-1-/i.test(event.account) ? { accountName: event.account }
    : event.account ? { account: event.account } : null;
  const screenshotUrl = canReadScreenshots && event.context?.screenshotId && event.deviceId
    ? apiPath(`/fleet/devices/${id(event.deviceId)}/screenshots/${id(event.context.screenshotId)}`) : null;
  const shadowUrl = event.context?.shadowId ? apiPath(`/shadow-copies/${id(event.context.shadowId)}`) : null;
  return [listDetails([
    ['Событие', mono(event.id)], ['Компьютер события', event.eventHostname || event.deliveryHostname],
    ['Источник доставки', event.deliveryHostname || event.hostname || mono(event.deviceId)],
    ['Произошло', date(event.occurredAt)], ['Получено сервером', date(event.receivedAt)],
    ['Пользователь', person], ...(assigned ? [['Назначенная учётная запись', assigned]] : []),
    ['Сеанс', event.session], ['Заголовок окна', event.context?.windowTitle],
    ...(event.context?.initiatorApplication || event.context?.initiatorPid
      ? [['Инициатор', [event.context.initiatorApplication, event.context.initiatorPid ? `PID ${event.context.initiatorPid}` : null]
          .filter(Boolean).join(' · ') + (event.context.initiatorSource ? ` (${event.context.initiatorSource})` : '')]] : []),
    ['Источник', event.source], ['Действие', event.actionLabel || event.action], ['Результат', event.resultLabel || event.result],
    ...(event.context?.fileName ? [['Файл', event.context.fileName]] : []),
    ...(event.context?.relativePath ? [['Путь в области', event.context.relativePath]] : []),
    ...(event.context?.shadowId ? [['Теневая копия', h('a', { href: shadowUrl, download: true }, event.context.fileName || 'Скачать')]] : []),
  ]),
  event.context?.scriptText && h('section', { class: 'context' }, h('h3', {}, 'Команда или сценарий PowerShell'),
    h('pre', { class: 'ws-typed' }, event.context.scriptText)),
  event.context?.commandLine && h('section', { class: 'context' }, h('h3', {}, 'Командная строка процесса'),
    h('pre', { class: 'ws-typed' }, event.context.commandLine)),
  event.context?.commandText && h('section', { class: 'context' }, h('h3', {}, 'Команда терминала'),
    h('pre', { class: 'ws-typed' }, event.context.commandText)),
  event.context?.clipboardText && h('section', { class: 'context' }, h('h3', {}, 'Текст из буфера обмена'),
    h('pre', { class: 'ws-typed' }, event.context.clipboardText)),
  event.context?.clipboardFileNames && h('section', { class: 'context' }, h('h3', {}, 'Файлы в буфере обмена'),
    h('pre', { class: 'ws-typed' }, event.context.clipboardFileNames)),
  event.context?.clipboardImageSha256 && h('section', { class: 'context' }, h('h3', {}, 'Изображение в буфере обмена'),
    h('p', {}, `${event.context.clipboardImageWidth || '—'}×${event.context.clipboardImageHeight || '—'}, ${event.context.clipboardImageBytes || '—'} байт, SHA-256 ${event.context.clipboardImageSha256}`)),
  event.context?.logLine && h('section', { class: 'context' }, h('h3', {}, 'Строка лог-файла'),
    h('pre', { class: 'ws-typed' }, event.context.logLine)),
  event.id && h('div', { class: 'actions' },
    !caseId && button('В дело', { tone: 'primary', symbol: 'plus', onclick: () => openAddToCaseDialog({ event }) }),
    button('Скопировать идентификатор', { onclick: () => copy(event.id, copied) }), copied),
  forSubject && h('div', { class: 'actions' },
    event.deviceId && link(event.subjectDeviceId ? 'События компьютера' : 'События источника доставки',
      forSubject(device), { tone: 'quiet', symbol: 'devices' }),
    userFilter && link('События пользователя', forSubject(userFilter), { tone: 'quiet', symbol: 'users' }),
    event.configuredAccount && link('События назначенной учётной записи',
      forSubject({ configuredAccount: event.configuredAccount }), { tone: 'quiet', symbol: 'users' }),
    event.subjectDeviceId && userFilter &&
      link('Пользователь на этом ПК', forSubject({ ...device, ...userFilter }), { tone: 'quiet' })),
  (materials?.length || event.moreMaterials) && h('section', { class: 'context' }, h('h3', {}, 'Материалы дела'),
    h('ul', { class: 'event-materials' }, materials), event.moreMaterials && h('a', { href: `#cases/${id(caseId)}` }, 'Открыть все материалы дела')),
  screenshotUrl && h('div', { class: 'actions' },
    button('Открыть снимок экрана', { symbol: 'images', onclick: () => openScreenshotDialog({
      src: screenshotUrl, deviceId: event.deviceId, screenshotId: event.context.screenshotId,
      deviceName: event.eventHostname || event.deliveryHostname || event.hostname || '',
      userName: person, occurredAt: event.occurredAt,
    }) })),
  event.context?.recordingId && h('div', { class: 'actions' },
    button('Открыть запись', { symbol: 'monitor', onclick: () => openRecordingDialog({
      recordingId: event.context.recordingId, title: event.actionLabel || event.action,
      deviceName: event.eventHostname || event.deliveryHostname || event.hostname || '',
      userName: person, occurredAt: event.occurredAt, fileName: event.context.fileName || '',
      format: event.context.format || '', mediaType: event.context.mediaType || '', category: event.category,
    }) })),
  event.context && disclosure('Технический контекст', h('div', { class: 'context' }, metadata(event.context)))];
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

const eventDescription = (event, options) => disclosure('Сведения о событии', eventDetail(event, options));

export function eventsTable(items, options = {}) {
  const columns = [
    { key: 'time', label: 'Время', sort: 'time' },
    { key: 'action', label: 'Действие', sort: 'action' },
    { key: 'host', label: 'Компьютер', sort: 'host' },
    { key: 'user', label: 'Пользователь', sort: 'user' },
    { key: 'source', label: 'Источник', sort: 'source' },
    ...(options.canReadScreenshots ? [{ key: 'image', label: 'Снимок', sort: 'image' }] : []),
    { key: 'details', label: 'Контекст' },
  ];
  let sort = { key: 'time', desc: true };
  let visible = matchMedia('(max-width: 760px)').matches ? 25 : 50;
  const root = h('div', { class: 'events-table-wrap' });
  const scroll = h('div', { class: 'table-scroll table-responsive' });
  const footer = h('div', { class: 'events-more' });
  const value = (item, key) => ({
    time: Date.parse(item.occurredAt) || 0,
    action: item.actionLabel || item.action || '',
    host: item.eventHostname || item.deliveryHostname || '',
    user: eventPerson(item),
    source: eventOrigins[item.origin] || item.source || '',
    image: item.context?.screenshotId ? 1 : 0,
  }[key] ?? '');
  const cell = (label, content) => h('td', { role: 'cell' },
    [h('span', { class: 'table-cell-label', 'aria-hidden': 'true' }, label), h('div', { class: 'table-cell-value' }, content)]);
  function draw(focusMore = false) {
    const sorted = [...items].sort((a, b) => {
      const left = value(a, sort.key), right = value(b, sort.key);
      const order = typeof left === 'number' && typeof right === 'number'
        ? left - right : String(left).localeCompare(String(right), 'ru', { numeric: true });
      return sort.desc ? -order : order;
    });
    const heads = columns.map(column => h('th', { scope: 'col', role: 'columnheader',
      'aria-sort': column.sort && sort.key === column.sort ? (sort.desc ? 'descending' : 'ascending') : null },
    column.sort ? h('button', { type: 'button', class: 'column-sort', 'data-sort': column.sort, onclick: () => {
      sort = { key: column.sort, desc: sort.key === column.sort ? !sort.desc : column.sort === 'time' || column.sort === 'image' };
      draw();
      scroll.querySelector(`th button[data-sort="${column.sort}"]`)?.focus();
    } }, column.label) : column.label));
    const shown = sorted.slice(0, visible);
    const rows = shown.map(item => {
      const shownPerson = eventPerson(item);
      const thumb = options.canReadScreenshots
        ? eventThumb(item, { canReadScreenshots: true, userName: shownPerson, compact: true }) || h('span', { class: 'muted-dash' }, '—')
        : null;
      const cells = [
        h('time', { datetime: item.occurredAt, class: 'tabular' }, date(item.occurredAt)),
        h('div', { class: 'cell-stack' }, h('strong', {}, val(item.actionLabel || item.action)),
          h('small', {}, [categoryName(item.category), item.resultLabel || item.result].filter(Boolean).join(' · '))),
        h('div', { class: 'cell-stack' }, val(item.eventHostname),
          item.deliveryHostname && item.deliveryHostname !== item.eventHostname && h('small', {}, item.deliveryHostname)),
        item.configuredAccount && item.configuredAccount !== accountDisplay(item)
          ? h('div', { class: 'cell-stack' }, shownPerson, h('small', {}, `Назначено: ${item.configuredAccount}`)) : shownPerson,
        eventOrigins[item.origin] || val(item.source),
        ...(options.canReadScreenshots ? [thumb] : []),
        button('Подробнее', { tone: 'quiet', onclick: () => openEventDetail(item, options) }),
      ];
      const row = h('tr', { class: 'event-row-clickable' },
        cells.map((content, index) => cell(columns[index].label, content)));
      row.addEventListener('click', event => {
        if (event.target.closest('button,a,details,summary,input,select,textarea')) return;
        openEventDetail(item, options);
      });
      return row;
    });
    scroll.replaceChildren(h('table', { class: 'events-table', role: 'table' },
      h('caption', { class: 'sr-only' }, 'События'),
      h('thead', { role: 'rowgroup' }, h('tr', { role: 'row' }, heads)),
      h('tbody', { role: 'rowgroup' }, rows.length ? rows : h('tr', {}, h('td', { colspan: columns.length },
        'События ещё не поступили или отсутствуют в выбранном диапазоне.')))));
    const remaining = sorted.length - shown.length;
    if (remaining > 0) {
      const step = matchMedia('(max-width: 760px)').matches ? 25 : 50;
      footer.replaceChildren(
        h('span', { class: 'subtle' }, `Показано ${number(shown.length)} из ${number(sorted.length)} · осталось ${number(remaining)}`),
        button(`Показать ещё ${number(Math.min(step, remaining))}`, { symbol: 'arrow', onclick: () => {
          visible += matchMedia('(max-width: 760px)').matches ? 25 : 50;
          draw(true);
        } }));
    } else if (sorted.length > 50) {
      footer.replaceChildren(h('span', { class: 'subtle' }, `Показано ${number(shown.length)} из ${number(sorted.length)}`));
    } else footer.replaceChildren();
    if (focusMore) footer.querySelector('button')?.focus();
  }
  root.append(scroll, footer);
  draw();
  return root;
}

function setupChecklist(setup) {
  const { directory, stations } = setup;
  const rows = [
    ['Адрес и сертификат', setup.address ? 'Адрес задан' : 'Адрес не задан',
      'Проверьте HTTPS и срок действия сертификата.', link('Настройки', '#settings', { tone: 'quiet' })],
    ['Active Directory', directory.errors ? pill('Ошибка LDAPS', 'bad') :
      directory.ok ? pill('Подключено', 'good') : 'Нет успешной проверки',
      directory.total ? `Успешных проверок: ${directory.ok} из ${directory.total}. Ошибок: ${directory.errors}.` :
        'Для подключения домена укажите служебную запись с правом чтения каталога.',
      link('Настроить LDAPS', '#integrations?kind=ldaps', { tone: 'quiet' })],
    ...(setup.accounts != null ? [['Доступ к консоли', `Активных записей кроме владельца: ${setup.accounts}`,
      'Назначьте роли администраторов и аналитиков.', link('Учётные записи', '#users', { tone: 'quiet' })]] : []),
    ...(setup.stores != null ? [['Материалы дел', `Проверенных хранилищ: ${setup.stores}`,
      'Внешнее хранилище необязательно. По умолчанию используется PostgreSQL.', link('Хранилища', '#file-stores', { tone: 'quiet' })]] : []),
    ['Рабочие станции', pill(`На связи: ${stations.online} из ${stations.total}`, stations.online ? 'good' : 'neutral'),
      `Без первого сигнала: ${stations.pending}. Вне сети: ${stations.total - stations.online - stations.pending}. Интервал связи — 3 минуты.`,
      h('div', { class: 'actions' }, link('Все', '#devices', { tone: 'quiet' }),
        stations.online > 0 && link('На связи', '#devices?status=online', { tone: 'quiet' }),
        stations.total > stations.online + stations.pending && link('Вне сети', '#devices?status=offline', { tone: 'quiet' }),
        stations.pending > 0 && link('Без сигнала', '#devices?status=pending', { tone: 'quiet' }))]
  ];
  return panel('Первичная настройка', table('Готовность системы', ['Шаг', 'Состояние', 'Что проверить', 'Раздел'],
    rows, '', { stacked: true, report: 'overview', columns: [0,1,2], sortable: false }));
}

export async function overview(main, { session, canInvestigate, canManage, refresh }) {
  const [data, recent] = await Promise.all([api('/overview'), canInvestigate ? api('/events?limit=7').then(list).catch(() => null) : []]);
  const statistics = [
    ['Устройства и источники', data.devices, 'devices', 'Активные регистрации', canManage ? '#devices' : null],
    ['На связи', data.online, 'diagnostics', 'По последнему сигналу', canManage ? '#devices?status=online' : null],
    ['События', data.events, 'events', 'Принято за 24 часа', canInvestigate ? '#events' : null],
    ['Расследования', data.cases, 'cases', 'Дела с вашим участием', canInvestigate ? '#cases' : null],
    ...(canInvestigate ? [['Открытые инциденты', data.incidents, 'incidents', 'Новые и на рассмотрении', '#incidents']] : []),
  ].filter(([, amount]) => amount !== null && amount !== undefined);
  const metrics = h('dl', { class: `metrics overview-metrics${statistics.length === 2 ? ' metrics-two' : ''}` },
    statistics.map(([label, amount, symbol, note, href]) => {
      const content = [h('dt', {}, icon(symbol, 18), label), h('dd', {}, number(amount), h('small', {}, note))];
      return href ? h('a', { class: 'metric', href, title: 'Открыть раздел' }, ...content) : h('div', { class: 'metric' }, ...content);
    }));
  const recentStream = recent === null ? h('p', { class: 'notice' }, 'Последние события не загрузились. Повторите запрос.')
    : recent.length ? h('ul', { class: 'recent-events' }, recent.map(item => h('li', {},
      h('time', { datetime: item.occurredAt }, date(item.occurredAt)), h('div', {},
        h('strong', {}, val(item.actionLabel || item.action)),
        h('small', {}, [categoryName(item.category), item.eventHostname || item.deliveryHostname || item.hostname,
          accountDisplay(item)].filter(Boolean).join(' · '))),
      eventDescription(item)))) : h('p', { class: 'empty' }, 'Ожидаются первые события от зарегистрированных источников.');
  const details = listDetails([['Версия', mono(data.version)], ['Коммит', mono(data.commit)]]);
  const eventsPanel = canInvestigate && panel('Последние события', recentStream,
    link('Открыть хронологию', '#events', { tone: 'quiet', symbol: 'arrow' }));
  const version = panel('Сервер', h('div', { class: 'panel-body overview-version' }, details));
  const heading = title('Обзор системы', location.host,
    button('Обновить', { symbol: 'refresh', onclick: refresh }));
  if (!canManage) {
    main.replaceChildren(heading, metrics, h('div', { class: 'overview-layout' },
      h('div', { class: 'stack overview-main' }, eventsPanel),
      h('div', { class: 'stack overview-side' }, version)));
    return;
  }
  const address = h('small', {}, 'Сверяем адрес входа…');
  const directory = h('small', {}, 'Проверяем состояние подключения…');
  const checks = [
    ...(data.setup && data.setup.stations.total === 0
      ? [['Установить первого агента', '#remote-install', 'Пакет и утилита — без ключей и входа в сервер']] : []),
    ['Адрес и сертификат', '#settings', address],
    ['Active Directory · LDAPS', '#integrations?kind=ldaps', directory],
    ...(session.role === 'owner' ? [
      ['Доступ операторов', '#users', 'Проверить роли и учётные записи'],
      ['Файловые хранилища', '#file-stores', 'Проверить размещение материалов'],
    ] : []),
    ['Рабочие станции', '#devices', data.setup
      ? `На связи: ${data.setup.stations.online} из ${data.setup.stations.total} · без сигнала: ${data.setup.stations.pending}`
      : 'Проверить регистрацию и состояние связи'],
  ];
  const checklist = panel('Готовность системы', h('div', { class: 'quick-links overview-checks' },
    checks.map(([label, href, note], i) => h('a', { href },
      h('strong', { class: 'quick-icon' }, i + 1), h('span', {}, h('strong', {}, label),
        typeof note === 'string' ? h('small', {}, note) : note), icon('arrow', 16)))));
  main.replaceChildren(heading, metrics, h('div', { class: 'overview-layout' },
    h('div', { class: 'stack overview-main' }, eventsPanel),
    h('div', { class: 'stack overview-side' }, checklist, version,
      data.setup && disclosure('Подробная проверка и отчёт', setupChecklist(data.setup)))));
  void api('/settings').then(settings => {
    address.textContent = !settings.publicOrigin ? 'Адрес не задан' : settings.publicOrigin === location.origin
      ? 'Адрес входа совпадает с сохранённым' : 'Адрес входа отличается от сохранённого';
  }).catch(() => { address.textContent = 'Не удалось прочитать настройки'; });
  const domains = data.setup?.directory;
  directory.textContent = !domains ? 'Состояние недоступно' : !domains.total ? 'Подключение не настроено' :
    domains.errors ? 'Ошибка последней проверки' : `Подтверждено подключений: ${domains.ok} из ${domains.total}`;
}

export async function events(main, { key, session }) {
  const params = new URLSearchParams(location.hash.split('?')[1] || '');
  const caseId = params.get('caseId');
  const subject = { deviceId: params.get('deviceId'), subjectDeviceId: params.get('subjectDeviceId'),
    account: params.get('account'), accountName: params.get('accountName'), configuredAccount: params.get('configuredAccount') };
  const hasSubject = Object.values(subject).some(Boolean);
  const filterKeys = ['category', 'origin', 'deviceId', 'subjectDeviceId', 'account', 'accountName', 'configuredAccount', 'q', 'caseId', 'material'];
  const limit = 200;
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
  const count = h('span', { class: 'count', role: 'status' });
  const scope = h('div', { class: 'event-scope', hidden: true });
  const rendered = h('div', {}, h('p', { class: 'loading', role: 'status' }, 'Загрузка событий…'));
  const progress = h('div', { class: 'event-feedback', role: 'status' });
  let state;
  let selected;
  let mode = 'table';
  let calendarCollapsed = false;
  try {
    const saved = localStorage.getItem('dlp-chronology-calendar-collapsed');
    calendarCollapsed = saved === null ? matchMedia('(max-width: 760px)').matches : saved === '1';
  } catch { /* storage unavailable */ }
  let generation = 0;
  const modes = h('fieldset', { class: 'chronology-modes', onchange: (event) => { mode = event.target.value; render(); } },
    h('legend', { class: 'sr-only' }, 'Представление хронологии'),
    Object.entries({ table: 'Таблица', timeline: 'Карточки', calendar: 'Календарь' }).map(([value, name]) =>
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
  const quickInput = h('input', { type: 'search', name: 'quickQ', maxlength: 120,
    placeholder: 'Действие или результат', 'aria-label': 'Поиск по действию или результату',
    value: params.get('q') || '' });
  const controls = form([h('div', { class: 'filter-grid' },
    field('Источник', 'origin', { choices: { '': 'Все источники', ...eventOrigins }, value: params.get('origin') }),
    field('Категория', 'category', { choices: { '': 'Все категории', ...commonCategories }, value: key || params.get('category') }),
    caseId && field('Связанный материал', 'material', { choices: { '': 'Все события', png: 'Изображения PNG', pdf: 'Документы PDF', text: 'Текст TXT' }, value: params.get('material') })),
  h('fieldset', { class: 'event-period' }, h('legend', {}, `Период · ${zone}`), h('div', { class: 'filter-grid' },
    field('Начало', 'from', { type: 'datetime-local', value: localValue('from') }),
    field('Окончание', 'to', { type: 'datetime-local', value: localValue('to') })))],
  'Применить фильтры', async data => loadEvents({ ...formFilters(data), q: quickInput.value.trim() }, true), { compact: true });
  controls.addEventListener('input', ({ target }) => {
    if (dateFields.includes(target.name) && target.value !== localValue(target.name)) editedDates.add(target.name);
  });
  controls.querySelector('.form-actions').append(button('Сбросить фильтры', { tone: 'quiet', onclick: async () => {
    for (const control of controls.elements) {
      if (['category', 'origin', 'material'].includes(control.name)) control.value = '';
      if (dateFields.includes(control.name)) control.value = caseId ? localValue(control.name) : '';
    }
    quickInput.value = '';
    editedDates.clear();
    try { await loadEvents({ ...formFilters(new FormData(controls)), q: '' }, true); }
    catch (error) { progress.replaceChildren(errorMessage(error)); }
  } }));
  const applyQuick = async () => {
    try { await loadEvents({ ...formFilters(new FormData(controls)), q: quickInput.value.trim() }, true); }
    catch (error) { progress.replaceChildren(errorMessage(error)); }
  };
  const quickForm = h('form', { class: 'events-quick', role: 'search', onsubmit: event => { event.preventDefault(); void applyQuick(); } },
    quickInput, button('Найти', { type: 'submit', tone: 'primary', symbol: 'search' }));
  const presetButtons = [['За сутки', 1], ['7 дней', 7], ['30 дней', 30]].map(([label, days]) => button(label, {
    tone: 'quiet', onclick: async () => {
      const end = new Date();
      const start = new Date(end.valueOf() - days * 86_400_000);
      controls.elements.namedItem('from').value = inputTime(start);
      controls.elements.namedItem('to').value = inputTime(end);
      editedDates.add('from'); editedDates.add('to');
      try { await loadEvents({ ...formFilters(new FormData(controls)), q: quickInput.value.trim(), from: start.toISOString(), to: end.toISOString() }, true); }
      catch (error) { progress.replaceChildren(errorMessage(error)); }
    },
  }));
  const quickBar = h('section', { class: 'surface events-quick-bar', 'aria-label': 'Быстрый поиск по хронологии' },
    quickForm, h('div', { class: 'actions events-presets', role: 'group', 'aria-label': 'Быстрый период' }, ...presetButtons));
  const activity = h('div', { class: 'activity-table' });
  const activityPanel = disclosure('Активность по дням', activity);
  activityPanel.addEventListener('toggle', async () => {
    if (activityPanel.open && !activity.hasChildNodes()) await loadActivity(state);
  });
  const subjectPanel = !caseId && disclosure('Компьютер или пользователь', subjectSearch({
    period: () => currentPeriod(), destination: forSubject,
  }));
  if (subjectPanel) {
    subjectPanel.id = 'timeline-subject-search';
    subjectPanel.setAttribute('aria-label', 'Поиск компьютера или пользователя');
  }
  const head = caseId ? title('Хронология дела', 'Связанные события и подтверждающие материалы.',
    link('К расследованию', `#cases/${id(caseId)}`, { tone: 'quiet', symbol: 'back' }))
    : title('Хронология', hasSubject ? '' : 'События рабочих станций и подключённых источников аудита.');
  const workstation = subject.subjectDeviceId && !caseId && workstationDetails(subject.subjectDeviceId);
  const coverage = !caseId && (subject.subjectDeviceId || subject.deviceId)
    ? sourceCoverage(subject.subjectDeviceId || subject.deviceId) : null;
  const related = !caseId && hasSubject ? subjectEvidence(subject) : null;
  const userActivity = !caseId && (subject.account || subject.accountName || subject.configuredAccount)
    ? userActivityView(subject, { canReadScreenshots: session?.role === 'owner' }) : null;
  main.classList.add('chronology-page');
  const filterLabel = h('span', {}, 'Фильтры');
  const filtersPanel = disclosure(filterLabel, controls);
  const extra = [coverage?.section, related?.section, workstation].filter(Boolean);
  const tools = h('div', { class: 'chronology-tools' }, filtersPanel,
    subjectPanel, extra.length > 0 && disclosure('Сведения об объекте', extra));
  const stickyControls = h('div', { class: 'chronology-sticky' }, quickBar, tools);
  const syncSticky = () => {
    stickyControls.classList.toggle('has-open-panel',
      [...stickyControls.querySelectorAll('details')].some(item => item.open));
    if (subjectPanel) scope.querySelectorAll('[data-subject-toggle]').forEach(item =>
      item.setAttribute('aria-expanded', String(subjectPanel.open)));
  };
  stickyControls.querySelectorAll('details').forEach(item => item.addEventListener('toggle', syncSticky));
  const eventsPanel = panel('События', [progress, rendered], count);
  eventsPanel.querySelector('.panel-header').insertBefore(modes, count);
  main.replaceChildren(...[head, scope, userActivity?.section, stickyControls, eventsPanel, activityPanel].filter(Boolean));

  function updateFilters(values, start, end) {
    const labels = ['origin', 'category', 'material'].map(name => {
      const field = controls.elements.namedItem(name);
      return values[name] && [...(field?.options || [])].find(option => option.value === values[name])?.text;
    }).filter(Boolean);
    if (values.q) labels.push('«' + values.q + '»');
    const period = values.from || values.to ? date(start) + ' – ' + date(end) : 'Последние 7 дней';
    filterLabel.textContent = ['Фильтры', period, ...labels].join(' · ');
    if (filtersPanel.open) {
      filtersPanel.open = false;
      filtersPanel.querySelector('summary').focus();
    }
  }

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
    const personSubject = accountDisplay(subject) || observed && accountDisplay(observed);
    const person = personSubject || (subject.account || subject.accountName || subject.configuredAccount) ? personSubject || 'Пользователь не определён' : '';
    const label = [device, person,
      subject.configuredAccount && subject.configuredAccount !== personSubject ? `Назначено: ${subject.configuredAccount}` : '']
      .filter(Boolean).join(' · ');
    const change = subjectPanel && button('Выбрать другой объект', { tone: 'quiet', onclick: () => {
      subjectPanel.open = true;
      change.setAttribute('aria-expanded', 'true');
      syncSticky();
      const input = subjectPanel.querySelector('input[type="search"]');
      input?.focus();
    } });
    if (change) {
      change.dataset.subjectToggle = '';
      change.setAttribute('aria-controls', subjectPanel.id);
      change.setAttribute('aria-expanded', String(subjectPanel.open));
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
    scope.replaceChildren(h('strong', {}, label),
      h('div', { class: 'actions' }, change, link('Все объекты', forSubject({}), { tone: 'quiet' })), disclosure('Разделы объекта', shortcuts));
  }
  function render() {
    if (!state) return;
    const current = mode === 'calendar' ? selected : state;
    const items = current?.pages?.at(-1) || [];
    const selection = selected && h('section', { class: 'chronology-day' }, h('h3', { tabindex: '-1' }, `Выбран день ${selected.day} (${zone})`),
      button('Снять фильтр дня', { tone: 'quiet', onclick: () => { ++generation; selected = null; render(); modes.querySelector('input:checked').focus(); } }));
    count.textContent = current?.loading ? 'Загрузка событий' : current ? `${number(items.length)} на странице` : 'Выберите день';
    const note = h('p', { class: 'chronology-note' }, `Время событий · ${zone}`);
    const options = { caseId, forSubject, canReadScreenshots: session?.role === 'owner' };
    const display = !current ? null : current.error ? errorMessage(current.error)
      : current.loading ? h('p', { class: 'loading', role: 'status' }, 'Загрузка событий…')
      : mode === 'timeline' ? timelineView(items, categoryName, item => eventDescription(item, options), options) : eventsTable(items, options);
    const pager = (top = false) => current?.pages && (current.pages.length > 1 || items.length === limit) && h('div', {
      class: `fleet-pages events-pager${top ? ' is-top' : ''}` },
      button('К более новым', { symbol: 'back', disabled: current.pages.length < 2 || current.paging, onclick: () => {
        current.pages.pop(); current.atEnd = false; render(); rendered.querySelector('.events-pager button:not(:disabled)')?.focus();
      } }),
      h('span', {}, `Страница ${number(current.pages.length)}`),
      button('К более ранним', { symbol: 'arrow', disabled: items.length < limit || current.paging || current.atEnd,
        onclick: () => earlier(current, items.at(-1)?.id) }));
    if (mode === 'calendar') {
      const sample = state.pages[0];
      const calendar = calendarView({ month: state.month, range: state.range, events: sample, limited: sample.length === limit,
        activeDay: selected?.day, chooseDay, collapsible: true, collapsed: calendarCollapsed,
        onToggle: () => {
          calendarCollapsed = !calendarCollapsed;
          try { localStorage.setItem('dlp-chronology-calendar-collapsed', calendarCollapsed ? '1' : '0'); } catch { /* storage unavailable */ }
          render();
          rendered.querySelector('.calendar-view .calendar-toolbar button[aria-expanded]')?.focus();
        },
        changeMonth: month => {
          state.month = month;
          render();
          rendered.querySelector('.calendar-month').focus();
        } });
      const details = selected ? [selection, note, pager(true), display, pager()] : [h('p', { class: 'chronology-note' }, 'Выберите день для просмотра событий.')];
      rendered.replaceChildren(calendar, ...details.filter(Boolean));
    } else rendered.replaceChildren(...[note, pager(true), display, pager()].filter(Boolean));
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
          try { await loadEvents({ ...Object.fromEntries(new FormData(controls)), q: quickInput.value.trim() }); }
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
      updateFilters(filter, start, end);
      showScope(items);
      render();
      coverage?.select(state);
      related?.select(state);
      userActivity?.select(state);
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
  initial.q = quickInput.value.trim();
  initial.from = localValue('from') ? params.get('from') : '';
  initial.to = localValue('to') ? params.get('to') : '';
  await loadEvents(initial);
}

function subjectEvidence(subject) {
  const content = h('div', { class: 'stack', 'aria-live': 'polite' });
  const section = disclosure('Компьютеры, инциденты и материалы', content);
  section.open = Boolean(subject.account || subject.accountName || subject.configuredAccount);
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

function userActivityView(subject, { canReadScreenshots = false } = {}) {
  const content = h('div', { class: 'panel-body stack user-activity', 'aria-live': 'polite' });
  const section = panel('Что делал пользователь', content);
  let state;
  let revision = 0;
  return { section, select(snapshot) {
    state = snapshot;
    content.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Загрузка активности пользователя…'));
    void load(snapshot);
  } };

  async function load(snapshot) {
    const request = ++revision;
    const query = (extra) => new URLSearchParams(Object.entries({ ...subject, from: snapshot.from, to: snapshot.to, ...extra })
      .filter(([, value]) => value));
    try {
      const [applications, typed, prints, screenshots] = await Promise.all([
        api(`/events?${query({ category: 'application', limit: 1000 })}`).then(list),
        api(`/events?${query({ category: 'keyboard', limit: 50 })}`).then(list),
        api(`/events?${query({ category: 'print', limit: 100 })}`).then(list),
        api(`/events?${query({ category: 'screen', limit: 24 })}`).then(list),
      ]);
      if (request !== revision || snapshot !== state) return;
      const hosts = new Set();
      const hostOf = (item) => item.eventHostname || item.deliveryHostname || item.hostname || '';
      const rememberHost = (item) => { const value = hostOf(item); if (value) hosts.add(value); };
      const apps = new Map();
      for (const item of applications) {
        const name = String(item.context?.application || item.context?.processName || '').trim();
        if (!name) continue;
        const key = name.toLowerCase();
        if (!apps.has(key)) apps.set(key, { name, duration: 0, switches: 0, observations: 0, hosts: new Set(), lastAt: item.occurredAt || null });
        const row = apps.get(key);
        rememberHost(item);
        if (hostOf(item)) row.hosts.add(hostOf(item));
        if (item.action === 'foreground-observed') {
          row.duration += Number(item.context?.durationMs || 0) || 0;
          row.observations++;
        }
        if (item.action === 'foreground-entered') row.switches++;
        if (item.occurredAt && (!row.lastAt || Date.parse(item.occurredAt) > Date.parse(row.lastAt))) row.lastAt = item.occurredAt;
      }
      const appRows = [...apps.values()].sort((a, b) => b.duration - a.duration || b.switches - a.switches
        || a.name.localeCompare(b.name, 'ru'));
      const typedItems = typed.filter(item => typeof item.context?.keyboardText === 'string' && item.context.keyboardText);
      const printItems = prints.filter(item => item.context?.printer || item.category === 'print');
      const screenItems = screenshots.filter(item => item.context?.screenshotId);
      for (const item of [...typedItems, ...printItems, ...screenItems]) rememberHost(item);

      const blocks = [];
      blocks.push(h('p', { class: 'user-activity-summary' },
        h('strong', {}, personLabel(subject)), ` · ${date(snapshot.from)} — ${date(snapshot.to)}`,
        h('span', { class: 'subtle' }, ` · Компьютеры: ${hosts.size ? [...hosts].sort((a, b) => a.localeCompare(b, 'ru')).join(', ') : '—'}`)));
      blocks.push(h('section', { class: 'user-activity-block' }, h('h3', {}, 'Приложения'),
        appRows.length ? table('Приложения пользователя',
          ['Приложение', 'Активное время', 'Переключений', 'Компьютеры', 'Последнее'], appRows.map(row => [
            h('strong', {}, applicationLabel(row.name)), durationLabel(row.duration), number(row.switches),
            [...row.hosts].sort((a, b) => a.localeCompare(b, 'ru')).join(', ') || '—', row.lastAt ? date(row.lastAt) : '—',
          ]), 'Нет данных о приложениях.', { stacked: true, sortable: false })
          : h('p', { class: 'subtle' }, 'Событий об активных приложениях за этот период нет.')));
      if (typedItems.length) {
        blocks.push(h('section', { class: 'user-activity-block' },
          h('h3', {}, `Введённый текст · ${number(typedItems.length)}`),
          h('ol', { class: 'user-typed-list' }, typedItems.slice(0, 20).map(item => h('li', {},
            h('p', { class: 'user-event-meta' }, [
              date(item.occurredAt), hostOf(item), applicationLabel(item.context?.application), eventPerson(item),
            ].filter(Boolean).join(' · ')),
            h('pre', { class: 'ws-typed', tabindex: '0' }, item.context.keyboardText))))));
      }
      if (printItems.length) {
        blocks.push(h('section', { class: 'user-activity-block' }, h('h3', {}, 'Печать'),
          table('Печать пользователя', ['Время', 'Компьютер', 'Принтер', 'Страниц'], printItems.slice(0, 50).map(item => [
            date(item.occurredAt), hostOf(item) || '—', item.context?.printer || '—',
            item.context?.pages ? number(Number(item.context.pages)) : '—',
          ]), 'Заданий печати нет.', { stacked: true, sortable: false })));
      }
      if (screenItems.length) {
        blocks.push(h('section', { class: 'user-activity-block' },
          h('h3', {}, `Снимки экрана · ${number(screenItems.length)}`),
          canReadScreenshots
            ? h('div', { class: 'user-shot-grid' }, screenItems.slice(0, 12).map(item => {
                const src = apiPath(`/fleet/devices/${id(item.deviceId)}/screenshots/${id(item.context.screenshotId)}`);
                const caption = `${date(item.occurredAt)} · ${hostOf(item) || '—'} · ${eventPerson(item)}`;
                return h('button', { type: 'button', class: 'user-shot', title: 'Открыть снимок экрана',
                  onclick: () => openScreenshotDialog({ src, deviceId: item.deviceId, screenshotId: item.context.screenshotId,
                    deviceName: hostOf(item), userName: eventPerson(item), occurredAt: item.occurredAt }) },
                  h('img', { src, alt: caption, loading: 'lazy', decoding: 'async' }),
                  h('span', {}, caption));
              }))
            : h('p', { class: 'subtle' }, `Снимков экрана за период: ${number(screenItems.length)}. Просмотр доступен роли владельца.`)));
      }
      content.replaceChildren(...blocks);
    } catch (error) {
      if (request !== revision || snapshot !== state) return;
      content.replaceChildren(errorMessage(error),
        button('Повторить загрузку', { symbol: 'refresh', onclick: () => void load(snapshot) }));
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
    for (const key of ['account', 'configuredAccount', 'accountName']) if (snapshot.values[key]) query.set(key, snapshot.values[key]);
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
          ['Пользователь', 'Сеанс Windows', 'Объект', 'Состояние', 'Длительность'],
          list(observations).slice(0, 100).map(row => [
            (row.accountName || row.account) ? personLabel(row) : '—', mono(row.session),
            row.application ? applicationLabel(row.application) : 'Сеанс целиком',
            ({ active: 'Активность', idle: 'Простой', unknown: 'Активность не определена' })[row.activityState],
            durationLabel(row.durationMs)]), 'Измеренных интервалов для этого среза нет.', { stacked: true }),
        observations.length > 100 && h('p', { class: 'subtle' }, 'Показано 100 самых длительных строк. Сузьте период для подробностей.')].filter(Boolean));
    } catch (error) {
      if (state === snapshot) content.replaceChildren(errorMessage(error),
        button('Повторить запрос', { onclick: () => void load(snapshot) }));
    }
  }
}

const sourceLabels = {
  session: 'Сеансы Windows', focus: 'Активные приложения', 'windows-security': 'Процессы Windows Security',
  'windows-session-audit': 'Сеансы Windows Security',
  'windows-administration': 'Администрирование Windows Security',
  'windows-file-audit': 'Доступ к файлам Windows Security', 'file-ops': 'Файловые операции Windows',
  'windows-usb-audit': 'Распознавание USB-накопителей', 'usb-device': 'Съёмные носители Windows',
  'usb-control': 'Управление USB и ВНИ', 'print-spool': 'Спулер печати Windows',
  'windows-print': eventOrigins['windows-print'],
  'windows-powershell': 'Windows PowerShell', 'powershell-7': 'PowerShell 7', 'windows-events': 'Прочие события Windows',
  browser: 'Браузер', directory: 'Каталог', security: 'Журнал безопасности', exchange: 'Exchange', keycloak: 'Keycloak Admin Events',
  'document-gateway': 'Документный шлюз S3', 'postfix-milter': 'Проверка вложений Postfix',
  'windows-keyboard': 'Ввод с клавиатуры Windows', 'windows-clipboard': 'Буфер обмена Windows',
  'windows-screen': 'Снимки экрана Windows',
  'windows-ai': 'Контроль ИИ Windows',
  'windows-network': 'Сетевые соединения и DNS Windows', 'windows-mail': 'Почта Windows',
  'managed-browser': 'Управляемый браузер', etw: 'ETW-атрибуция инициатора',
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
  'clipboard-unavailable': 'Буфер обмена недоступен', 'file-scope-missing': 'Не заданы каталоги файлового мониторинга',
  'watch-unavailable': 'Наблюдение за каталогом недоступно', 'file-ops-throttled': 'Часть файловых операций пропущена',
  'print-spool-access-denied': 'Нет доступа к спулеру печати', 'print-spool-unavailable': 'Спулер печати недоступен',
  'usb-monitor-unavailable': 'Мониторинг съёмных носителей недоступен',
  'network-unavailable': 'Сетевой монитор недоступен', 'network-throttled': 'Превышен лимит событий сети',
  'mail-store-unavailable': 'Хранилище почтового клиента недоступно',
  monitor: 'Мониторинг без ограничений', blocking: 'Блокировка устройств', readonly: 'Только чтение',
  'not-registered': 'Служба не зарегистрирована', 'registration-rejected': 'Регистрация службы отклонена',
  'waiting-for-policy': 'Ожидание политики', 'service-unavailable': 'Служба управления USB недоступна',
  'stopped': 'Служба остановлена',
  'source-unavailable': 'Нет доступа к API источника', 'unsupported-records': 'Есть записи вне утверждённой схемы',
  'no-matching-events': 'Источник не нашёл записей в области сбора', 'matching-events-observed': 'Есть записи штатного аудита',
  'input-desktop-unavailable': 'Недоступен интерактивный рабочий стол', 'batch-limit': 'Слишком большой период импорта',
  'policy-rejected-events': 'Сервер отклонил часть записей', 'etw-unavailable': 'ETW-сессия недоступна',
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
  const [policyItems, presetItems] = await Promise.all([api('/policies'), api('/policies/presets').catch(() => [])]);
  const presets = list(presetItems);
  const items = list(policyItems).sort((a, b) => Number(b.version) - Number(a.version));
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
  const advancedPolicy = disclosure('Дополнительные параметры: окна, файлы, печать, снимки, клавиатура, ИИ и контакты', [
    field('Разрешённые заголовки окон', 'windowTitles', { type: 'textarea', rows: 3, value: list(current.windowTitles).join('\n'),
      hint: 'Точные пары на отдельных строках в формате имя.exe|Заголовок. Включайте только заранее известные заголовки без персональных данных.' }),
    field('Каталоги файлового аудита Windows', 'fileScopes', { type: 'textarea', rows: 3, value: list(current.fileScopes).join('\n'),
      hint: 'По одному каталогу на строку в формате код|C:\\Corporate\\Documents. Используется файловым монитором и теневыми копиями; для журнала доступа Windows нужна политика аудита и SACL каталога.' }),
    field('Разрешённые очереди печати Windows', 'printers', { type: 'textarea', rows: 3, value: list(current.printers).join('\n'),
      hint: 'Одно точное имя локальной очереди на строку. Требуется журнал PrintService/Operational.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'fileShadowCopyEnabled',
      checked: current.fileShadowCopyEnabled === true }), 'Сохранять теневые копии файлов из отслеживаемых каталогов'),
    field('Максимальный размер теневой копии, байт', 'shadowMaxBytes', { type: 'number', required: true, min: 1024,
      max: 8388608, value: current.shadowMaxBytes ?? 1048576,
      hint: 'От 1024 до 8388608 байт. Файлы больше лимита сохраняются частично с признаком усечения.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'printShadowEnabled',
      checked: current.printShadowEnabled === true }), 'Сохранять теневые копии заданий печати из спулера'),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'usbControlEnabled',
      checked: current.usbControlEnabled === true }), 'Применять режим управления USB (нужна категория «USB-накопители»)'),
    field('Режим управления USB', 'usbControlMode', { choices: { monitor: 'Мониторинг', block: 'Блокировка', readonly: 'Только чтение' },
      value: current.usbControlMode || 'monitor', hint: 'Режим действует для устройств вне белого списка и кроме исключённых пользователей.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'usbMassCopyEnabled',
      checked: current.usbMassCopyEnabled === true }), 'Фиксировать массовое копирование файлов на внешний носитель (нужна категория «USB-накопители»)'),
    field('Порог массового копирования, файлов', 'usbMassCopyFiles', { type: 'number', required: true, min: 2, max: 1000,
      value: current.usbMassCopyFiles ?? 20 }),
    field('Окно массового копирования, сек', 'usbMassCopyWindowSeconds', { type: 'number', required: true, min: 10, max: 3600,
      value: current.usbMassCopyWindowSeconds ?? 300 }),
    field('Белый список USB-устройств', 'usbAllowedDevices', { type: 'textarea', rows: 3,
      value: list(current.usbAllowedDevices).join('\n'),
      hint: 'По одному значению на строку: серийный номер, vid:VVVV:PPPP или id:префикс идентификатора устройства.' }),
    field('Разрешённые классы USB', 'usbAllowedClasses', { type: 'textarea', rows: 2,
      value: list(current.usbAllowedClasses).join('\n'),
      hint: 'flash, external-disk, cd-dvd, mtp — по одному на строку. Пустые списки устройств и классов не ограничивают белый список.' }),
    field('Исключения USB по пользователю или группе', 'usbExceptedUsers', { type: 'textarea', rows: 2,
      value: list(current.usbExceptedUsers).join('\n'),
      hint: 'SID или ДОМЕН\\пользователь; для групп указывайте SID.' }),
    field('Исключения сети по приложениям', 'networkExcludedApplications', { type: 'textarea', rows: 2,
      value: list(current.networkExcludedApplications).join('\n'),
      hint: 'По одному имени процесса на строку, например chrome.exe. Соединения и DNS-запросы этих приложений не собираются.' }),
    field('Исключения сети по доменам', 'networkExcludedDomains', { type: 'textarea', rows: 2,
      value: list(current.networkExcludedDomains).join('\n'),
      hint: 'По одному домену или суффиксу на строку. DNS-запросы к этим именам и поддоменам не собираются.' }),
    field('Лимит событий сети в минуту', 'networkMaxEventsPerMinute', { type: 'number', required: true, min: 30,
      max: 600, value: current.networkMaxEventsPerMinute ?? 300,
      hint: 'От 30 до 600. При превышении лишние сетевые события отбрасываются, статус модуля показывает ограничение.' }),
    field('Узлы веб-коммуникаций', 'webCommunicationHosts', { type: 'textarea', rows: 2,
      value: list(current.webCommunicationHosts).join('\n'),
      hint: 'По одному домену на строку. На этих узлах управляемое расширение браузера передаёт исходящие сообщения мессенджеров и имена вложений; без списка контент веб-мессенджеров не извлекается.' }),
    field('Интервал периодических снимков, сек', 'screenIntervalSeconds', { type: 'number', required: true, min: 30, max: 3600,
      value: current.screenIntervalSeconds ?? 300, hint: 'Для категории «Периодические снимки экрана»: от 30 до 3600 секунд.' }),
    field('Пауза между снимками при смене окна, сек', 'screenEventDelaySeconds', { type: 'number', required: true, min: 5, max: 3600,
      value: current.screenEventDelaySeconds ?? 60, hint: 'Ограничивает частоту снимков при смене активного окна или вкладки.' }),
    field('Качество JPEG', 'screenJpegQuality', { type: 'number', required: true, min: 40, max: 85,
      value: current.screenJpegQuality ?? 55 }),
    field('Длинная сторона снимка, пикселей', 'screenMaxSide', { type: 'number', required: true, min: 800, max: 2560,
      value: current.screenMaxSide ?? 1280 }),
    field('Длительность записи видео экрана, сек', 'videoDurationSeconds', { type: 'number', required: true, min: 3, max: 60,
      value: current.videoDurationSeconds ?? 10, hint: 'Один фрагмент видео; каждый фрагмент сохраняется отдельным событием и файлом.' }),
    field('Интервал между записями видео экрана, сек', 'videoIntervalSeconds', { type: 'number', required: true, min: 30, max: 3600,
      value: current.videoIntervalSeconds ?? 300 }),
    field('Частота кадров видео экрана, мс', 'videoFrameIntervalMs', { type: 'number', required: true, min: 200, max: 5000,
      value: current.videoFrameIntervalMs ?? 500, hint: 'Пауза между JPEG-кадрами: 200–5000 мс.' }),
    field('Качество JPEG видео экрана', 'videoJpegQuality', { type: 'number', required: true, min: 40, max: 85,
      value: current.videoJpegQuality ?? 55 }),
    field('Длинная сторона кадра видео, пикселей', 'videoMaxSide', { type: 'number', required: true, min: 800, max: 2560,
      value: current.videoMaxSide ?? 1280 }),
    field('Максимальный размер видеофрагмента, байт', 'videoMaxBytes', { type: 'number', required: true, min: 65536, max: 8388608,
      value: current.videoMaxBytes ?? 4194304 }),
    field('Область записи видео', 'videoTarget', { choices: { screen: 'Весь рабочий стол', window: 'Активное окно' },
      value: current.videoTarget || 'screen', hint: 'Индикатор записи скрывается только при включённом тихом режиме; активные модули всегда видны администратору в heartbeat и покрытии.' }),
    field('Длительность записи камеры, сек', 'cameraDurationSeconds', { type: 'number', required: true, min: 3, max: 60,
      value: current.cameraDurationSeconds ?? 10 }),
    field('Интервал между записями камеры, сек', 'cameraIntervalSeconds', { type: 'number', required: true, min: 30, max: 3600,
      value: current.cameraIntervalSeconds ?? 300 }),
    field('Частота кадров камеры, мс', 'cameraFrameIntervalMs', { type: 'number', required: true, min: 200, max: 5000,
      value: current.cameraFrameIntervalMs ?? 500 }),
    field('Качество JPEG камеры', 'cameraJpegQuality', { type: 'number', required: true, min: 40, max: 85,
      value: current.cameraJpegQuality ?? 55 }),
    field('Длинная сторона кадра камеры, пикселей', 'cameraMaxSide', { type: 'number', required: true, min: 800, max: 2560,
      value: current.cameraMaxSide ?? 1280 }),
    field('Максимальный размер фрагмента камеры, байт', 'cameraMaxBytes', { type: 'number', required: true, min: 65536, max: 8388608,
      value: current.cameraMaxBytes ?? 4194304 }),
    field('Длительность записи микрофона, сек', 'microphoneDurationSeconds', { type: 'number', required: true, min: 3, max: 60,
      value: current.microphoneDurationSeconds ?? 10 }),
    field('Интервал между записями микрофона, сек', 'microphoneIntervalSeconds', { type: 'number', required: true, min: 30, max: 3600,
      value: current.microphoneIntervalSeconds ?? 300 }),
    field('Частота дискретизации микрофона, Гц', 'microphoneSampleRate', { type: 'number', required: true, min: 8000, max: 48000,
      value: current.microphoneSampleRate ?? 16000, hint: 'PCM 16 бит, моно; файл WAV.' }),
    field('Максимальный размер записи микрофона, байт', 'microphoneMaxBytes', { type: 'number', required: true, min: 65536, max: 8388608,
      value: current.microphoneMaxBytes ?? 8388608 }),
    field('Прозрачность водяного знака', 'watermarkOpacity', { type: 'number', required: true, min: 0, max: 255,
      value: current.watermarkOpacity ?? 96, hint: '0–255. Оверлей показывается при категории «Водяные знаки» и активном разрешённом приложении.' }),
    field('Размер шрифта водяного знака', 'watermarkFontSize', { type: 'number', required: true, min: 10, max: 80,
      value: current.watermarkFontSize ?? 24 }),
    field('Угол наклона водяного знака, градусов', 'watermarkAngle', { type: 'number', required: true, min: 0, max: 90,
      value: current.watermarkAngle ?? 30 }),
    field('Период обновления водяного знака, сек', 'watermarkRefreshSeconds', { type: 'number', required: true, min: 60, max: 1800,
      value: current.watermarkRefreshSeconds ?? 60 }),
    field('Приложения ВКС, имена процессов', 'conferenceApplications', { type: 'textarea', rows: 3,
      value: (current.conferenceApplications?.length ? current.conferenceApplications : ['teams.exe','ms-teams.exe','zoom.exe','webex.exe','trueconf.exe','vkteams.exe','skype.exe']).join('\n'),
      hint: 'По одному EXE на строку; для категории «ВКС-контроль» события начала/завершения участия.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'commandLineCaptureEnabled',
      checked: current.commandLineCaptureEnabled === true }), 'Собирать командную строку процессов (4688) с редактированием секретов'),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'clipboardFilesEnabled',
      checked: current.clipboardFilesEnabled === true }), 'Передавать имена файлов из буфера обмена (нужна категория «Буфер обмена»)'),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'clipboardImagesEnabled',
      checked: current.clipboardImagesEnabled === true }), 'Передавать метаданные изображений из буфера обмена (размеры, SHA-256, без содержимого)'),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'silentModeEnabled',
      checked: current.silentModeEnabled === true }), 'Тихий режим: скрывать значок в трее, окно статуса и индикатор записи от пользователя'),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'tamperProtectionEnabled',
      checked: current.tamperProtectionEnabled === true }), 'Защита от закрытия: служба перезапускает агента в активных сеансах при завершении процесса'),
    h('p', { class: 'subtle' }, 'Оба режима не скрывают активные модули от администратора: состав сбора, версия политики и статусы источников остаются в консоли, heartbeat и аудите.'),
    field('Области файлового мониторинга Linux/macOS', 'unixPaths', { type: 'textarea', rows: 3,
      value: list(current.unixPaths).join('\n'),
      hint: 'По одной области на строку в формате id|/абсолютный/путь, например docs|/tmp/dlp-data. Действует для категории «Файлы и передача».' }),
    field('Лог-файлы Linux/macOS', 'unixLogPaths', { type: 'textarea', rows: 2,
      value: list(current.unixLogPaths).join('\n'),
      hint: 'По одному абсолютному пути на строку, например /var/log/app.log. Агент передаёт новые строки как log-changed.' }),
    field('Исключения Linux/macOS (процесс или WM_CLASS)', 'unixExcludedApplications', { type: 'textarea', rows: 2,
      value: list(current.unixExcludedApplications).join('\n'),
      hint: 'По одному имени на строку; WM_CLASS и приложения из списка не собираются Linux/macOS-агентом.' }),
    field('Приложения ввода с клавиатуры', 'keyboardApplications', { type: 'textarea', rows: 3,
      value: list(current.keyboardApplications ?? ['*']).join('\n'),
      hint: 'По одному имени EXE на строку; * разрешает все приложения. Поля ввода паролей, менеджеры паролей и экран входа не записываются всегда.' }),
    field('Исключённые приложения ввода', 'keyboardExcludedApplications', { type: 'textarea', rows: 3,
      value: list(current.keyboardExcludedApplications).join('\n'),
      hint: 'По одному имени EXE на строку. Исключённые приложения не записываются, даже если категория включена.' }),
    field('Приложения ИИ, имена процессов', 'aiClients', { type: 'textarea', rows: 3,
      value: list(current.aiControl?.clients).join('\n') || defaultAiClients.join('\n'),
      hint: 'По одному имени EXE на строку для категории «Контроль ИИ»: фокус, буфер обмена и инвентаризация. Содержимое промптов и буфера не сохраняется.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'aiDetectSecrets',
      checked: current.aiControl?.detectSecrets === true }), 'Проверять буфер обмена на форматы секретов при фокусе ИИ-клиента'),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'aiCaptureOnFocus',
      checked: current.aiControl?.captureOnFocus === true }), 'Снимать экран при переходе в ИИ-клиент (нужна категория снимков экрана)'),
    contentControl,
  ]);
  const edit = form([field('Группа назначения', 'group', { value: scope, maxlength: 80,
    hint: 'Пустое поле обновит общую политику. Группа без собственной версии наследует политику ближайшей родительской группы, затем общую.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'enabled', checked: current.enabled }), 'Сбор разрешён'),
    categoriesControl,
    field('Разрешённые приложения', 'applications', { type: 'textarea', rows: 3, value: list(current.applications).join('\n'),
      hint: 'Одно имя исполняемого файла на строку; * разрешает все приложения.' }),
    advancedPolicy,
    field('Контакт администратора', 'contact', { value: current.contact || '' }),
    field('Описание', 'description', { type: 'textarea', value: current.description || '', required: true, rows: 3, maxlength: 360 })], 'Опубликовать политику', async (data) => {
      const group = data.get('group').trim();
      await api('/policies', { method: 'POST', body: { enabled: data.has('enabled'), categories: data.getAll('category'),
        group, contentFields: data.getAll('content'),
        windowTitles: data.get('windowTitles').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        fileScopes: data.get('fileScopes').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        printers: data.get('printers').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        screenIntervalSeconds: Number(data.get('screenIntervalSeconds')),
        screenEventDelaySeconds: Number(data.get('screenEventDelaySeconds')),
        screenJpegQuality: Number(data.get('screenJpegQuality')),
        screenMaxSide: Number(data.get('screenMaxSide')),
        videoDurationSeconds: Number(data.get('videoDurationSeconds')),
        videoIntervalSeconds: Number(data.get('videoIntervalSeconds')),
        videoFrameIntervalMs: Number(data.get('videoFrameIntervalMs')),
        videoJpegQuality: Number(data.get('videoJpegQuality')),
        videoMaxSide: Number(data.get('videoMaxSide')),
        videoMaxBytes: Number(data.get('videoMaxBytes')),
        videoTarget: data.get('videoTarget'),
        cameraDurationSeconds: Number(data.get('cameraDurationSeconds')),
        cameraIntervalSeconds: Number(data.get('cameraIntervalSeconds')),
        cameraFrameIntervalMs: Number(data.get('cameraFrameIntervalMs')),
        cameraJpegQuality: Number(data.get('cameraJpegQuality')),
        cameraMaxSide: Number(data.get('cameraMaxSide')),
        cameraMaxBytes: Number(data.get('cameraMaxBytes')),
        microphoneDurationSeconds: Number(data.get('microphoneDurationSeconds')),
        microphoneIntervalSeconds: Number(data.get('microphoneIntervalSeconds')),
        microphoneSampleRate: Number(data.get('microphoneSampleRate')),
        microphoneMaxBytes: Number(data.get('microphoneMaxBytes')),
        watermarkOpacity: Number(data.get('watermarkOpacity')),
        watermarkFontSize: Number(data.get('watermarkFontSize')),
        watermarkAngle: Number(data.get('watermarkAngle')),
        watermarkRefreshSeconds: Number(data.get('watermarkRefreshSeconds')),
        conferenceApplications: data.get('conferenceApplications').split(/\r?\n/).map((value) => value.trim().toLowerCase()).filter(Boolean),
        commandLineCaptureEnabled: data.has('commandLineCaptureEnabled'),
        clipboardFilesEnabled: data.has('clipboardFilesEnabled'), clipboardImagesEnabled: data.has('clipboardImagesEnabled'),
        silentModeEnabled: data.has('silentModeEnabled'), tamperProtectionEnabled: data.has('tamperProtectionEnabled'),
        unixPaths: data.get('unixPaths').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        unixLogPaths: data.get('unixLogPaths').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        unixExcludedApplications: data.get('unixExcludedApplications').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        keyboardApplications: data.get('keyboardApplications').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        keyboardExcludedApplications: data.get('keyboardExcludedApplications').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        fileShadowCopyEnabled: data.has('fileShadowCopyEnabled'), printShadowEnabled: data.has('printShadowEnabled'),
        shadowMaxBytes: Number(data.get('shadowMaxBytes')),
        usbControlEnabled: data.has('usbControlEnabled'), usbControlMode: data.get('usbControlMode'),
        usbMassCopyEnabled: data.has('usbMassCopyEnabled'), usbMassCopyFiles: Number(data.get('usbMassCopyFiles')),
        usbMassCopyWindowSeconds: Number(data.get('usbMassCopyWindowSeconds')),
        usbAllowedDevices: data.get('usbAllowedDevices').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        usbAllowedClasses: data.get('usbAllowedClasses').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        usbExceptedUsers: data.get('usbExceptedUsers').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        networkExcludedApplications: data.get('networkExcludedApplications').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        networkExcludedDomains: data.get('networkExcludedDomains').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        networkMaxEventsPerMinute: Number(data.get('networkMaxEventsPerMinute')),
        webCommunicationHosts: data.get('webCommunicationHosts').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
        aiControl: { clients: data.get('aiClients').split(/\r?\n/).map((value) => value.trim()).filter(Boolean),
          detectSecrets: data.has('aiDetectSecrets'), captureOnFocus: data.has('aiCaptureOnFocus') },
        applications: data.get('applications').split(/\r?\n/).map((value) => value.trim()).filter(Boolean), contact: data.get('contact'), description: data.get('description') } });
      if (group !== scope) location.hash = navigate(group);
      else await refresh();
    });
  const presetControl = field('Шаблон политики', 'policyPreset', {
    choices: { '': 'Выберите готовый шаблон…', ...Object.fromEntries(presets.map(item => [item.key, item.name])) },
    hint: 'Шаблон заполнит категории и параметры. Проверьте значения и опубликуйте политику.',
  });
  const presetSelect = presetControl.querySelector('select');
  presetSelect.addEventListener('change', () => {
    const preset = presets.find(item => item.key === presetSelect.value);
    if (!preset) return;
    edit.querySelector('input[name="enabled"]').checked = preset.enabled === true;
    for (const box of edit.querySelectorAll('input[name="category"]')) {
      box.checked = list(preset.categories).includes(box.value);
    }
    edit.elements.applications.value = list(preset.applications).join('\n');
    edit.elements.keyboardApplications.value = list(preset.keyboardApplications).join('\n') || '*';
    edit.elements.keyboardExcludedApplications.value = list(preset.keyboardExcludedApplications).join('\n');
    edit.elements.screenIntervalSeconds.value = preset.screenIntervalSeconds ?? 300;
    edit.elements.screenEventDelaySeconds.value = preset.screenEventDelaySeconds ?? 60;
    edit.elements.screenJpegQuality.value = preset.screenJpegQuality ?? 55;
    edit.elements.screenMaxSide.value = preset.screenMaxSide ?? 1280;
    edit.elements.videoDurationSeconds.value = preset.videoDurationSeconds ?? 10;
    edit.elements.videoIntervalSeconds.value = preset.videoIntervalSeconds ?? 300;
    edit.elements.videoFrameIntervalMs.value = preset.videoFrameIntervalMs ?? 500;
    edit.elements.videoJpegQuality.value = preset.videoJpegQuality ?? 55;
    edit.elements.videoMaxSide.value = preset.videoMaxSide ?? 1280;
    edit.elements.videoMaxBytes.value = preset.videoMaxBytes ?? 4194304;
    edit.elements.videoTarget.value = preset.videoTarget || 'screen';
    edit.elements.cameraDurationSeconds.value = preset.cameraDurationSeconds ?? 10;
    edit.elements.cameraIntervalSeconds.value = preset.cameraIntervalSeconds ?? 300;
    edit.elements.cameraFrameIntervalMs.value = preset.cameraFrameIntervalMs ?? 500;
    edit.elements.cameraJpegQuality.value = preset.cameraJpegQuality ?? 55;
    edit.elements.cameraMaxSide.value = preset.cameraMaxSide ?? 1280;
    edit.elements.cameraMaxBytes.value = preset.cameraMaxBytes ?? 4194304;
    edit.elements.microphoneDurationSeconds.value = preset.microphoneDurationSeconds ?? 10;
    edit.elements.microphoneIntervalSeconds.value = preset.microphoneIntervalSeconds ?? 300;
    edit.elements.microphoneSampleRate.value = preset.microphoneSampleRate ?? 16000;
    edit.elements.microphoneMaxBytes.value = preset.microphoneMaxBytes ?? 8388608;
    edit.elements.unixPaths.value = list(preset.unixPaths).join('\n');
    edit.elements.unixLogPaths.value = list(preset.unixLogPaths).join('\n');
    edit.elements.unixExcludedApplications.value = list(preset.unixExcludedApplications).join('\n');
    edit.querySelector('input[name="fileShadowCopyEnabled"]').checked = preset.fileShadowCopyEnabled === true;
    edit.querySelector('input[name="printShadowEnabled"]').checked = preset.printShadowEnabled === true;
    edit.elements.shadowMaxBytes.value = preset.shadowMaxBytes ?? 1048576;
    edit.querySelector('input[name="usbControlEnabled"]').checked = preset.usbControlEnabled === true;
    edit.elements.usbControlMode.value = preset.usbControlMode || 'monitor';
    edit.elements.usbAllowedDevices.value = list(preset.usbAllowedDevices).join('\n');
    edit.elements.usbAllowedClasses.value = list(preset.usbAllowedClasses).join('\n');
    edit.elements.usbExceptedUsers.value = list(preset.usbExceptedUsers).join('\n');
    edit.elements.networkExcludedApplications.value = list(preset.networkExcludedApplications).join('\n');
    edit.elements.networkExcludedDomains.value = list(preset.networkExcludedDomains).join('\n');
    edit.elements.networkMaxEventsPerMinute.value = preset.networkMaxEventsPerMinute ?? 300;
    edit.elements.webCommunicationHosts.value = list(preset.webCommunicationHosts).join('\n');
    edit.elements.aiClients.value = list(preset.aiClients).join('\n') || defaultAiClients.join('\n');
    edit.querySelector('input[name="aiDetectSecrets"]').checked = preset.aiDetectSecrets === true;
    edit.querySelector('input[name="aiCaptureOnFocus"]').checked = preset.aiCaptureOnFocus === true;
    edit.elements.description.value = preset.description || '';
    feedback.replaceChildren(h('p', { class: 'notice success' }, `Применён шаблон «${preset.name}». Проверьте параметры перед публикацией.`));
  });
  const activeCategories = list(current.categories);
  const modulePanel = panel('Активные модули политики', h('div', { class: 'panel-body stack' },
    h('p', { class: 'subtle' }, 'Состав текущей версии политики на момент открытия страницы. Пароли, поля ввода паролей и экран входа не записываются всегда.'),
    h('div', { class: 'actions' }, Object.entries(policyCategories).map(([key, text]) =>
      pill(text, activeCategories.includes(key) ? 'good' : 'neutral'))),
    h('small', { class: 'subtle' }, `Клавиатура: приложения — ${list(current.keyboardApplications).join(', ') || '*'}`
      + `; исключено — ${list(current.keyboardExcludedApplications).join(', ') || 'нет'}.`),
    h('small', { class: 'subtle' }, 'Файловые операции и копирование на USB атрибутируются по ETW Microsoft-Windows-Kernel-File в службе DLPsimpleDeviceControl; статус «ETW-атрибуция инициатора» виден в покрытии источников.'),
    h('small', { class: 'subtle' }, 'Видео экрана, веб-камера и микрофон включаются только явными категориями. Во время записи пользователь видит индикатор «Идёт запись», а статусы модулей видео/камера/микрофон передаются в heartbeat и покрытие источников.')));
  const history = items.map((item) => [mono(item.version), groupLabel(item.group), pill(item.enabled ? 'Включён' : 'Выключен', item.enabled ? 'good' : 'neutral'),
    list(item.categories).map(categoryName).join(', ') || '—', val(item.description), item === versions.get(item.group || '') ? 'Текущая версия' : button('Вернуть', { onclick: async () => {
      if (!await confirmAction('Вернуть настройки политики?', `Версия ${item.version} станет основой действующей политики.`, 'Вернуть настройки')) return;
      try { await api(`/policies/${id(item.version)}/rollback`, { method: 'POST' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } })]);
  main.replaceChildren(title('Политики мониторинга', 'Настройте разрешённые категории и состав сбора на рабочих станциях.'), feedback,
    panel('Редактор политики', h('div', { class: 'panel-body limited stack' },
      scopeControl, presets.length > 0 && presetControl, edit), current.version !== undefined && mono(current.version)),
    modulePanel,
    panel('История изменений', table('Версии политик', ['Версия', 'Группа', 'Сбор', 'Категории', 'Описание', 'Восстановление'], history, 'Политики ещё не опубликованы.')));
}

const diagnosticWarnings = {
  diskReserve: 'Свободного места меньше резерва. Проверьте раздел данных приложения.',
  databaseLimit: 'База достигла настроенного лимита. Проверьте объём данных и срок хранения.',
  workerDelayed: 'Нет свежей отметки проверки очереди. Проверьте журнал обслуживания и состояние таймера.',
  archiveUnknown: 'Помощник не передал данные об архивах. Проверьте его версию и доступ к каталогу.',
  archiveMissing: 'В каталоге помощника нет непустых архивов DLPsimple.',
  archiveTime: 'Проверьте время последнего архива и синхронизацию часов.',
  archiveAge: 'Последний архив старше 24 часов. Проверьте расписание резервного копирования.',
  archiveLocal: 'Архивы и каталог состояния на одной файловой системе. Проверьте наличие внешней копии.',
};

function capacityText(value) {
  if (!Number.isFinite(value)) return '—';
  const unit = Math.min(4, Math.floor(Math.log(Math.max(value, 1)) / Math.log(1024)));
  return (value / 1024 ** unit).toLocaleString('ru-RU', { maximumFractionDigits: 2 }) + ' ' + ['Б', 'КиБ', 'МиБ', 'ГиБ', 'ТиБ'][unit];
}

function duration(seconds) {
  if (!Number.isFinite(seconds) || seconds < 0) return '—';
  const minutes = Math.floor(seconds / 60);
  if (!minutes) return 'Менее минуты';
  if (minutes < 60) return minutes + ' мин';
  if (minutes < 1440) return Math.floor(minutes / 60) + ' ч ' + minutes % 60 + ' мин';
  return Math.floor(minutes / 1440) + ' дн. ' + Math.floor(minutes / 60) % 24 + ' ч';
}

export async function externalMedia(main, { session, refresh }) {
  const items = list(await api('/external-media'));
  const canManage = session?.role === 'admin' || session?.role === 'owner';
  const classNames = { flash: 'USB-флешка', 'external-disk': 'Внешний диск', 'cd-dvd': 'CD/DVD', mtp: 'Смартфон (MTP)', unknown: 'Неизвестно' };
  const modeNames = { default: 'По политике', allow: 'Разрешить', readonly: 'Только чтение', block: 'Блокировать' };
  const feedback = h('div', { role: 'status' });
  const rows = items.map(item => [mono(item.volumeSerial), val(item.hardwareSerial || '—'), val(classNames[item.deviceClass] || item.deviceClass),
    val(item.volumeLabel || '—'), val(item.fileSystem || '—'), val(item.lastHostname), val(item.lastAccount),
    pill(modeNames[item.accessMode] || item.accessMode, item.accessMode === 'block' ? 'bad' : item.accessMode === 'readonly' ? 'warn' : item.accessMode === 'allow' ? 'good' : 'neutral'),
    val(item.ownerLabel || '—'), val(item.description || '—'),
    canManage ? button('Изменить', { tone: 'quiet', onclick: () => edit(item) }) : '']);
  const tableNode = table('Внешние носители', ['Серийный номер', 'Аппаратный серийный номер', 'Класс', 'Метка', 'ФС',
    'Компьютер', 'Пользователь', 'Режим', 'Ответственный', 'Описание', ''], rows, 'Внешние носители ещё не зарегистрированы.');
  if (!canManage) main.replaceChildren(title('Внешние носители (ВНИ)', 'Учёт съёмных носителей и правила доступа.'), feedback,
    panel('Учёт носителей', h('div', { class: 'panel-body table-scroll' }, tableNode)));
  else main.replaceChildren(title('Внешние носители (ВНИ)', 'Учёт съёмных носителей и правила доступа.'), feedback,
    panel('Учёт носителей', h('div', { class: 'panel-body table-scroll' }, tableNode)));

  function edit(item) {
    const dialog = h('dialog', { class: 'dialog', 'aria-label': 'Внешний носитель' });
    const close = () => { dialog.close(); dialog.remove(); };
    const owner = field('Ответственный', 'owner', { value: item.ownerLabel || '', maxlength: 160 });
    const description = field('Описание', 'description', { type: 'textarea', rows: 2, value: item.description || '', maxlength: 360 });
    const mode = field('Режим доступа', 'accessMode', { choices: modeNames, value: item.accessMode || 'default' });
    const cls = field('Классификация', 'deviceClass', { choices: classNames, value: item.deviceClass || 'unknown' });
    dialog.replaceChildren(h('div', { class: 'dialog-body' },
      h('header', {}, h('h2', {}, 'Внешний носитель'), button('Закрыть', { tone: 'quiet', onclick: close })),
      h('p', { class: 'subtle' }, `Серийный номер: ${item.volumeSerial}`),
      form([owner, description, mode, cls], 'Сохранить', async data => {
        try {
          await api(`/external-media/${id(item.id)}`, { method: 'PATCH', body: {
            ownerLabel: data.get('owner'), description: data.get('description'),
            accessMode: data.get('accessMode'), deviceClass: data.get('deviceClass') } });
          close();
          await refresh();
        } catch (error) { feedback.replaceChildren(errorMessage(error)); }
      })));
    document.body.append(dialog);
    dialog.showModal();
  }
}

export async function diagnostics(main, { refresh }) {
  const data = await api('/diagnostics');
  const maintenance = data.maintenance || {};
  const host = maintenance.host || {};
  const stats = data.databaseStats || {};
  const warnings = list(data.warnings).map(code => diagnosticWarnings[code] || 'Требуется проверка сервера.');
  const free = data.totalBytes > 0 && data.freeBytes >= 0 ? Math.round((data.freeBytes / data.totalBytes) * 100) : null;
  const worker = !maintenance.enabled ? 'Не настроен' : maintenance.recent ? 'На связи' : 'Нет свежего сигнала';
  const archiveAge = duration((Date.parse(data.utc) - Date.parse(host.newestAt)) / 1000);
  const state = data.status === 'ok' ? 'Проверки пройдены' : 'Требуется внимание';
  const metrics = [
    ['Свободно на диске', capacityText(data.freeBytes), 'Из ' + capacityText(data.totalBytes)],
    ['База данных', capacityText(data.databaseBytes), 'Подключений: ' + number(stats.connections)],
    ['Помощник', worker, 'Проверка очереди · ' + date(maintenance.checkedAt)],
    ['Возраст архива', archiveAge, host.archives == null ? 'Нет данных' : 'Файлов: ' + number(host.archives)]
  ];
  const platform = [
    ['Версия сервера', mono(data.version)], ['Коммит', mono(data.commit)],
    ['Время работы приложения', duration(data.uptimeSeconds)], ['Память процесса', capacityText(data.workingSetBytes)],
    ['Ядра CPU', number(host.cpuCount)], ['Средняя нагрузка за минуту', number(host.load1)],
    ['ОЗУ сервера', capacityText(host.memoryBytes)], ['Доступно ОЗУ', capacityText(host.availableBytes)]
  ];
  const storage = [
    ['Хранилище', data.storage === 'ok' ? 'Доступно' : 'Недоступно'],
    ['Свободно', capacityText(data.freeBytes)], ['Объём раздела', capacityText(data.totalBytes)],
    ['Резерв диска', capacityText(data.minimumFreeBytes)],
    ['Размер базы', capacityText(data.databaseBytes)], ['Лимит базы', data.maximumDatabaseBytes === 0 ? 'Не задан' : capacityText(data.maximumDatabaseBytes)],
    ['PostgreSQL', data.database === 'ok' ? 'Доступна' : 'Недоступна'], ['Подключения', number(stats.connections)],
    ['Взаимные блокировки', number(stats.deadlocks)], ['Временные файлы', number(stats.tempFiles)],
    ['Сброс статистики БД', date(stats.resetAt)]
  ];
  const backups = [
    ['Помощник', worker], ['Проверка очереди', date(maintenance.checkedAt)],
    ['Последний архив', date(host.newestAt)], ['Возраст архива', archiveAge],
    ['Количество архивов', number(host.archives)], ['Общий размер', capacityText(host.archiveBytes)],
    ['Файловая система', host.sameFilesystem == null ? '—' : host.sameFilesystem ? 'Общая с каталогом состояния' : 'Отдельная от каталога состояния']
  ];
  const stations = [
    ['Станции Windows', number(data.stations)], ['На связи', number(data.stationsOnline)],
    ['Вне сети', number(data.stations - data.stationsOnline - data.stationsPending)],
    ['Без первого сигнала', number(data.stationsPending)],
    ['Другие источники', number(data.devices - data.stations)], ['Другие источники на связи', number(data.online - data.stationsOnline)],
    ['Все регистрации', number(data.devices)], ['Всего на связи', number(data.online)], ['Событий за час', number(data.events)]
  ];
  const caveat = 'Учтены непустые архивы в каталоге помощника по времени изменения. Для проверки содержимого требуется тестовое восстановление.';
  const rows = [['Снимок', date(data.utc)], ['Состояние', state], ...warnings.map(text => ['Предупреждение', text]),
    ...platform, ...storage, ...backups, ['Архивы', caveat], ...stations];
  const meter = free !== null && h('div', { class: 'capacity' }, h('label', { for: 'disk-capacity' }, 'Свободно на разделе данных · ' + free + '%'),
    h('meter', { id: 'disk-capacity', min: 0, max: data.totalBytes, low: data.minimumFreeBytes, optimum: data.totalBytes, value: data.freeBytes }, free + '%'));
  main.replaceChildren(title('Диагностика', 'Состояние на ' + date(data.utc),
    h('div', { class: 'actions' }, reportControl('diagnostics', 'Диагностика сервера', ['Показатель', 'Значение'],
      () => rows.map(([key, value]) => [key, String(value?.textContent ?? value)])),
      link('Скачать JSON', apiPath('/diagnostics?download=true'), { symbol: 'releases', download: true }),
      button('Обновить', { symbol: 'refresh', onclick: refresh }))),
    h('dl', { class: 'metrics' }, metrics.map(([label, amount, hint]) =>
      h('div', { class: 'metric' }, h('dt', {}, label), h('dd', { class: 'break-word' }, amount, h('small', {}, hint))))),
    ...(warnings.length ? [h('section', { class: 'notice' }, h('div', { class: 'actions' }, pill(state, 'warn'),
      link('Обслуживание', '#operations', { tone: 'quiet' })), warnings.map(text => h('div', {}, text)))] : []),
    h('div', { class: 'equal-grid' },
      panel('Резервные копии', h('div', { class: 'panel-body stack' }, listDetails(backups), h('small', {}, caveat)),
        link('Обслуживание', '#operations', { tone: 'quiet' })),
      panel('Диск и PostgreSQL', h('div', { class: 'panel-body' }, meter, listDetails(storage))),
      panel('Приложение и сервер', h('div', { class: 'panel-body' }, listDetails(platform))),
      panel('Станции и источники', h('div', { class: 'panel-body stack' }, listDetails(stations),
        h('small', {}, 'На связи — за последние три минуты. Отозванные регистрации исключены.')),
        link('Устройства', '#devices', { tone: 'quiet' }))));
}

export async function audits(main, { refresh }) {
  const query = new URLSearchParams(location.hash.split('?')[1] || '');
  const pageSize = 50;
  query.set('limit', pageSize + 1);
  const rows = list(await api(`/audit?${query}`));
  const items = rows.slice(0, pageSize);
  const names = {
    view_summary: 'Просмотр сводки', request_summary: 'Запрос сводного отчёта', request_admin_report: 'Запрос HTML-отчёта', login_failed: 'Отказ во входе', login_directory: 'Вход через каталог', export_diagnostics: 'Экспорт диагностики',
    setup: 'Первичная настройка', login: 'Вход', logout: 'Выход', create_user: 'Создание учётной записи',
    disable_user: 'Отключение учётной записи', update_user: 'Изменение полномочий', create_case: 'Создание расследования', view_case: 'Просмотр расследования',
    update_case: 'Изменение расследования', export_case: 'Экспорт расследования', add_case_member: 'Выдача доступа к делу',
    remove_case_member: 'Отзыв доступа к делу', create_case_comment: 'Запись по делу', link_event: 'Привязка события',
    upload_material: 'Загрузка материала', view_material: 'Просмотр материала', view_screenshot: 'Просмотр снимка экрана',
    download_client: 'Скачивание пакета клиента', create_agent_package: 'Формирование пакета агента',
    download_client_kit: 'Скачивание пакета агента', download_client_update: 'Автоматическое обновление клиента',
    create_audit_source: 'Создание источника аудита', revoke_device: 'Отзыв устройства или источника', enroll: 'Регистрация устройства',
    issue_enrollment: 'Выпуск ключа регистрации', assign_device_group: 'Изменение группы устройства',
    create_content_rule: 'Создание правила', disable_content_rule: 'Отключение правила',
    view_timeline: 'Просмотр хронологии', view_activity: 'Просмотр активности', view_audit: 'Просмотр аудита',
    view_directory_snapshot: 'Просмотр снимка каталога', view_related_investigations: 'Просмотр связанных расследований',
    view_source_coverage: 'Просмотр покрытия источников', view_workstation_inventory: 'Просмотр инвентаря компьютера',
    view_incidents: 'Просмотр инцидентов', update_incident: 'Изменение инцидента', update_settings: 'Изменение настроек', check_origin: 'Проверка адреса сервера',
    configure_keyboard_policy: 'Настройка политики ввода с клавиатуры', update_external_media: 'Изменение внешнего носителя', view_shadow_copy: 'Просмотр теневой копии', file_shadow_copy: 'Сохранение теневой копии файла', print_shadow_copy: 'Сохранение теневой копии печати', create_api_key: 'Создание ключа API', revoke_api_key: 'Отзыв ключа API', api_access: 'Доступ к публичному API', retry_webhook_delivery: 'Повтор доставки Webhook', save_retention_rule: 'Сохранение правила хранения', remove_retention_rule: 'Удаление правила хранения', bulk_status_incidents: 'Массовое изменение инцидентов', archive_incident: 'Архивирование инцидента', restore_incident: 'Восстановление инцидента', create_report_definition: 'Создание отчёта', update_report_definition: 'Изменение отчёта', remove_report_definition: 'Удаление отчёта', send_saved_report: 'Отправка отчёта', run_report_definition: 'Запуск отчёта', read_notification: 'Прочтение уведомления', read_all_notifications: 'Прочтение уведомлений',
    write_policy: 'Публикация политики', rollback_policy: 'Возврат политики', retention_delete_events: 'Удаление событий по сроку хранения',
    retention_delete_ai: 'Удаление событий контроля ИИ по сроку', retention_delete_ai_inventory: 'Удаление ИИ-инвентаря по сроку',
    queue_backup: 'Запуск резервного копирования', queue_update: 'Запуск обновления', queue_rollback: 'Запуск отката',
    queue_import_client_package: 'Постановка импорта пакета Windows', queue_install_windows: 'Постановка установки агента',
    queue_uninstall_windows: 'Постановка удаления агента',
    queue_verify_backup: 'Проверка резервной копии', queue_rotate_backups: 'Ротация резервных копий',
    queue_database_maintenance: 'Обслуживание базы данных', save_backup_settings: 'Сохранение расписания резервных копий',
    create_share: 'Создание внешнего тома', update_share: 'Изменение внешнего тома', remove_share: 'Удаление внешнего тома',
    queue_mount_share: 'Подключение внешнего тома', queue_unmount_share: 'Отключение внешнего тома',
    cancel_scheduled_update: 'Отмена обновления', schedule_update: 'Обновление по расписанию',
    schedule_windows_rollout: 'Назначение пакета Windows', stop_windows_rollout: 'Остановка развёртывания Windows',
    rotate_windows_deployment_key: 'Выдача ключа обновления Windows', view_software_inventory: 'Просмотр приложений Windows',
    view_hardware_inventory: 'Просмотр оборудования Windows', retention_delete_hardware: 'Удаление устаревших снимков оборудования',
    delete_device: 'Удаление компьютера', delete_screenshot: 'Удаление снимка экрана',
    delete_device_screenshots: 'Очистка снимков компьютера', view_device_screenshots: 'Просмотр списка снимков экрана',
    retention_delete_screenshots: 'Удаление снимков экрана по сроку хранения',
    view_recording: 'Просмотр видеозаписи или аудиозаписи', view_device_recordings: 'Просмотр списка записей компьютера',
    delete_recording: 'Удаление записи', delete_device_recordings: 'Очистка записей компьютера',
    retention_delete_recordings: 'Удаление записей по сроку хранения',
    save_remote_install_account: 'Сохранение учётной записи удалённой установки',
    remove_remote_install_account: 'Удаление учётной записи удалённой установки',
    update_fleet_group: 'Изменение структуры групп', schedule_windows_pilot: 'Назначение пилота Windows',
    approve_windows_main: 'Подтверждение основной группы Windows',
    retention_delete_software: 'Очистка сведений о приложениях',
    create_integration: 'Добавление интеграции', remove_integration: 'Удаление интеграции', test_integration: 'Проверка интеграции',
    create_file_store: 'Добавление файлового хранилища', update_file_store: 'Изменение файлового хранилища',
    remove_file_store: 'Удаление файлового хранилища', check_file_store: 'Проверка файлового хранилища',
    assign_file_store: 'Назначение файлового хранилища', move_case_material: 'Перенос материала',
    clean_case_material_sources: 'Очистка исходных копий материалов',
    export_configuration: 'Экспорт конфигурации', import_configuration: 'Импорт конфигурации',
    analyze_case_material: 'Анализ материала ИИ', material_analysis: 'Анализ материала',
    authorize_app_image: 'Разрешение снимка из приложения', receive_app_image: 'Получение снимка из приложения',
    map_directory_group: 'Сопоставление группы каталога', start_directory_sync: 'Запуск синхронизации каталога',
    set_directory_trust: 'Настройка доверия каталога', search_directory: 'Поиск в каталоге',
    search_timeline_subjects: 'Поиск объектов хронологии', clear_browser_binding: 'Снятие привязки браузера',
    set_browser_binding: 'Привязка браузера к компьютеру', check_server_release: 'Проверка выпусков сервера',
  };
  const selected = query.get('action');
  const choices = { '': 'Все действия', ...names };
  if (selected && !Object.hasOwn(choices, selected)) choices[selected] = selected;
  const filters = form([h('div', { class: 'filter-grid' },
    field('Точное имя исполнителя', 'actor', { maxlength: 160, value: query.get('actor'), placeholder: 'Имя учётной записи' }),
    field('Действие', 'action', { choices, value: selected }),
    field('Исполнитель или объект', 'q', { type: 'search', maxlength: 160, value: query.get('q'), placeholder: 'Часть строки' }),
    ...['from', 'to'].map(key => field(key === 'from' ? 'С' : 'До (не включая)', key,
      { type: 'datetime-local', value: query.has(key) ? inputTime(query.get(key)) : '' }))),
    h('small', {}, 'Время браузера · ' + Intl.DateTimeFormat().resolvedOptions().timeZone)],
  'Найти записи', async values => {
    const params = new URLSearchParams([...values].filter(([, value]) => value.trim()));
    for (const key of ['from', 'to']) {
      if (params.has(key)) params.set(key, new Date(params.get(key)).toISOString());
    }
    if (params.has('from') && params.has('to') && params.get('from') >= params.get('to'))
      throw new Error('Конец периода должен быть позже начала.');
    change(params);
  }, { compact: true });
  filters.querySelector('.form-actions').append(link('Сбросить', '#audit', { tone: 'quiet' }));
  const pager = h('div', { class: 'fleet-pages' }, query.has('before') && button('К новым записям', { onclick: () => {
    query.delete('before');
    change(query);
  } }), rows.length > pageSize && button('Ранние записи', { symbol: 'arrow', onclick: () => {
    query.set('before', items.at(-1).id);
    change(query);
  } }));
  main.replaceChildren(title('Аудит действий', 'Кто входил в консоль, менял настройки, открывал дела и выносил материалы.', button('Обновить', { symbol: 'refresh', onclick: refresh })),
    panel('Журнал', [h('div', { class: 'panel-body' }, filters), table('Журнал аудита', ['Время', 'Исполнитель', 'Действие', 'Объект'], items.map((item) => [date(item.occurredAt),
      h('span', { class: 'break-word' }, val(item.actor)), h('span', { title: item.action },
        Object.hasOwn(names, item.action) ? names[item.action] : val(item.action)), h('span', { class: 'break-word' }, val(item.target))]),
    'Записей по этим условиям нет.', { stacked: true, report: 'audit', columns: [0,1,2,3] }), pager.children.length > 0 && pager]));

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
    const passForm = form([field('Пропуск СКУД', 'passNumber', { value: item.passNumber || '', maxlength: 64,
      placeholder: 'CARD-1001', hint: 'Номер карты/пропуска для импорта проходов СКУД.' })],
      'Сохранить пропуск', async (values) => {
        await update(item, { passNumber: values.get('passNumber').trim() });
      }, { compact: true });
    const changeRole = !item.directory && form([field('Роль', 'role', { choices: { analyst: roleNames.analyst, admin: roleNames.admin }, value: item.role })],
      'Сохранить роль', async (values, message) => {
        const role = values.get('role');
        if (role === item.role) { message.textContent = 'Эта роль уже назначена.'; return; }
        if (!await confirmAction('Изменить роль?', `Назначить «${roleNames[role]}» пользователю ${item.username}. Действующие сеансы будут завершены.`, 'Изменить роль')) return;
        await update(item, { role });
      }, { compact: true });
    const action = item.active ? 'Отключить доступ' : 'Включить доступ';
    return disclosure('Управление', [passForm, changeRole, button(action, { tone: item.active ? 'danger-text' : undefined, onclick: async () => {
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
      h('div', {}, h('strong', {}, item.username), item.passNumber ? h('small', {}, `Пропуск: ${item.passNumber}`) : null),
      item.directory ? 'Каталог и TOTP' : 'Локальный пароль и TOTP',
      item.directory ? 'По группе каталога' : roleNames[item.role] || val(item.role),
      pill(item.active ? 'Активна' : 'Отключена', item.active ? 'good' : 'warn'), accountControls(item),
    ]), 'На сервере нет учётных записей.', { report: 'users', columns: [0,1,2,3] })));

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
  const originField = field('Основной адрес сервера', 'publicOrigin', { type: 'url', required: true,
    value: data.publicOrigin || '', placeholder: 'https://dlp.example.org',
    hint: 'Укажите HTTPS-адрес, включая порт при необходимости. Проверка выполняется с сервера и не меняет DNS или настройки прокси.' });
  const input = originField.querySelector('input');
  const savedAddress = h('span', {}, data.publicOrigin || 'Не задан');
  const useBrowser = location.protocol === 'https:' && button('Подставить адрес браузера', { tone: 'quiet', onclick: () => {
    input.value = location.origin;
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.focus();
  } });
  const originResult = h('div', { role: 'status', class: 'stack text-block' });
  const repeat = h('input', { type: 'checkbox' });
  const checkOrigin = button('Проверить адрес', { symbol: 'check', onclick: () => probe() });
  let timer, revision = 0;
  function resetProbe() {
    revision++;
    clearTimeout(timer);
    repeat.checked = false;
    originResult.replaceChildren();
  }
  input.addEventListener('input', resetProbe);
  repeat.addEventListener('change', () => {
    clearTimeout(timer);
    if (repeat.checked) probe();
  });
  function schedule() {
    clearTimeout(timer);
    if (repeat.checked && input.isConnected) timer = setTimeout(() => {
      if (!input.isConnected) return;
      if (document.hidden) schedule();
      else probe();
    }, 60000);
  }
  async function probe(browser = false) {
    if (checkOrigin.disabled) return;
    if (!browser && !input.reportValidity()) { resetProbe(); return; }
    clearTimeout(timer);
    const current = revision;
    checkOrigin.disabled = true;
    originResult.textContent = 'Проверяем адрес…';
    try {
      const result = await api('/settings/origin-check', { method: 'POST', body: { publicOrigin: browser ? location.origin : input.value.trim() } });
      if (current !== revision) return;
      const timing = result.checkedAt ? ' · ' + date(result.checkedAt) + ' · ' + result.elapsedMs + ' мс' : '';
      const cert = result.certificate;
      originResult.replaceChildren(h('div', { class: 'notice ' + (result.status === 'ok' ? 'success' : 'error') },
        result.message, h('div', { class: 'break-word' }, result.origin + timing)),
        listDetails([['Адрес экземпляра', result.instanceOrigin || 'Не задан'],
          ['DNS с сервера', list(result.addresses).join(', ') || 'Нет данных']]));
      if (browser && result.origin !== result.savedOrigin && result.status === 'ok')
        originResult.append(h('p', { class: 'notice' }, 'Адрес входа отличается от сохранённого. Проверьте принадлежность адреса этому серверу перед сохранением.'));
      const reportRows = [
        ['Адрес браузера', location.origin], ['Сохранено на момент проверки', result.savedOrigin || 'Не задан'],
        ['Адрес экземпляра', result.instanceOrigin || 'Не задан'], ['Проверенный адрес', result.origin], ['DNS с сервера', list(result.addresses).join(', ') || 'Нет данных'],
        ['Время проверки', date(result.checkedAt)], ['Ответ', result.message], ['Длительность', result.elapsedMs + ' мс']
      ];
      if (cert) {
        const trust = cert.trusted ? 'Сертификат проверен' : 'Сертификат не прошёл проверку';
        const certificateRows = [
          ['Имя сертификата', cert.name], ['Издатель', cert.issuer],
          ['Действует с', date(cert.validFrom)], ['Действует до', date(cert.validTo)], ['SHA-256', cert.sha256]
        ];
        originResult.append(pill(trust, cert.trusted ? 'good' : 'bad'), listDetails(certificateRows));
        reportRows.push(['Доверие', trust], ...certificateRows);
        const days = Math.ceil((Date.parse(cert.validTo) - Date.parse(result.checkedAt)) / 86400000);
        if (cert.trusted && days <= 30)
          originResult.append(pill('До окончания срока осталось дней: ' + days, 'warn'));
      }
      originResult.append(reportControl('settings', 'Проверка HTTPS и сертификата',
        ['Параметр', 'Результат'], () => reportRows));
    } catch (error) {
      if (current === revision) {
        repeat.checked = false;
        originResult.replaceChildren(errorMessage(error));
      }
    } finally {
      checkOrigin.disabled = false;
      schedule();
    }
  }
  originField.append(listDetails([['Адрес браузера', location.origin], ['Сохранено', savedAddress]]),
    h('div', { class: 'actions' }, checkOrigin, useBrowser,
    h('label', { class: 'checkbox' }, repeat, 'Каждую минуту, пока открыта вкладка')), originResult);
  const general = form([
    field('Организация', 'organization', { required: true, value: data.organization || '', maxlength: 120 }),
    field('Часовой пояс сервера', 'timezone', { required: true, value: data.timezone || '', placeholder: 'Europe/Moscow', maxlength: 100 }),
    field('Срок хранения событий, дней', 'retentionDays', { type: 'number', required: true, min: 1, max: 3650, value: data.retentionDays }),
    field('Срок хранения снимков экрана, дней', 'screenshotRetentionDays', { type: 'number', required: true, min: 1, max: 3650,
      value: data.screenshotRetentionDays ?? 14, hint: 'Снимки, привязанные к расследованиям, не удаляются автоматически.' }),
    field('Срок хранения данных контроля ИИ, дней', 'aiRetentionDays', { type: 'number', required: true, min: 1, max: 3650,
      value: data.aiRetentionDays ?? 30, hint: 'События контроля ИИ и ИИ-инвентарь. Связанные с расследованиями события не удаляются.' }),
    field('Срок хранения видео, камеры и микрофона, дней', 'recordingRetentionDays', { type: 'number', required: true, min: 1, max: 3650,
      value: data.recordingRetentionDays ?? 7, hint: 'Файлы записей и их события. Записи в расследованиях и открытых инцидентах не удаляются автоматически.' }),
    h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'apiEnabled', checked: data.apiEnabled === true }),
      'Разрешить публичный API (по умолчанию выключен)'),
    originField,
  ], 'Сохранить настройки', async (values, message) => {
    const body = Object.fromEntries(values);
    body.retentionDays = Number(body.retentionDays);
    body.screenshotRetentionDays = Number(body.screenshotRetentionDays);
    body.aiRetentionDays = Number(body.aiRetentionDays);
    body.recordingRetentionDays = Number(body.recordingRetentionDays);
    body.apiEnabled = values.has('apiEnabled');
    const updated = await api('/settings', { method: 'PATCH', body });
    savedAddress.textContent = updated.publicOrigin;
    message.replaceChildren(h('p', { class: 'notice success' }, 'Настройки сохранены.'));
  });
  general.addEventListener('input', event => {
    if (event.target !== repeat) general.querySelector('.form-message').replaceChildren();
  });
  const storage = session.role === 'owner' ? [link('Файловые хранилища', '#file-stores', { tone: 'quiet' })] : [];
  main.replaceChildren(title('Настройки системы', 'Идентификация организации, адрес сервера и сроки хранения.', ...storage),
    panel('Общие настройки', h('div', { class: 'panel-body limited' }, general)),
    session.role === 'owner' && configuration(general, refresh, savedAddress));
  if (location.protocol === 'https:') void probe(true);
}

function configuration(general, refresh, savedAddress) {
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
      const apiBox = general.querySelector('input[name="apiEnabled"]');
      if (apiBox) apiBox.checked = current.apiEnabled === true;
      savedAddress.textContent = current.publicOrigin || 'Не задан';
      general.elements.namedItem('publicOrigin').dispatchEvent(new Event('input', { bubbles: true }));
    } catch (error) {
      general.querySelector('.form-actions button').disabled = true;
      message.append(errorMessage(error), button('Обновить настройки', { symbol: 'refresh', onclick: refresh }));
    }
  });
  return panel('Зашифрованная конфигурация', h('div', { class: 'panel-body stack' },
    h('p', { class: 'text-block' }, 'Архив содержит настройки организации и действующие политики. Храните его отдельно от парольной фразы.'),
    disclosure('Экспорт конфигурации', exportForm), disclosure('Импорт конфигурации', importForm)));
}

export async function eventShards(main, { refresh }) {
  const data = await api('/event-shards');
  const feedback = h('div', { role: 'status' });
  const buildForm = form([field('Месяц', 'month', { required: true, maxlength: 7, pattern: '[0-9]{4}-(0[1-9]|1[0-2])',
    value: new Date().toISOString().slice(0, 7),
    hint: 'Формат ГГГГ-ММ (UTC). Шард — месячная агрегатная таблица для аналитики; исходные события в events не изменяются.' })],
  'Построить шард', async values => {
    feedback.replaceChildren();
    try {
      await api('/event-shards', { method: 'POST', body: { month: values.get('month').trim() } });
      await refresh();
    } catch (error) { feedback.replaceChildren(errorMessage(error)); }
  });
  const rows = list(data.months).map(item => [mono(item.month), item.rawRows, bytes(item.rawBytes),
    item.shard ? mono(item.shard.table) : '—', item.shard ? item.shard.rows : '—',
    item.shard ? bytes(item.shard.sizeBytes) : '—', item.shard ? date(item.shard.createdAt) : '—',
    item.shard ? button('Удалить шард', { tone: 'danger-text', onclick: async event => {
      const control = event.currentTarget;
      control.disabled = true;
      try {
        if (await confirmAction('Удалить шард?', `Таблица ${item.shard.table} будет удалена. Исходные события остаются в events.`, 'Удалить')) {
          await api(`/event-shards/${id(item.month)}`, { method: 'DELETE' });
          await refresh();
        }
      } catch (error) { feedback.replaceChildren(errorMessage(error)); }
      finally { control.disabled = false; }
    } }) : '—']);
  main.replaceChildren(title('Шарды событий', 'Месячные агрегатные таблицы для гибридной аналитики и их удаление.',
    button('Обновить', { symbol: 'refresh', onclick: refresh })), feedback,
    panel('Построить месячный шард', h('div', { class: 'panel-body stack' }, buildForm)),
    panel('Месяцы и шарды', table('Шарды событий',
      ['Месяц', 'Исходные события', 'Оценка объёма', 'Шард', 'Строк в шарде', 'Размер шарда', 'Построен', 'Действие'],
      rows, 'Событий и шардов пока нет. Сначала постройте шард за месяц с событиями.', { stacked: true })));
}

export async function skud(main, { refresh }) {
  const data = await api('/skud/events');
  const feedback = h('div', { role: 'status' });
  const summary = h('p', { class: 'subtle' });
  const output = h('div');
  const contentField = field('CSV-текст', 'content', { type: 'textarea', rows: 6, maxlength: 262144, required: true,
    placeholder: 'timestamp,turnstile,card\n2026-12-19T08:00:00Z,КПП-1,CARD-1001',
    hint: 'UTF-8, колонки timestamp (ISO 8601), turnstile, card; заголовок необязателен, до 1000 строк и 256 КиБ.' });
  const area = contentField.querySelector('textarea');
  const fileInput = h('input', { type: 'file', id: 'skud-file', accept: '.csv,text/csv' });
  fileInput.addEventListener('change', async () => {
    const file = fileInput.files?.[0];
    if (!file) return;
    if (file.size > 300 * 1024) {
      feedback.replaceChildren(h('p', { class: 'notice error' }, 'Файл больше 256 КиБ — разделите CSV на части.'));
      fileInput.value = '';
      return;
    }
    area.value = await file.text();
  });
  const importForm = form([
    h('div', { class: 'field' }, h('label', { for: 'skud-file' }, 'Файл CSV (UTF-8)'), fileInput,
      h('small', {}, 'При выборе файла текст подставится в поле ниже.')),
    contentField,
  ], 'Импортировать проходы', async values => {
    try {
      const result = await api('/skud/import', { method: 'POST', body: { content: values.get('content') } });
      feedback.replaceChildren(h('p', { class: 'notice success' },
        `Обработано строк: ${result.rows}; импортировано ${result.imported}, дубликатов ${result.duplicates}, сопоставлено ${result.matched}.`));
      area.value = '';
      fileInput.value = '';
      render(await api('/skud/events'));
    } catch (error) { feedback.replaceChildren(errorMessage(error)); }
  });
  const searchForm = form([field('Поиск', 'q', { type: 'search', maxlength: 120,
    placeholder: 'Турникет, карта или пользователь' })], 'Найти', async values => {
    try {
      const q = values.get('q').trim();
      render(await api(`/skud/events${q ? `?q=${encodeURIComponent(q)}` : ''}`));
    } catch (error) { feedback.replaceChildren(errorMessage(error)); }
  }, { compact: true });
  function render(result) {
    const items = list(result.items);
    summary.textContent = `Всего проходов: ${result.total}, сопоставлено с пользователями: ${result.matched}.`;
    output.replaceChildren(table('Проходы СКУД',
      ['Время', 'Турникет', 'Карта', 'Пользователь', 'Импортировал'], items.map(item => [
        date(item.occurredAt), mono(item.turnstile), mono(item.card),
        item.accountName ? h('strong', {}, item.accountName) : pill('Не сопоставлено', 'warn'),
        h('span', {}, item.importedBy, h('small', {}, ` · ${date(item.createdAt)}`)),
      ]), 'Проходов пока нет. Импортируйте CSV с колонками timestamp,turnstile,card.', { stacked: true }));
  }
  render(data);
  main.replaceChildren(title('СКУД', 'Импорт проходов из CSV и сопоставление карт с пропусками пользователей.'), feedback,
    panel('Импорт проходов', h('div', { class: 'panel-body stack' }, importForm)),
    panel('Журнал проходов', h('div', { class: 'panel-body stack' }, summary, searchForm, output)));
}

export async function operations(main) {
  let [snapshot, database, sharesResponse] = await Promise.all([api('/operations'), api('/database'), api('/shares')]);
  const shares = list(sharesResponse.items);
  let loading = false;
  const operationNames = { backup: 'Резервная копия', update: 'Обновление', rollback: 'Откат',
    install_windows: 'Удалённая установка', uninstall_windows: 'Удалённое удаление агента',
    verify_backup: 'Проверка резервной копии', rotate_backups: 'Ротация резервных копий',
    database_maintenance: 'Обслуживание базы данных', mount_share: 'Подключение внешнего тома',
    unmount_share: 'Отключение внешнего тома' };
  const states = { scheduled: ['Запланировано', 'info'], queued: ['В очереди', 'neutral'], running: ['Выполняется', 'info'],
    succeeded: ['Готово', 'good'], completed: ['Готово', 'good'], failed: ['Ошибка', 'bad'], cancelled: ['Отменено', 'warn'],
    cancellationRequested: ['Запрошена отмена', 'warn'] };
  const stages = { verifying: 'Проверка комплекта', backup: 'Резервное копирование', restoring: 'Восстановление тестовой копии',
    starting: 'Запуск и проверка версии', publishing: 'Переключение сервера', rollback: 'Откат сервера', recovering: 'Восстановление после сбоя',
    validation: 'Проверка задания', completed: 'Завершено', cancelled: 'Отменено',
    mounting: 'Подключение внешнего тома', database: 'Обслуживание базы данных', rotating: 'Ротация резервных копий',
    verifying_backup: 'Проверка резервной копии' };
  const feedback = h('div', { role: 'status' });
  const connection = h('div', { role: 'status' });
  const history = h('div');
  const lastError = h('div', { role: 'status' });
  const dbPanels = h('div', { class: 'stack' });
  const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
  let operationVisible = 20;
  const operationFilter = { type: '', status: '' };
  const operationTypeField = field('Тип операции', 'operationType', { choices: { '': 'Все типы', ...operationNames } });
  const operationStatusField = field('Статус операции', 'operationStatus', {
    choices: { '': 'Все статусы', ...Object.fromEntries(Object.entries(states).map(([key, value]) => [key, value[0]])) } });
  operationTypeField.querySelector('select').addEventListener('change', event => {
    operationFilter.type = event.target.value;
    operationVisible = 20;
    draw();
  });
  operationStatusField.querySelector('select').addEventListener('change', event => {
    operationFilter.status = event.target.value;
    operationVisible = 20;
    draw();
  });
  const operationFilters = h('div', { class: 'panel-body operations-filter' },
    h('div', { class: 'filter-grid' }, operationTypeField, operationStatusField));
  const updateForm = form([field('Тег релиза', 'releaseId', { required: true, maxlength: 30, placeholder: 'v0.1.1' }),
    field('Начало обновления', 'scheduledAt', { type: 'datetime-local',
      hint: `Время браузера (${timeZone}). Оставьте поле пустым для запуска сейчас.` })], 'Подтвердить обновление', async values => {
    const selected = values.get('scheduledAt');
    const dateTime = selected ? new Date(selected) : null;
    if (dateTime && (!Number.isFinite(dateTime.valueOf()) || dateTime <= new Date())) throw new Error('Выберите будущие дату и время.');
    await submit('update', values.get('releaseId').trim(), dateTime?.toISOString());
  });
  const updatePanel = disclosure('По расписанию или по тегу', [h('p', { class: 'text-block' },
    'Для запуска по расписанию оператор Linux заранее проверяет и размещает подписанный комплект выбранного тега. Перед началом сервер повторяет проверку.'), updateForm]);
  const available = h('div', { class: 'stack', 'aria-live': 'polite' });
  const status = h('div', { class: 'stack', role: 'status' });
  const busy = () => list(snapshot.items).find(item => ['queued', 'running'].includes(item.status));
  const catalog = button('Проверить обновления', { symbol: 'refresh', onclick: loadCatalog });
  async function loadCatalog() {
    if (catalog.disabled) return;
    catalog.disabled = true;
    available.replaceChildren(h('p', { class: 'subtle' }, 'Проверяем каталог выпусков…'));
    try {
      const current = await api('/server-releases');
      const releases = list(current.releases);
      const next = releases.find(r => r.upgrade && !r.prerelease) || releases.find(r => r.upgrade);
      const install = release => button('Обновить до ' + release.tag, { tone: 'primary', onclick: async event => {
        const control = event.currentTarget;
        control.disabled = true;
        try {
          if (busy()) throw new Error('Дождитесь завершения текущей операции.');
          await submit('update', release.tag, null, release);
        } catch (error) { feedback.replaceChildren(errorMessage(error)); }
        finally { control.disabled = false; }
      } });
      available.replaceChildren(h('div', { class: 'stack' }, h('div', { class: 'actions' },
        pill(next ? (next.prerelease ? 'Есть тестовый выпуск' : 'Есть обновление') :
          releases.length ? 'Новых версий нет' : 'Каталог пуст', next ? 'info' : releases.length ? 'good' : 'warn'),
        next && snapshot.enabled && install(next), h('small', {}, 'Проверено ' + date(current.checkedAt))),
        next && disclosure('Изменения в ' + next.tag, h('p', { class: 'text-block' }, next.notes || 'Описание отсутствует.')),
        releases.length > 0 && disclosure('Все выпуски', table('Выпуски на GitHub', ['Тег', 'Канал', 'Выпущен', 'Примечания', 'Действие'],
          releases.map(r => [mono(r.tag), r.prerelease ? 'Тестовый' : 'Основной', date(r.publishedAt),
            disclosure('Изменения', h('p', { class: 'text-block' }, r.notes || 'Описание отсутствует.')),
            snapshot.enabled && r.upgrade ? install(r) : '—']), 'Выпусков нет.'))));
    } catch (error) { available.replaceChildren(errorMessage(error)); }
    finally { catalog.disabled = false; }
  }
  const controls = panel('Управление сервером', h('div', { class: 'panel-body stack' }, h('div', { class: 'actions' },
    runButton('Откатить версию', 'rollback', { tone: 'danger-text' })),
    h('p', { class: 'subtle' }, 'Резервная копия и расписание авторотации запускаются в панели «Резервные копии и авторотация» ниже.'),
    updatePanel));

  function drawDatabase() {
    const info = database.info || {};
    const tables = list(info.tables);
    const backups = database.backups || {};
    const items = list(backups.items);
    const settings = database.settings || {};
    const backupState = (status) => states[status]?.[0] || status || '—';
    const shareChoices = { '': 'Только локальный архив помощника',
      ...Object.fromEntries(shares.map(share => [share.id, `${share.name}${share.state === 'attached' ? '' : ' (не подключён)'}`])) };
    dbPanels.replaceChildren(
      panel('База данных PostgreSQL', h('div', { class: 'panel-body stack' },
        listDetails([
          ['Размер базы', capacityText(info.sizeBytes)],
          ['Подключений', number(info.connections)],
          ['Взаимные блокировки', number(info.deadlocks)],
          ['Временные файлы', number(info.tempFiles)],
          ['Сброс статистики', date(info.resetAt)]
        ]),
        h('div', { class: 'actions' },
          button('ANALYZE', { symbol: 'check', onclick: () => void submitAction('database_maintenance', null, null, null, { maintenanceAction: 'analyze' }) }),
          button('VACUUM (ANALYZE)', { tone: 'quiet', onclick: () => void submitAction('database_maintenance', null, null, null, { maintenanceAction: 'vacuum' }) })),
        h('p', { class: 'subtle' }, 'ANALYZE обновляет статистику планировщика; VACUUM (ANALYZE) дополнительно очищает мёртвые строки. Данные не удаляются.'),
        table('Крупнейшие таблицы', ['Таблица', 'Размер', 'Строк (оценка)'],
          tables.map(t => [mono(t.name), capacityText(t.sizeBytes), number(t.rows)]),
          'Статистика таблиц недоступна.', { sortable: false }))),
      panel('Резервные копии и авторотация', h('div', { class: 'panel-body stack' },
        h('p', { class: 'text-block' }, 'Архив шифруется локально и содержит базу, том приложения и ключ. При включённом расписании сервер ставит задание в очередь автоматически; после каждой новой копии архивы сверх числа «Хранить копий» удаляются.'),
        listDetails([
          ['Архивов в каталоге помощника', number(backups.archives)],
          ['Общий размер', capacityText(backups.archiveBytes)],
          ['Последний архив', date(backups.newestAt)],
          ['Проверка помощника', backups.workerRecent ? 'На связи' : 'Нет свежего сигнала'],
          ...(database.lastAuto ? [['Последняя автокопия', `${date(database.lastAuto.at)} · ${backupState(database.lastAuto.status)}`]] : [])
        ]),
        backups.sameFilesystem === true && h('p', { class: 'notice' }, 'Архивы и каталог состояния находятся на одной файловой системе. Настройте копирование на внешний том или отдельное хранилище.'),
        h('div', { class: 'actions' },
          button('Создать копию сейчас', { symbol: 'document', onclick: () => void submitAction('backup') }),
          button('Проверить последнюю копию', { onclick: () => void submitAction('verify_backup', null, null, null, { backupName: null }) }),
          button('Применить ротацию', { tone: 'quiet', onclick: () => void submitAction('rotate_backups') })),
        form([
          h('label', { class: 'checkbox' }, h('input', { type: 'checkbox', name: 'enabled', checked: settings.enabled === true }),
            'Выполнять резервное копирование по расписанию'),
          field('Время запуска', 'time', { type: 'time', required: true, value: settings.time || '02:00' }),
          field('Раз в, дней', 'everyDays', { type: 'number', required: true, min: 1, max: 30, value: settings.everyDays ?? 1 }),
          field('Хранить копий', 'keep', { type: 'number', required: true, min: 1, max: 365, value: settings.keep ?? 4,
            hint: 'Авторотация: после успешной копии удаляются архивы сверх указанного числа последних.' }),
          field('Дополнительная копия на внешний том', 'shareId', { choices: shareChoices, value: settings.shareId || '',
            hint: 'Зашифрованный архив копируется в подпапку dlpsimple-backups выбранного внешнего тома.' })
        ], 'Сохранить расписание', async (values) => {
          const body = { enabled: values.has('enabled'), time: values.get('time'), everyDays: Number(values.get('everyDays')),
            keep: Number(values.get('keep')), shareId: values.get('shareId') || null };
          database = await api('/database/settings', { method: 'PUT', body });
          drawDatabase();
          feedback.replaceChildren(h('p', { class: 'notice success', role: 'status' }, 'Расписание и авторотация сохранены.'));
        }),
        table('Архивы резервных копий', ['Файл', 'Изменён', 'Размер', 'Проверка'], items.map(item => [
          mono(item.name), date(item.modifiedAt), capacityText(item.size),
          button('Проверить', { tone: 'quiet', onclick: () => void submitAction('verify_backup', null, null, null, { backupName: item.name }) })
        ]), 'Архивов пока нет.', { sortable: false }))));
  }

  drawDatabase();
  main.replaceChildren(title('Обслуживание', 'Запланируйте обновление, следите за этапами и проверяйте результат.',
    button('Обновить состояние', { symbol: 'refresh', onclick: reload })), feedback, connection,
    panel('Обновление сервера', h('div', { class: 'panel-body stack' }, status, available, h('div', { class: 'actions' }, catalog))),
    snapshot.enabled ? controls : h('p', { class: 'notice' }, 'Помощник обслуживания отключён на сервере.'),
    dbPanels,
    panel('Операции', [lastError, operationFilters, history]));
  draw();
  void loadCatalog();
  if (main.isConnected && snapshot.enabled) setTimeout(tick, 2_000);

  function runButton(label, kind, props) {
    return button(label, { ...props, onclick: async (event) => {
      const control = event.currentTarget;
      control.disabled = true;
      try { await submit(kind); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
      finally { control.disabled = false; }
    } });
  }
  async function submitAction(...args) {
    try { await submit(...args); }
    catch (error) { feedback.replaceChildren(errorMessage(error)); }
  }
  async function submit(operation, releaseId, scheduledAt, release, extra) {
    const silent = operation === 'backup' || operation === 'verify_backup';
    if (!silent) {
      const question = operation === 'update' ? 'Обновление сервера' : operationNames[operation] || 'Операция';
      let description;
      if (operation === 'database_maintenance') {
        description = extra?.maintenanceAction === 'vacuum'
          ? 'Будет выполнена очистка мёртвых строк и обновление статистики (VACUUM ANALYZE). Во время операции возможны краткие задержки запросов.'
          : 'Будет обновлена статистика PostgreSQL (ANALYZE). Данные не изменяются.';
      } else if (operation === 'rotate_backups') {
        description = `Будут удалены старые резервные копии сверх ${database.settings?.keep ?? 4} последних. Текущие копии сохранятся.`;
      } else if (operation === 'update') {
        description = scheduledAt
          ? `Релиз ${releaseId}. Запуск после ${date(scheduledAt)}. Сервер может быть временно недоступен.`
          : [
            h('strong', {}, 'v' + snapshot.installed + ' → ' + releaseId),
            h('br'), release?.prerelease && 'Тестовый выпуск. ',
            'Помощник проверит подпись, создаст резервную копию и проверит запуск. Во время переключения связь может прерваться.',
            !snapshot.workerRecent && ' Свежего сигнала помощника нет. Задание может остаться в очереди.'];
      } else {
        description = 'Сервер может быть временно недоступен. Продолжить запуск операции?';
      }
      const actionLabel = scheduledAt ? 'Запланировать' : operation === 'update' ? 'Обновить' : 'Запустить';
      if (!await confirmAction(question, description, actionLabel, operation === 'update' ? 'primary' : 'danger')) return;
    }
    const result = await api('/operations', { method: 'POST', body: { operation, releaseId, scheduledAt, ...(extra || {}) } });
    feedback.replaceChildren(h('p', { class: 'notice success' }, result.scheduledAt
      ? `Обновление запланировано на ${date(result.scheduledAt)}.` : 'Операция поставлена в очередь.'));
    await reload();
  }
  function draw() {
    const job = busy();
    status.replaceChildren(h('div', { class: 'stack' }, h('div', { class: 'actions' }, h('strong', {}, 'Установлена версия ' + snapshot.installed),
      snapshot.enabled && pill(snapshot.workerRecent ? 'Помощник на связи' : job?.status === 'running' ? 'Выполняется задание' :
        snapshot.workerCheckedAt ? 'Нет связи с помощником' : 'Нет сигнала помощника', snapshot.workerRecent ? 'good' : 'warn')),
      snapshot.workerCheckedAt && h('small', {}, 'Последняя проверка очереди ' + date(snapshot.workerCheckedAt)),
      job && h('div', { class: 'stack' }, h('strong', {}, operationNames[job.operation] || 'Обслуживание',
        job.releaseId && ' · ' + job.releaseId, ' · ', stages[job.stage] || states[job.status][0]),
        h('progress', { 'aria-label': 'Ход обслуживания' }),
        h('small', {}, 'Окно можно закрыть. Результат сохранится в журнале операций.'))));
    const open = new Set([...history.querySelectorAll('details[open]')].map(element => element.dataset.operation));
    const allItems = list(snapshot.items);
    const filtered = allItems.filter(item =>
      (!operationFilter.type || item.operation === operationFilter.type) &&
      (!operationFilter.status || item.status === operationFilter.status));
    const shown = filtered.slice(0, operationVisible);
    const rows = shown.map(item => {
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
    const failed = snapshot.lastError;
    lastError.replaceChildren();
    if (failed) {
      const name = Object.hasOwn(operationNames, failed.operation) ? operationNames[failed.operation] : null;
      const later = name && list(snapshot.items)
        .filter(item => item.operation === failed.operation && ['succeeded', 'completed'].includes(item.status)
          && Date.parse(item.finishedAt) > Date.parse(failed.finishedAt))
        .sort((a, b) => Date.parse(b.finishedAt) - Date.parse(a.finishedAt))[0];
      lastError.append(h('div', { class: 'panel-body' }, h('p', { class: 'notice break-word' },
        h('strong', {}, 'Последняя ошибка в журнале', name && ' · ' + name),
        h('span', {}, date(failed.finishedAt || failed.createdAt), ' · ', failed.error),
        later && h('span', {}, date(later.finishedAt), ' · Последняя успешная операция того же типа'))));
    }
    const emptyMessage = allItems.length ? 'Операции по выбранным условиям не найдены.' : 'Операции ещё не выполнялись.';
    const remaining = filtered.length - shown.length;
    const more = filtered.length > 0
      ? h('div', { class: 'operations-more' },
          h('small', { class: 'subtle' }, `Показано ${number(shown.length)} из ${number(filtered.length)}`),
          remaining > 0 && button(`Показать ещё ${number(Math.min(20, remaining))}`, { symbol: 'arrow', onclick: () => {
            operationVisible += 20;
            draw();
            const nextMore = history.querySelector('.operations-more button');
            if (nextMore) nextMore.focus();
            else history.querySelector('.table-scroll')?.focus();
          } }))
      : null;
    history.replaceChildren(table('Операции обслуживания', ['Операция', 'Статус и этап', 'Запланировано', 'Начало', 'Окончание', 'Подробнее'],
      rows, emptyMessage, { report: 'operations', columns: [0,1,2,3,4] }), ...(more ? [more] : []));
  }
  async function reload() {
    if (loading) return;
    loading = true;
    try {
      const [next, nextDb] = await Promise.all([api('/operations'), api('/database')]);
      if (!main.isConnected) return;
      const changed = JSON.stringify(next) !== JSON.stringify(snapshot);
      const dbChanged = JSON.stringify(nextDb) !== JSON.stringify(database);
      const upgraded = next.installed !== snapshot.installed;
      snapshot = next;
      database = nextDb;
      if (upgraded) void loadCatalog();
      connection.replaceChildren();
      if (changed) draw();
      if (dbChanged) drawDatabase();
    } catch (error) {
      if (!main.isConnected) return;
      connection.replaceChildren(error.status === 401 || error.status === 403 ? errorMessage(error) : h('p', { class: 'notice' },
        'Сервер временно недоступен. Состояние операции обновится после восстановления связи.'));
    } finally { loading = false; }
  }
  async function tick() {
    if (!main.isConnected) return;
    if (!document.hidden) await reload();
    if (main.isConnected) setTimeout(tick, busy() ? 2_000 : 10_000);
  }
}
