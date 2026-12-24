import { api, apiPath, button, confirmAction, copy, date, disclosure, errorMessage, field, form, h, icon,
  id, link, list, listDetails, metadata, mono, pill, table, title, val, accountDisplay, applicationLabel,
  openScreenshotDialog, openRecordingDialog, personLabel } from './ui.js';
import { categoryName } from './pages.js';
import { timelineHref } from './subject-search.js';
import { openAddToCaseDialog } from './case-link.js';

const number = (value) => Number(value || 0).toLocaleString('ru-RU');
const bytesText = (value) => `${(Number(value || 0) / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ`;
const pageSize = () => (matchMedia('(max-width: 760px)').matches ? 30 : 60);
const pad = (value) => String(value).padStart(2, '0');
const dayKey = (value) => `${value.getFullYear()}-${pad(value.getMonth() + 1)}-${pad(value.getDate())}`;
const parseDay = (key) => {
  const [year, month, day] = key.split('-').map(Number);
  return new Date(year, month - 1, day);
};
const startOfDay = (key) => parseDay(key);
const endOfDay = (key) => {
  const value = parseDay(key);
  return new Date(value.getFullYear(), value.getMonth(), value.getDate(), 23, 59, 59, 999);
};
const startOfMonth = (value) => new Date(value.getFullYear(), value.getMonth(), 1);
const monthKey = (value) => `${value.getFullYear()}-${pad(value.getMonth() + 1)}`;
const capitalize = (value) => value.charAt(0).toLocaleUpperCase('ru') + value.slice(1);
const timeFormat = new Intl.DateTimeFormat('ru-RU', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
const dayFormat = new Intl.DateTimeFormat('ru-RU', { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' });
const monthFormat = new Intl.DateTimeFormat('ru-RU', { month: 'long', year: 'numeric' });
const shortDayFormat = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', year: 'numeric' });
const weekdayShort = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс'];
const zone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
const todayKey = dayKey(new Date());

const categoryLabels = {
  keyboard: 'Ввод с клавиатуры', clipboard: 'Буфер обмена', screen: 'Снимки экрана',
  video: 'Видео рабочего стола', camera: 'Веб-камера', microphone: 'Микрофон',
  browser: 'Браузер', application: 'Приложения',
  session: 'Сеансы', file: 'Файлы и передача', print: 'Печать', usb: 'USB-накопители', security: 'Безопасность',
  powershell: 'PowerShell', administration: 'Администрирование', diagnostic: 'Диагностика',
  'test-screenshot': 'Тестовый снимок', directory: 'Каталог', corporate: 'Корпоративный источник', ai: 'Контроль ИИ',
  network: 'Сеть', mail: 'Почта', messenger: 'Мессенджеры',
};
const categoryOrder = ['ai', 'network', 'mail', 'messenger', 'keyboard', 'clipboard', 'screen', 'video', 'camera', 'microphone',
  'browser', 'application', 'session',
  'file', 'print', 'usb',
  'security', 'powershell', 'administration', 'diagnostic', 'test-screenshot', 'directory', 'corporate'];
const categoryIcons = {
  network: 'browser', mail: 'document', messenger: 'operations',
  keyboard: 'keyboard', clipboard: 'document', screen: 'image', video: 'monitor', camera: 'image', microphone: 'history',
  browser: 'browser', application: 'monitor', session: 'history',
  file: 'document', print: 'operations', usb: 'chip', security: 'lock', powershell: 'rules',
  administration: 'settings', diagnostic: 'diagnostics', ai: 'lock',
};
const labelForCategory = (key) => categoryLabels[key] || categoryName(key);

const sourceLabels = {
  session: 'Сеансы Windows', focus: 'Активные приложения', 'windows-security': 'Процессы Windows Security',
  'windows-session-audit': 'Сеансы Windows Security', 'windows-administration': 'Администрирование Windows Security',
  'windows-file-audit': 'Доступ к файлам Windows', 'file-ops': 'Файловые операции Windows',
  'windows-usb-audit': 'Распознавание USB-накопителей', 'usb-device': 'Съёмные носители Windows',
  'usb-control': 'Управление USB и ВНИ',
  'windows-print': 'Журнал печати Windows', 'windows-powershell': 'Windows PowerShell', 'powershell-7': 'PowerShell 7',
  'windows-events': 'Прочие события Windows', browser: 'Браузер', directory: 'Каталог', security: 'Журнал безопасности',
  exchange: 'Exchange', keycloak: 'Keycloak Admin Events', 'document-gateway': 'Документный шлюз S3',
  'postfix-milter': 'Проверка вложений Postfix', 'windows-keyboard': 'Ввод с клавиатуры Windows',
  'windows-clipboard': 'Буфер обмена Windows', 'windows-file-ops': 'Файловые операции Windows',
  'windows-usb-device': 'Съёмные носители Windows', 'windows-usb-control': 'Управление USB и ВНИ',
  'print-spool': 'Спулер печати Windows',
  'windows-screen': 'Снимки экрана Windows', 'windows-video': 'Видео рабочего стола Windows',
  'windows-camera': 'Веб-камера Windows', 'windows-microphone': 'Микрофон Windows',
  'linux-preload': 'Файлы Linux (preloader)', 'linux-file': 'Файловый монитор Linux',
  'linux-logfile': 'Лог-файлы Linux', 'linux-window': 'Окна Linux (WM_CLASS)',
  'linux-tty': 'Терминал Linux', 'linux-clipboard': 'Буфер обмена Linux', 'linux-session': 'Сеансы Linux',
  'macos-file': 'Файловый монитор macOS', 'macos-logfile': 'Лог-файлы macOS', 'macos-window': 'Окна macOS',
  'macos-tty': 'Терминал macOS', 'macos-clipboard': 'Буфер обмена macOS', 'macos-session': 'Сеансы macOS',
  'windows-ai': 'Контроль ИИ Windows', 'windows-network': 'Сетевые соединения и DNS Windows',
  'windows-conference': 'ВКС-контроль Windows', 'windows-watermark': 'Водяные знаки Windows',
  'windows-mail': 'Почта Windows', 'managed-browser': 'Управляемый браузер', etw: 'ETW-атрибуция инициатора',
};
const statusLabels = {
  disabled: 'Выключено у источника', ready: 'Доступен', 'access-denied': 'Нет доступа к журналу',
  'not-installed': 'Журнал не установлен', unavailable: 'Журнал недоступен', 'bookmark-recovered': 'Позиция восстановлена',
  'queue-full': 'Очередь заполнена', 'queue-full-events-missed': 'Переполнение очереди', 'waiting-for-sample': 'Ожидается измерение',
  'sampling-gap': 'Пропуск измерений', 'non-interactive-session': 'Нет интерактивного сеанса',
  'notifications-unavailable': 'Уведомления недоступны', 'session-state-unavailable': 'Состояние не определено',
  'session-disconnected': 'Сеанс отключён', 'session-locked': 'Сеанс заблокирован', 'session-logged-off': 'Вход завершён',
  'input-state-unavailable': 'Нет данных об активности', 'foreground-unavailable': 'Нет активного окна',
  'outside-application-policy': 'Приложение вне политики', 'event-upload-failed': 'Ошибка доставки событий',
  'audit-disabled': 'Нативный аудит отключён', 'source-unavailable': 'Нет доступа к источнику',
  'no-matching-events': 'Подходящих записей нет', 'matching-events-observed': 'Есть записи аудита',
  'input-desktop-unavailable': 'Рабочий стол недоступен', 'batch-limit': 'Слишком большой период',
  'policy-rejected-events': 'Часть записей отклонена', 'details-enabled': 'Подробный аудит',
  'capture-pending': 'Ожидает отправки', 'screen-capture-unavailable': 'Захват экрана недоступен',
  'clipboard-unavailable': 'Буфер обмена недоступен', 'file-scope-missing': 'Не заданы каталоги мониторинга',
  'watch-unavailable': 'Наблюдение недоступно', 'file-ops-throttled': 'Часть операций пропущена',
  'print-spool-access-denied': 'Нет доступа к спулеру печати', 'print-spool-unavailable': 'Спулер печати недоступен',
  'usb-monitor-unavailable': 'Мониторинг носителей недоступен',
  'network-throttled': 'Превышен лимит событий сети', 'mail-store-unavailable': 'Хранилище почтового клиента недоступно',
  monitor: 'Мониторинг', blocking: 'Блокировка', readonly: 'Только чтение',
  'not-registered': 'Служба не зарегистрирована', 'registration-rejected': 'Регистрация отклонена',
  'waiting-for-policy': 'Ожидание политики', 'service-unavailable': 'Служба недоступна', stopped: 'Остановлена',
  'session-state-unavailable': 'Состояние сеанса недоступно', ready_text: 'Готов',
  'etw-unavailable': 'ETW-сессия недоступна',
  recording: 'Идёт запись', 'recording-pending': 'Запись ожидает отправки',
  'capture-unavailable': 'Запись экрана недоступна', 'camera-unavailable': 'Камера недоступна',
  'microphone-unavailable': 'Микрофон недоступен', 'capture-write-failed': 'Ошибка сохранения записи',
};
const statusTone = (status) => {
  if (['ready', 'matching-events-observed', 'bookmark-recovered', 'no-matching-events', 'monitor', 'blocking', 'readonly'].includes(status)) return 'good';
  if (status === 'recording') return 'warn';
  if (['disabled', 'waiting-for-sample', 'capture-pending', 'recording-pending', 'outside-application-policy'].includes(status)) return 'neutral';
  if (['access-denied', 'unavailable', 'source-unavailable', 'event-upload-failed', 'queue-full', 'not-registered', 'registration-rejected', 'service-unavailable'].includes(status)) return 'bad';
  return 'warn';
};
const deviceState = (device) => device.revoked ? ['Отозвано', 'bad']
  : !device.lastSeen ? ['Ожидает первого сигнала', 'neutral']
  : Date.now() - Date.parse(device.lastSeen) <= 3 * 60_000 ? ['На связи', 'good'] : ['Вне сети', 'warn'];
const deviceStatusText = (status) => ({ online: ['На связи', 'good'], offline: ['Вне сети', 'warn'],
  pending: ['Ожидает первого сигнала', 'neutral'], revoked: ['Отозвано', 'bad'] }[status]
  || [status || '—', 'neutral']);
const durationText = (milliseconds) => {
  const seconds = Math.round(Number(milliseconds || 0) / 100) / 10;
  if (!Number.isFinite(seconds) || seconds <= 0) return '—';
  if (seconds < 60) return `${seconds.toLocaleString('ru-RU')} с`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes} мин ${Math.floor(seconds % 60)} с`;
  return `${Math.floor(minutes / 60)} ч ${minutes % 60} мин`;
};
const memoryText = (bytes) => Number.isFinite(Number(bytes)) && Number(bytes) > 0
  ? `${(Number(bytes) / 1024 ** 3).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} ГиБ` : '—';
const activityLabels = { active: 'Активность', idle: 'Простой', unknown: 'Не определено' };
const detectorLabels = {
  'aws-access-key': 'Ключ доступа AWS', 'github-token': 'Токен GitHub', 'private-key': 'Заголовок приватного ключа',
  'slack-token': 'Токен Slack', 'ai-api-key': 'Ключ API ИИ-сервиса', 'google-api-key': 'Ключ API Google',
};
const formatAccount = (item) => (item?.account || item?.accountName || item?.configuredAccount) ? personLabel(item) : '—';
const eventPerson = (item) => formatAccount(item);

function safeUrlParts(value) {
  try {
    const url = new URL(value);
    if (url.protocol !== 'http:' && url.protocol !== 'https:')
      return { href: null, host: value || '—', path: '' };
    const path = (url.pathname || '/') + (url.search || '') + (url.hash || '');
    return { href: url.href, host: url.host, path: path.length > 120 ? path.slice(0, 117) + '…' : path };
  } catch {
    return { href: null, host: value || '—', path: '' };
  }
}

function sourceListFromCoverage(coverage) {
  const rows = list(coverage?.sources).filter(item => item.count > 0 || item.revoked
    || (item.status && item.status !== 'disabled'));
  return rows.sort((a, b) => (Number(b.count) || 0) - (Number(a.count) || 0)
    || (sourceLabels[a.source] || a.name || '').localeCompare(sourceLabels[b.source] || b.name || '', 'ru'));
}

function accountsFromCoverage(coverage) {
  const accounts = new Map();
  for (const row of list(coverage?.observations)) {
    const key = accountDisplay(row) || row.account || 'Сеанс без учётной записи';
    if (!accounts.has(key)) accounts.set(key, { account: row.account || '', accountName: row.accountName || '', sessions: new Set(), applications: new Map(), duration: 0 });
    const entry = accounts.get(key);
    if (row.session) entry.sessions.add(row.session);
    if (row.application) entry.applications.set(row.application, (entry.applications.get(row.application) || 0) + Number(row.durationMs || 0));
    entry.duration += Number(row.durationMs || 0);
  }
  return [...accounts.values()].sort((a, b) => b.duration - a.duration);
}

function eventContextRows(event, limit = 7) {
  const context = event.context || {};
  const hidden = new Set(['keyboardText', 'clipboardText', 'scriptText', 'screenshotId', 'recordingId', 'sha256', 'shadowId',
    'shadowTruncated', 'width', 'height', 'frames', 'eventId', 'recordId',
    'targetSid', 'groupSid', 'memberSid', 'runspaceId', 'scriptBlockId']);
  const labels = {
    application: 'Приложение', activityState: 'Активность', durationMs: 'Длительность', windowTitle: 'Заголовок окна',
    scopeId: 'Область файлов', relativePath: 'Файл', previousPath: 'Прежний путь', fileName: 'Имя файла',
    fileSize: 'Размер файла, байт', mediaType: 'Тип файла', accessMask: 'Права', printer: 'Очередь печати', pages: 'Страниц',
    mountPoint: 'Точка монтирования', volumeLabel: 'Метка тома', fileSystem: 'Файловая система', volumeSerial: 'Серийный номер тома',
    hardwareSerial: 'Аппаратный серийный номер', deviceClass: 'Класс устройства', deviceInstanceId: 'ID устройства',
    vidPid: 'VID/PID', totalBytes: 'Размер, байт', usbPolicyMode: 'Режим USB', usbDecision: 'Решение USB',
    processId: 'Процесс', parentProcessId: 'Родительский процесс', commandName: 'Команда', targetSid: 'Целевая запись',
    wtsSessionId: 'Сеанс WTS', auditChange: 'Изменение аудита', pageUrl: 'Страница', requestUrl: 'Запрос',
    requestMethod: 'Метод', requestStatus: 'Код', requestType: 'Тип ресурса', requestError: 'Ошибка запроса',
    detector: 'Формат секрета', scriptBlockId: 'Блок сценария', messageNumber: 'Часть', messageTotal: 'Всего частей',
    recordId: 'Запись журнала', eventId: 'Код события',
    protocol: 'Протокол', remoteAddress: 'Удалённый адрес', remotePort: 'Удалённый порт', localAddress: 'Локальный адрес', localPort: 'Локальный порт',
    networkService: 'Служба', queryType: 'Тип DNS-запроса', direction: 'Направление', service: 'Сервис',
    sender: 'Отправитель', recipients: 'Получатели', subject: 'Тема', attachmentCount: 'Вложений',
    attachmentNames: 'Имена вложений', formAction: 'Адрес отправки формы', formMethod: 'Метод формы',
    formFieldCount: 'Полей формы', formFields: 'Типы полей формы', messageText: 'Текст сообщения',
    initiatorPid: 'PID инициатора', initiatorApplication: 'Приложение-инициатор', initiatorSource: 'Источник атрибуции',
    commandText: 'Команда терминала', clipboardText: 'Текст буфера обмена',
    format: 'Формат записи', target: 'Область записи', wmClass: 'WM_CLASS', tty: 'Терминал',
    logPath: 'Лог-файл', logLine: 'Строка лога', commandLine: 'Командная строка процесса',
    clipboardFileCount: 'Файлов в буфере', clipboardFileNames: 'Имена файлов', clipboardImageWidth: 'Ширина изображения',
    clipboardImageHeight: 'Высота изображения', clipboardImageBytes: 'Размер PNG, байт', clipboardImageSha256: 'SHA-256 изображения',
  };
  return Object.entries(context).filter(([key, value]) => !hidden.has(key) && value !== '' && value !== null
    && value !== undefined).slice(0, limit).map(([key, value]) => {
    const label = labels[key] || key;
    if (key === 'activityState') return [label, activityLabels[value] || val(value)];
    if (key === 'durationMs') return [label, durationText(value)];
    if (key === 'detector') return [label, detectorLabels[value] || val(value)];
    if (key === 'application' || key === 'processName') return [label, applicationLabel(value)];
    if (key === 'target') return [label, value === 'window' ? 'Активное окно' : 'Рабочий стол'];
    return [label, val(value)];
  });
}

function rawDetails(context) {
  return context && Object.keys(context).length ? disclosure('Технические данные',
    h('div', { class: 'ws-raw' }, metadata(context))) : null;
}

function cardMeta(event) {
  const pieces = [];
  if (event.account || event.accountName || event.configuredAccount) pieces.push(h('span', {}, 'Пользователь: ', eventPerson(event)));
  if (event.eventHostname && event.eventHostname !== event.hostname) pieces.push(h('span', {}, event.eventHostname));
  return pieces.length ? h('footer', { class: 'ws-card-meta' }, pieces) : null;
}

function openLightbox(item, device) {
  const screenshotId = item.context?.screenshotId;
  if (!screenshotId) return;
  openScreenshotDialog({
    src: apiPath(`/fleet/devices/${id(device.id)}/screenshots/${id(screenshotId)}`),
    deviceId: device.id, screenshotId,
    deviceName: item.eventHostname || device.hostname || '',
    userName: eventPerson(item),
    occurredAt: item.occurredAt,
  });
}

function eventTableDetails(item) {
  const context = item.context || {};
  const rows = eventContextRows(item).map(([label, value]) => `${label}: ${val(value)}`);
  if (item.category === 'keyboard' && typeof context.keyboardText === 'string' && context.keyboardText) {
    const text = context.keyboardText.replace(/\s+/g, ' ');
    rows.unshift(`Текст ввода: ${text.length > 120 ? text.slice(0, 117) + '…' : text}`);
  }
  if (item.category === 'clipboard' && typeof context.clipboardText === 'string' && context.clipboardText) {
    const text = context.clipboardText.replace(/\s+/g, ' ');
    rows.unshift(`Текст из буфера обмена: ${text.length > 120 ? text.slice(0, 117) + '…' : text}`);
  }
  if (context.shadowId) rows.unshift(`Теневая копия: ${context.fileName || context.shadowId}`);
  if (typeof context.scriptText === 'string' && context.scriptText) {
    const text = context.scriptText.replace(/\s+/g, ' ');
    rows.unshift(`Команда: ${text.length > 160 ? text.slice(0, 157) + '…' : text}`);
  }
  if (typeof context.commandLine === 'string' && context.commandLine) {
    const text = context.commandLine.replace(/\s+/g, ' ');
    rows.unshift(`Командная строка: ${text.length > 160 ? text.slice(0, 157) + '…' : text}`);
  }
  if (typeof context.clipboardFileNames === 'string' && context.clipboardFileNames) {
    const names = context.clipboardFileNames.replace(/\s+/g, ' ');
    rows.unshift(`Файлы в буфере: ${names.length > 160 ? names.slice(0, 157) + '…' : names}`);
  }
  if (typeof context.clipboardImageSha256 === 'string' && context.clipboardImageSha256) {
    rows.unshift(`Изображение в буфере: ${context.clipboardImageWidth || '—'}×${context.clipboardImageHeight || '—'}, ${context.clipboardImageBytes || '—'} байт`);
  }
  if (item.result && !['observed', 'reported', 'success'].includes(item.result))
    rows.push(`Результат: ${val(item.resultLabel || item.result)}`);
  return rows.join(' · ') || '—';
}

function scriptBlock(item) {
  const script = item.context?.scriptText;
  if (typeof script !== 'string' || !script) return null;
  const part = item.context?.messageTotal > 1 && item.context?.messageNumber
    ? ` · часть ${item.context.messageNumber} из ${item.context.messageTotal}` : '';
  return h('section', { class: 'ws-script' },
    h('strong', { class: 'ws-script-label' }, `Команда PowerShell${part}`),
    h('pre', { class: 'ws-typed', tabindex: '0' }, script));
}

function openEventDialog(item, device, canViewScreenshots, canInvestigate = false) {
  const dialog = h('dialog', { class: 'dialog ws-modal ws-event-dialog', 'aria-labelledby': 'ws-event-title' });
  const copied = h('small', { role: 'status' });
  const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
  const title = item.actionLabel || item.action || labelForCategory(item.category);
  const context = item.context || {};
  const parts = [];
  if (item.category === 'keyboard' && typeof context.keyboardText === 'string' && context.keyboardText)
    parts.push(h('section', {}, h('strong', { class: 'ws-script-label' }, 'Текст ввода'), h('pre', { class: 'ws-typed' }, context.keyboardText)));
  if (item.category === 'clipboard' && typeof context.clipboardText === 'string' && context.clipboardText)
    parts.push(h('section', {}, h('strong', { class: 'ws-script-label' }, 'Текст из буфера обмена'), h('pre', { class: 'ws-typed' }, context.clipboardText)));
  if (context.scriptText) parts.push(scriptBlock(item));
  if (typeof context.commandLine === 'string' && context.commandLine)
    parts.push(h('section', {}, h('strong', { class: 'ws-script-label' }, 'Командная строка процесса'), h('pre', { class: 'ws-typed' }, context.commandLine)));
  if (typeof context.clipboardFileNames === 'string' && context.clipboardFileNames)
    parts.push(h('section', {}, h('strong', { class: 'ws-script-label' }, 'Файлы в буфере обмена'), h('pre', { class: 'ws-typed' }, context.clipboardFileNames)));
  if (typeof context.clipboardImageSha256 === 'string' && context.clipboardImageSha256)
    parts.push(h('section', {}, h('strong', { class: 'ws-script-label' }, 'Изображение в буфере обмена'), h('pre', { class: 'ws-typed' }, `${context.clipboardImageWidth || '—'}×${context.clipboardImageHeight || '—'}, ${context.clipboardImageBytes || '—'} байт, SHA-256 ${context.clipboardImageSha256}`)));
  if (item.category === 'screen' && context.screenshotId) {
    if (canViewScreenshots) {
      const src = apiPath(`/fleet/devices/${id(device.id)}/screenshots/${id(context.screenshotId)}`);
      parts.push(h('button', { type: 'button', class: 'ws-event-shot-button', title: 'Открыть снимок экрана',
        onclick: () => openLightbox(item, device) },
        h('img', { class: 'ws-event-shot', src, alt: `Снимок экрана за ${timeFormat.format(new Date(item.occurredAt))}`, loading: 'lazy' })));
    } else {
      parts.push(h('p', { class: 'ws-empty-note ws-shot-locked' }, icon('lock', 18), 'Просмотр снимков экрана доступен роли владельца.'));
    }
  }
  if (context.recordingId) {
    parts.push(h('div', { class: 'actions' },
      button('Открыть запись', { symbol: 'monitor', onclick: () => openRecordingDialog({
        recordingId: context.recordingId, title: item.actionLabel || item.action,
        deviceName: item.eventHostname || device.hostname || '', userName: eventPerson(item),
        occurredAt: item.occurredAt, fileName: context.fileName || '', format: context.format || '',
        mediaType: context.mediaType || '', category: item.category,
      }) })));
  }
  if (context.shadowId) {
    parts.push(h('div', { class: 'actions' },
      link(`Скачать теневую копию${context.fileName ? ': ' + context.fileName : ''}`,
        apiPath(`/shadow-copies/${id(context.shadowId)}`), { download: true, symbol: 'document' }),
      context.fileSize && h('small', {}, `Размер: ${number(context.fileSize)} байт${String(context.shadowTruncated) === 'true' ? ' · сохранено частично' : ''}`)));
  }
  const details = [
    ['Время', date(item.occurredAt)], ['Категория', labelForCategory(item.category)],
    ['Событие', title],
    ...eventContextRows(item, 20),
    ['Пользователь', eventPerson(item)], ['Сеанс', val(item.session)],
    ['Результат', val(item.resultLabel || item.result)],
  ];
  parts.push(listDetails(details));
  if (item.context && Object.keys(item.context).length) parts.push(rawDetails(item.context));
  dialog.append(h('div', { class: 'ws-dialog-shell' },
    h('header', { class: 'ws-dialog-head' }, h('div', {},
      h('h2', { id: 'ws-event-title' }, title),
      h('p', { class: 'ws-dialog-sub' }, `${labelForCategory(item.category)} · ${date(item.occurredAt)}`)), close),
    h('div', { class: 'ws-dialog-body stack' }, ...parts,
      h('div', { class: 'actions' },
        canInvestigate && button('В дело', { tone: 'primary', symbol: 'plus', onclick: () => openAddToCaseDialog({ event: item }) }),
        button('Скопировать идентификатор', { tone: 'quiet', onclick: () => copy(item.id, copied) }), copied))));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dialog);
  dialog.showModal();
  close.focus();
}

function eventCard(item, device, canViewScreenshots) {
  const at = new Date(item.occurredAt);
  const time = Number.isNaN(at.valueOf()) ? '—' : timeFormat.format(at);
  const context = item.context || {};
  const kind = item.category;
  const commonHead = (label, symbol, extra) => h('header', { class: 'ws-card-head' },
    h('time', { class: 'ws-card-time', datetime: item.occurredAt }, time),
    h('span', { class: 'ws-card-kind' }, symbol && icon(symbol, 14), label),
    extra || null);

  if (kind === 'keyboard') {
    const text = typeof context.keyboardText === 'string' ? context.keyboardText : '';
    const application = context.application || context.processName;
    return h('article', { class: 'ws-card ws-card-input', 'data-category': kind },
      commonHead(item.actionLabel || 'Ввод с клавиатуры', 'keyboard',
        application && h('span', { class: 'ws-tag', title: application }, icon('monitor', 13), application)),
      text ? h('pre', { class: 'ws-typed', tabindex: '0' }, text)
        : h('p', { class: 'ws-muted' }, 'Текст ввода не передан версией клиента.'),
      cardMeta(item));
  }

  if (kind === 'clipboard') {
    const text = typeof context.clipboardText === 'string' ? context.clipboardText : '';
    const application = context.application || context.processName;
    return h('article', { class: 'ws-card ws-card-input', 'data-category': kind },
      commonHead(item.actionLabel || 'Буфер обмена', 'document',
        application && h('span', { class: 'ws-tag', title: application }, icon('monitor', 13), application)),
      text ? h('pre', { class: 'ws-typed', tabindex: '0' }, text)
        : h('p', { class: 'ws-muted' }, 'Текст из буфера не передан.'),
      cardMeta(item));
  }

  if (kind === 'screen' && context.screenshotId) {
    if (!canViewScreenshots) {
      return h('article', { class: 'ws-card ws-card-shot', 'data-category': kind },
        commonHead('Снимок экрана', 'image'),
        h('p', { class: 'ws-empty-note ws-shot-locked' }, icon('lock', 18),
          'Просмотр снимков экрана доступен роли владельца.'),
        h('div', { class: 'ws-shot-meta' }, h('span', {}, `${context.width || '—'}×${context.height || '—'}`),
          (item.account || item.accountName) ? h('span', {}, eventPerson(item)) : null));
    }
    const src = apiPath(`/fleet/devices/${id(device.id)}/screenshots/${id(context.screenshotId)}`);
    const image = h('img', { src, alt: `Снимок экрана за ${time}`, loading: 'lazy', decoding: 'async' });
    const viewer = h('button', { type: 'button', class: 'ws-shot-open', 'aria-label': `Открыть снимок экрана за ${time}`,
      onclick: () => openLightbox(item, device) }, image);
    image.addEventListener('error', () => {
      viewer.classList.add('is-failed');
      viewer.replaceChildren(h('span', { class: 'ws-shot-fail' }, icon('image', 24), 'Снимок недоступен'));
    });
    const dimensions = context.width && context.height ? `${context.width}×${context.height}` : 'JPEG';
    return h('article', { class: 'ws-card ws-card-shot', 'data-category': kind },
      commonHead('Снимок экрана', 'image'),
      viewer,
      h('div', { class: 'ws-shot-meta' }, h('span', {}, dimensions), (item.account || item.accountName) ? h('span', {}, eventPerson(item)) : null));
  }

  if ((kind === 'video' || kind === 'camera' || kind === 'microphone') && context.recordingId) {
    const meta = [context.format === 'wav' ? 'WAV' : 'DLPmedia', context.durationMs && durationText(context.durationMs),
      context.width && context.height && `${number(context.width)}×${number(context.height)}`,
      context.frames && `кадров: ${number(context.frames)}`].filter(Boolean).join(' · ');
    return h('article', { class: 'ws-card ws-card-media', 'data-category': kind },
      commonHead(item.actionLabel || labelForCategory(kind), categoryIcons[kind] || 'monitor'),
      h('p', { class: 'ws-line' }, meta),
      h('div', { class: 'actions' }, button('Воспроизвести запись', { symbol: 'monitor', onclick: () => openRecordingDialog({
        recordingId: context.recordingId, title: item.actionLabel || item.action,
        deviceName: device.hostname || '', userName: eventPerson(item), occurredAt: item.occurredAt,
        fileName: context.fileName || '', format: context.format || '', mediaType: context.mediaType || '',
        category: kind,
      }) })),
      cardMeta(item));
  }

  if (kind === 'browser' && item.action === 'page-opened' && context.pageUrl) {
    const parts = safeUrlParts(context.pageUrl);
    return h('article', { class: 'ws-card ws-card-page', 'data-category': kind },
      commonHead(item.actionLabel || 'Открыта страница', 'browser'),
      parts.href ? h('a', { class: 'ws-url', href: parts.href, target: '_blank', rel: 'noopener noreferrer', title: parts.href },
        h('strong', {}, parts.host), parts.path && h('span', {}, parts.path))
        : h('span', { class: 'ws-url' }, parts.host),
      cardMeta(item));
  }

  if (kind === 'browser' && item.action === 'request-completed' && context.requestUrl) {
    const parts = safeUrlParts(context.requestUrl);
    const statusCode = String(context.requestStatus || '');
    const status = /^2/.test(statusCode) ? 'good' : /^3/.test(statusCode) ? 'info'
      : /^[45]/.test(statusCode) ? 'bad' : 'neutral';
    return h('article', { class: 'ws-card ws-card-request', 'data-category': kind },
      commonHead(item.actionLabel || 'Завершён запрос браузера', 'browser', h('span', { class: 'ws-tags' },
        context.requestMethod && h('span', { class: 'ws-tag' }, context.requestMethod),
        statusCode && pill(statusCode, status),
        context.requestType && h('span', { class: 'ws-tag' }, context.requestType))),
      parts.href ? h('a', { class: 'ws-url', href: parts.href, target: '_blank', rel: 'noopener noreferrer', title: parts.href },
        h('strong', {}, parts.host), parts.path && h('span', {}, parts.path))
        : h('span', { class: 'ws-url' }, parts.host),
      context.requestError && h('p', { class: 'ws-error-line' }, context.requestError),
      cardMeta(item));
  }

  if (kind === 'application') {
    const app = context.application || context.processName;
    return h('article', { class: 'ws-card ws-card-app', 'data-category': kind },
      commonHead(item.actionLabel || 'Приложение', 'monitor'),
      h('h3', { class: 'ws-card-title' }, applicationLabel(app)),
      (context.durationMs || context.activityState) && h('p', { class: 'ws-line' },
        [
          context.activityState && (activityLabels[context.activityState] || context.activityState),
          context.durationMs && durationText(context.durationMs),
        ].filter(Boolean).join(' · ')),
      cardMeta(item));
  }

  const rows = eventContextRows(item);
  const isObservation = item.action === 'session-observed' || item.action === 'foreground-observed';
  return h('article', { class: `ws-card ws-card-generic${isObservation ? ' ws-card-quiet' : ''}`, 'data-category': kind },
    commonHead(item.actionLabel || item.action || labelForCategory(kind), categoryIcons[kind] || 'document'),
    rows.length > 0 && listDetails(rows),
    scriptBlock(item),
    item.result && !['observed', 'reported', 'success'].includes(item.result) && h('p', { class: 'ws-line' }, item.resultLabel || item.result),
    rawDetails(item.context),
    cardMeta(item));
}

export async function deleteDevice(device, feedback) {
  if (!await confirmAction('Удалить компьютер?',
    `Компьютер «${device.hostname || device.id}» и связанные с ним события, снимки экрана, инвентарь и ключи будут удалены без возможности восстановления. Если события компьютера входят в расследования, сначала исключите их из дел.`,
    'Удалить компьютер')) return false;
  try {
    await api(`/fleet/devices/${id(device.id)}`, { method: 'DELETE' });
    if (feedback) feedback.replaceChildren(h('p', { class: 'notice success', role: 'status' },
      `Компьютер «${device.hostname || device.id}» удалён.`));
    return true;
  } catch (error) {
    if (feedback) feedback.replaceChildren(errorMessage(error));
    else throw error;
    return false;
  }
}

export async function openScreenshotsDialog({ device, canViewScreenshots = false }) {
  const dialog = h('dialog', { class: 'dialog ws-modal ws-shots-dialog', 'aria-labelledby': 'ws-shots-title' });
  const feedback = h('div', { role: 'status', class: 'stack' });
  const content = h('div', { class: 'stack' });
  const beforeInput = h('input', { type: 'datetime-local', 'aria-label': 'Удалить снимки до даты' });
  const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
  let page = 1;
  let data = null;
  const selected = new Set();
  dialog.append(h('div', { class: 'ws-dialog-shell' },
    h('header', { class: 'ws-dialog-head' }, h('div', {},
      h('h2', { id: 'ws-shots-title' }, 'Снимки экрана'),
      h('p', { class: 'ws-dialog-sub' }, `${device.hostname} · очистка тяжёлых данных`)), close),
    h('div', { class: 'ws-dialog-body stack' },
      h('p', { class: 'ws-dialog-lead' }, 'Можно удалить отдельные снимки, все снимки компьютера или снимки старше выбранной даты. Снимки, привязанные к расследованиям, сохраняются.'),
      feedback, content)));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dialog);
  dialog.showModal();

  async function load(targetPage = page, notice = null) {
    page = targetPage;
    selected.clear();
    if (!data) content.replaceChildren(h('div', { class: 'loading', role: 'status' }, 'Загрузка снимков…'));
    try {
      data = await api(`/fleet/devices/${id(device.id)}/screenshots?${new URLSearchParams({ page: String(page), size: '50' })}`);
      if (data.items?.length === 0 && data.page > 1 && data.total > 0) return load(data.page - 1, notice);
    } catch (error) {
      feedback.replaceChildren();
      content.replaceChildren(errorMessage(error), button('Повторить', { tone: 'quiet', onclick: () => void load() }));
      return;
    }
    render();
    if (notice) feedback.replaceChildren(notice);
  }

  async function runDelete(body, question) {
    if (!await confirmAction(question, 'Будут удалены только снимки, не привязанные к расследованиям. Связанные с делами снимки сохранятся.', 'Удалить')) return;
    feedback.replaceChildren(h('p', { class: 'subtle' }, 'Удаляем снимки…'));
    try {
      const result = await api(`/fleet/devices/${id(device.id)}/screenshots/delete`, { method: 'POST', body });
      const kept = result.kept ? ` Снимков в расследованиях сохранено: ${number(result.kept)}.` : '';
      await load(1, h('p', { class: 'notice success', role: 'status' },
        `Удалено снимков: ${number(result.deleted)} · ${bytesText(result.bytes)}.${kept}`));
    } catch (error) {
      feedback.replaceChildren(errorMessage(error));
    }
  }

  function render() {
    const pageSelectable = list(data.items).filter(item => !item.inCase);
    const selectAll = h('input', { type: 'checkbox', 'aria-label': 'Выбрать доступные для удаления снимки на странице',
      disabled: !pageSelectable.length, onchange: event => {
        selected.clear();
        if (event.currentTarget.checked) for (const item of pageSelectable) selected.add(item.id);
        for (const input of content.querySelectorAll('input[data-shot]')) input.checked = event.currentTarget.checked;
        deleteSelected.disabled = selected.size === 0;
      } });
    const deleteSelected = button('Удалить выбранные', { tone: 'danger-text', onclick: () => {
      if (!selected.size) return;
      void runDelete({ ids: [...selected] }, `Удалить выбранные снимки? Снимков: ${number(selected.size)}.`);
    } });
    deleteSelected.disabled = true;
    const deleteAll = button('Удалить все снимки', { tone: 'danger-text', disabled: !data.total, onclick: () => {
      void runDelete({ all: true }, `Удалить все снимки компьютера ${device.hostname}? Всего: ${number(data.total)} · ${bytesText(data.totalBytes)}.`);
    } });
    const deleteBefore = button('Удалить до даты', { tone: 'danger-text', onclick: () => {
      const value = beforeInput.value ? new Date(beforeInput.value) : null;
      if (!value || !Number.isFinite(value.valueOf())) { feedback.replaceChildren(errorMessage(new Error('Укажите дату и время для очистки старых снимков.'))); return; }
      void runDelete({ before: value.toISOString() }, `Удалить снимки старше ${date(value.toISOString())}?`);
    } });
    deleteBefore.disabled = !data.total;
    const rows = list(data.items).map(item => {
      const checkbox = h('input', { type: 'checkbox', 'data-shot': item.id, disabled: item.inCase,
        'aria-label': `Выбрать снимок от ${date(item.occurredAt)}`, onchange: event => {
          if (event.currentTarget.checked) selected.add(item.id);
          else selected.delete(item.id);
          deleteSelected.disabled = selected.size === 0;
        } });
      const open = canViewScreenshots
        ? h('a', { href: apiPath(`/fleet/devices/${id(device.id)}/screenshots/${id(item.id)}`), target: '_blank', rel: 'noopener noreferrer' }, 'Открыть')
        : '—';
      return [checkbox, date(item.occurredAt), bytesText(item.size), `${number(item.width)}×${number(item.height)}`,
        accountDisplay(item) || '—', item.inCase ? pill('В расследовании', 'info') : pill('Можно удалить', 'neutral'), open];
    });
    const pageCount = Math.max(1, Math.ceil(data.total / data.size));
    const pager = h('div', { class: 'fleet-pages' },
      button('Назад', { symbol: 'back', disabled: data.page <= 1, onclick: () => void load(data.page - 1) }),
      h('span', {}, `Страница ${number(data.page)} из ${number(pageCount)}`),
      button('Далее', { symbol: 'arrow', disabled: data.page >= pageCount, onclick: () => void load(data.page + 1) }));
    content.replaceChildren(
      h('p', { class: 'ws-dialog-lead' }, `Снимков: ${number(data.total)} · ${bytesText(data.totalBytes)} · в расследованиях: ${number(data.inCases)} · срок хранения: ${number(data.retentionDays)} дн.`),
      h('div', { class: 'actions' }, deleteSelected, deleteAll),
      h('div', { class: 'actions ws-muted' }, h('label', { for: 'ws-shots-before' }, 'Удалить снимки до'), beforeInput, deleteBefore),
      table('Снимки экрана компьютера', [selectAll, 'Снят', 'Размер', 'Кадр', 'Пользователь', 'Доступность', 'Просмотр'],
        rows, 'Снимков экрана у этого компьютера нет.', { sortable: false }),
      pageCount > 1 && pager);
    beforeInput.id = 'ws-shots-before';
    const allCheckbox = content.querySelector('thead input[type="checkbox"]');
    if (allCheckbox) allCheckbox.checked = false;
  }

  await load(1);
}

export async function openRecordingsDialog({ device, canPlay = false }) {
  const dialog = h('dialog', { class: 'dialog ws-modal ws-shots-dialog', 'aria-labelledby': 'ws-recordings-title' });
  const feedback = h('div', { role: 'status', class: 'stack' });
  const content = h('div', { class: 'stack' });
  const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
  let page = 1;
  let data = null;
  const selected = new Set();
  dialog.append(h('div', { class: 'ws-dialog-shell' },
    h('header', { class: 'ws-dialog-head' }, h('div', {},
      h('h2', { id: 'ws-recordings-title' }, 'Видео, камера и микрофон'),
      h('p', { class: 'ws-dialog-sub' }, `${device.hostname} · записи и очистка`)), close),
    h('div', { class: 'ws-dialog-body stack' },
      h('p', { class: 'ws-dialog-lead' }, 'Записи привязаны к пользователю, сеансу и приложению. Связанные с расследованиями и открытыми инцидентами записи не удаляются.'),
      feedback, content)));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dialog);
  dialog.showModal();

  async function load(targetPage = page, notice = null) {
    page = targetPage;
    selected.clear();
    if (!data) content.replaceChildren(h('div', { class: 'loading', role: 'status' }, 'Загрузка записей…'));
    try {
      data = await api(`/fleet/devices/${id(device.id)}/recordings?${new URLSearchParams({ page: String(page), size: '50' })}`);
      if (data.items?.length === 0 && data.page > 1 && data.total > 0) return load(data.page - 1, notice);
    } catch (error) {
      feedback.replaceChildren();
      content.replaceChildren(errorMessage(error), button('Повторить', { tone: 'quiet', onclick: () => void load() }));
      return;
    }
    render();
    if (notice) feedback.replaceChildren(notice);
  }

  async function runDelete(body, question) {
    if (!await confirmAction(question, 'Будут удалены только записи, не связанные с расследованиями и открытыми инцидентами.', 'Удалить')) return;
    feedback.replaceChildren(h('p', { class: 'subtle' }, 'Удаляем записи…'));
    try {
      const result = await api(`/fleet/devices/${id(device.id)}/recordings/delete`, { method: 'POST', body });
      const kept = result.kept ? ` Сохранено связанных записей: ${number(result.kept)}.` : '';
      await load(1, h('p', { class: 'notice success', role: 'status' },
        `Удалено записей: ${number(result.deleted)} · ${bytesText(result.bytes)}.${kept}`));
    } catch (error) { feedback.replaceChildren(errorMessage(error)); }
  }

  function render() {
    const selectable = list(data.items).filter(item => !item.inCase);
    const selectAll = h('input', { type: 'checkbox', 'aria-label': 'Выбрать доступные для удаления записи на странице',
      disabled: !selectable.length, onchange: event => {
        selected.clear();
        if (event.currentTarget.checked) for (const item of selectable) selected.add(item.id);
        for (const input of content.querySelectorAll('input[data-recording]')) input.checked = event.currentTarget.checked;
        deleteSelected.disabled = selected.size === 0;
      } });
    const deleteSelected = button('Удалить выбранные', { tone: 'danger-text', disabled: true, onclick: () => {
      if (selected.size) void runDelete({ ids: [...selected] }, `Удалить выбранные записи? Записей: ${number(selected.size)}.`);
    } });
    const deleteAll = button('Удалить все записи', { tone: 'danger-text', disabled: !data.total, onclick: () => {
      void runDelete({ all: true }, `Удалить все записи компьютера ${device.hostname}? Всего: ${number(data.total)} · ${bytesText(data.totalBytes)}.`);
    } });
    const rows = list(data.items).map(item => {
      const checkbox = h('input', { type: 'checkbox', 'data-recording': item.id, disabled: item.inCase,
        'aria-label': `Выбрать запись от ${date(item.occurredAt)}`, onchange: event => {
          if (event.currentTarget.checked) selected.add(item.id);
          else selected.delete(item.id);
          deleteSelected.disabled = selected.size === 0;
        } });
      const play = canPlay ? button('Воспроизвести', { tone: 'quiet', symbol: 'monitor', onclick: () => openRecordingDialog({
        recordingId: item.id, title: categoryLabels[item.category] || item.category,
        deviceName: device.hostname || '', userName: item.accountName || item.account || '',
        occurredAt: item.occurredAt, fileName: item.fileName || '', format: item.format || '',
        mediaType: item.mediaType || '', category: item.category,
      }) }) : '—';
      const kind = { video: 'Видео экрана', camera: 'Камера', microphone: 'Микрофон' }[item.category] || item.category;
      return [checkbox, date(item.occurredAt), kind, durationText(item.durationMs),
        item.width && item.height ? `${number(item.width)}×${number(item.height)}` : (item.frames ? `кадров: ${number(item.frames)}` : '—'),
        bytesText(item.size), item.accountName || item.account || '—', item.inCase ? pill('Связана', 'info') : pill('Можно удалить', 'neutral'), play];
    });
    const pageCount = Math.max(1, Math.ceil(data.total / data.size));
    const pager = h('div', { class: 'fleet-pages' },
      button('Назад', { symbol: 'back', disabled: data.page <= 1, onclick: () => void load(data.page - 1) }),
      h('span', {}, `Страница ${number(data.page)} из ${number(pageCount)}`),
      button('Далее', { symbol: 'arrow', disabled: data.page >= pageCount, onclick: () => void load(data.page + 1) }));
    content.replaceChildren(
      h('p', { class: 'ws-dialog-lead' }, `Записей: ${number(data.total)} · ${bytesText(data.totalBytes)} · в расследованиях: ${number(data.inCases)} · срок хранения: ${number(data.retentionDays)} дн.`),
      h('div', { class: 'actions' }, deleteSelected, deleteAll),
      table('Записи компьютера', [selectAll, 'Создана', 'Канал', 'Длительность', 'Кадр', 'Размер', 'Пользователь', 'Доступность', 'Просмотр'],
        rows, 'Записей видео, камеры и микрофона у этого компьютера нет.', { sortable: false }),
      pageCount > 1 && pager);
  }
  await load(1);
}

export async function openUpdateDialog({ device = null, devices = [], refresh = null } = {}) {
  const selected = device ? [device] : list(devices);
  let packages = [];
  let groups = [];
  try {
    [packages, groups] = await Promise.all([api('/client-releases'), api('/fleet/groups')]);
  } catch (error) {
    const failed = h('dialog', { class: 'dialog ws-modal ws-update-dialog' });
    failed.append(h('div', { class: 'ws-dialog-shell' }, h('header', { class: 'ws-dialog-head' },
      h('h2', {}, 'Обновление клиентов'), button('Закрыть', { tone: 'quiet', onclick: () => failed.close() })),
    errorMessage(error)));
    failed.addEventListener('close', () => failed.remove(), { once: true });
    document.body.append(failed);
    failed.showModal();
    return;
  }
  const sortedPackages = [...list(packages)].sort((a, b) => {
    const byDate = new Date(b.releasedAt || 0) - new Date(a.releasedAt || 0);
    return byDate || String(b.version || '').localeCompare(String(a.version || ''), 'ru', { numeric: true });
  });
  const groupNames = [...new Set([...list(groups).map(item => item.name), ...selected.map(item => item.group)]
    .filter(Boolean))].sort((a, b) => a.localeCompare(b, 'ru'));
  const selectedGroups = [...new Set(selected.map(item => item.group).filter(Boolean))];
  const preferredGroup = selectedGroups.length === 1 ? selectedGroups[0] : '';
  const currentVersions = [...new Set(selected.map(item => item.version || '—'))];
  const body = h('div', { class: 'ws-dialog-body stack' });
  const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
  const dialog = h('dialog', { class: 'dialog ws-modal ws-update-dialog', 'aria-labelledby': 'ws-update-title' },
    h('div', { class: 'ws-dialog-shell' },
      h('header', { class: 'ws-dialog-head' }, h('div', {},
        h('h2', { id: 'ws-update-title' }, 'Обновление клиентов'),
        h('p', { class: 'ws-dialog-sub' }, device ? device.hostname
          : selected.length ? `Выбрано станций: ${number(selected.length)}` : 'Массовое обновление группы')),
        close),
      body));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dialog);
  dialog.showModal();

  const one = device || (selected.length === 1 ? selected[0] : null);
  const versionSummary = selected.length
    ? `${one ? `Текущая версия клиента ${one.hostname}: ` : 'Версии выбранных станций: '}${currentVersions.join(', ')}${preferredGroup ? ` · группа «${preferredGroup}»` : ''}`
    : 'Выберите подготовленный пакет и группу станций.';
  body.append(h('p', { class: 'ws-dialog-lead' }, `Обновление назначается группе целиком: станции получат подготовленный пакет через задачу Windows. ${versionSummary}`));
  if (!sortedPackages.length) {
    body.append(h('p', { class: 'notice' }, 'На сервере нет подготовленных пакетов Windows. ',
      link('Сформировать пакет в разделе «Пакеты Windows»', '#releases')));
    return;
  }
  if (!groupNames.length) {
    body.append(h('p', { class: 'notice' }, 'Нет именованных групп. Назначьте станции группу в разделе «Устройства», затем вернитесь к обновлению.'));
    return;
  }
  const packageChoices = Object.fromEntries(sortedPackages.map(item => [item.name,
    `${item.version} · ${item.name}${item.size ? ` · ${(item.size / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 1 })} МБ` : ''}`]));
  const groupChoices = Object.fromEntries(groupNames.map(name => [name, name]));
  const formElement = form([
    field('Подготовленный пакет', 'packageName', { choices: packageChoices, value: sortedPackages[0].name, required: true }),
    field('Группа рабочих станций', 'group', { choices: groupChoices, value: preferredGroup || groupNames[0], required: true,
      hint: 'Обновление получат все станции выбранной группы, у которых выдан ключ обновления.' }),
    field('Начать не раньше (необязательно)', 'startsAt', { type: 'datetime-local',
      hint: 'Время браузера. Пустое поле запускает выдачу задания сразу.' }),
  ], 'Назначить обновление', async (values, message) => {
    const starts = values.get('startsAt');
    if (starts && !Number.isFinite(new Date(starts).valueOf())) throw new Error('Укажите корректные дату и время.');
    if (!await confirmAction('Назначить обновление клиентов?',
      `Группа «${values.get('group')}». Пакет ${values.get('packageName')}.`, 'Назначить обновление')) return;
    const result = await api('/fleet/windows-rollouts', { method: 'POST', body: {
      group: values.get('group'), packageName: values.get('packageName'),
      startsAt: starts ? new Date(starts).toISOString() : undefined,
    } });
    message.replaceChildren(h('div', { class: 'notice success', role: 'status' },
      h('p', {}, 'Обновление назначено группе. Станции получат пакет через задачу Windows.'),
      h('div', { class: 'actions' }, link('Проверить в «Пакетах Windows»', '#releases', { symbol: 'releases' }),
        button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() }))));
    if (refresh) void refresh();
  });
  body.append(formElement);

  if (selected.length === 1 || device) {
    const target = device || selected[0];
    const keyBox = h('div', { class: 'ws-key-box' });
    const keyButton = button(target.updateKeyIssued ? 'Перевыпустить ключ обновления станции' : 'Выдать ключ обновления станции',
      { tone: 'quiet', symbol: 'lock', onclick: async () => {
        if (target.updateKeyIssued && !await confirmAction('Перевыпустить ключ обновления?',
          'Прежний ключ станции перестанет действовать для новых заданий обновления.', 'Перевыпустить')) return;
        keyButton.disabled = true;
        try {
          const result = await api('/fleet/windows-rollouts/key', { method: 'POST', body: { deviceId: target.id } });
          target.updateKeyIssued = true;
          keyButton.textContent = 'Перевыпустить ключ обновления станции';
          const copied = h('small', { role: 'status' });
          keyBox.replaceChildren(h('div', { class: 'notice success' }, h('p', {}, `Ключ обновления ${target.hostname}.`),
            h('p', { class: 'mfa-value' }, mono(result.token)),
            button('Скопировать ключ', { onclick: () => copy(result.token, copied) }), copied,
            h('p', { class: 'ws-muted' }, 'Передайте ключ в защищённой конфигурации задачи Windows этой станции.')));
        } catch (error) {
          keyBox.replaceChildren(errorMessage(error));
        } finally { keyButton.disabled = false; }
      } });
    keyBox.append(h('p', { class: 'ws-muted' }, 'Чтобы станция получала задания обновления, ей нужен ключ обновления.'));
    keyBox.append(keyButton);
    body.append(keyBox);
  }
}

export async function workstation(main, { deviceId, refresh, canViewScreenshots = true, canManage = false, canInvestigate = false }) {
  let device;
  try {
    device = await api(`/fleet/devices/${id(deviceId)}`);
  } catch (error) {
    main.replaceChildren(title('Компьютер', ''), errorMessage(error), link('Вернуться к устройствам', '#devices'));
    return;
  }

  main.classList.add('workstation-page');
  let selectedDay = todayKey;
  let month = startOfMonth(parseDay(selectedDay));
  let selectedCategory = null;
  let viewMode = 'cards';
  let tableSort = { key: 'time', desc: false };
  let monthActivity = new Map();
  let dayEvents = [];
  let dayLoading = false;
  let dayLoadingMore = false;
  let dayError = null;
  let dayEnd = false;
  let dayRequest = 0;
  let monthRequest = 0;
  let monthLoading = false;
  let calendarPref = null;
  try { calendarPref = localStorage.getItem('dlp-ws-calendar-collapsed'); } catch { /* storage unavailable */ }
  let calendarCollapsed = calendarPref === null ? matchMedia('(max-width: 760px)').matches : calendarPref === '1';

  const calendarMount = h('div', { class: 'ws-calendar' });
  const dayTitle = h('h2', { id: 'ws-day-title' }, '');
  const daySummary = h('p', { class: 'ws-day-summary' }, '');
  const dayNav = h('div', { class: 'actions ws-day-nav' });
  const chipsMount = h('div', { class: 'ws-chips', role: 'group', 'aria-label': 'Типы событий за день' });
  const viewToggle = h('div', { class: 'ws-view-toggle', role: 'group', 'aria-label': 'Вид телеметрии' });
  const setViewMode = (mode) => {
    viewMode = mode;
    for (const buttonNode of viewToggle.querySelectorAll('button'))
      buttonNode.setAttribute('aria-pressed', String(buttonNode.dataset.mode === mode));
    renderFeed();
  };
  viewToggle.append(
    h('button', { type: 'button', class: 'ws-view-button', 'data-mode': 'cards', 'aria-pressed': 'true', onclick: () => setViewMode('cards') }, 'Карточки'),
    h('button', { type: 'button', class: 'ws-view-button', 'data-mode': 'table', 'aria-pressed': 'false', onclick: () => setViewMode('table') }, 'Таблица'));
  const feedback = h('div', { class: 'ws-feedback', role: 'status' });
  const feed = h('div', { class: 'ws-feed' });
  const moreMount = h('div', { class: 'ws-more' });

  async function fetchMonth(targetMonth) {
    const start = new Date(targetMonth.getFullYear(), targetMonth.getMonth(), 1, 0, 0, 0, 0);
    const end = new Date(targetMonth.getFullYear(), targetMonth.getMonth() + 1, 0, 23, 59, 59, 999);
    const query = new URLSearchParams({ subjectDeviceId: device.id, from: start.toISOString(),
      to: end.toISOString(), tz: zone });
    const rows = list(await api(`/events/activity?${query}`));
    const map = new Map();
    for (const row of rows) {
      const key = String(row.day).slice(0, 10);
      if (!map.has(key)) map.set(key, new Map());
      map.get(key).set(row.category, Number(row.count) || 0);
    }
    return map;
  }

  const dayTotalMap = (key) => {
    const values = monthActivity.get(key);
    return values ? [...values.values()].reduce((sum, value) => sum + value, 0) : 0;
  };
  const dayCategoryMap = (key) => monthActivity.get(key) || new Map();

  function renderCalendar() {
    const year = month.getFullYear();
    const monthIndex = month.getMonth();
    const first = new Date(year, monthIndex, 1);
    const daysInMonth = new Date(year, monthIndex + 1, 0).getDate();
    const offset = (first.getDay() + 6) % 7;
    const previous = new Date(year, monthIndex - 1, 1);
    const next = new Date(year, monthIndex + 1, 1);
    const navButton = (symbol, label, target, disabled) => h('button', { type: 'button', class: 'button quiet ws-cal-nav',
      'aria-label': label, disabled, onclick: () => changeMonth(target) }, icon(symbol, 16));
    const rows = [];
    for (let week = 0; week < Math.ceil((offset + daysInMonth) / 7); week++) {
      const cells = [];
      for (let weekday = 0; weekday < 7; weekday++) {
        const dayNumber = week * 7 + weekday - offset + 1;
        if (dayNumber < 1 || dayNumber > daysInMonth) { cells.push(h('td', { 'aria-hidden': 'true' })); continue; }
        const dateValue = new Date(year, monthIndex, dayNumber);
        const key = dayKey(dateValue);
        const total = dayTotalMap(key);
        const categories = dayCategoryMap(key);
        const selected = key === selectedDay;
        const isToday = key === todayKey;
        const details = [...categories.entries()].map(([category, count]) => `${labelForCategory(category)}: ${count}`).join(', ');
        cells.push(h('td', {}, h('button', { type: 'button',
          class: `ws-day${total ? ' has-events' : ''}${selected ? ' is-selected' : ''}${isToday ? ' is-today' : ''}`,
          'data-day': key, 'aria-pressed': String(selected),
          'aria-label': `${capitalize(dayFormat.format(dateValue))}. Событий: ${total}${details ? '. ' + details : ''}`,
          title: `${capitalize(dayFormat.format(dateValue))}${total ? ` · ${total} событий` : ''}`,
          onclick: () => chooseDay(key) },
          h('strong', {}, String(dayNumber)),
          total > 0 ? h('small', {}, total > 9999 ? `${Math.round(total / 1000)}т` : String(total)) : null)));
      }
      rows.push(h('tr', {}, cells));
    }
    calendarMount.replaceChildren(
      h('div', { class: 'ws-cal-head' },
        navButton('back', 'Предыдущий месяц', previous, false),
        h('h2', { class: 'ws-cal-title', tabindex: '-1' }, capitalize(monthFormat.format(month))),
        navButton('arrow', 'Следующий месяц', next, monthKey(next) > monthKey(new Date()))),
      h('table', { class: 'ws-cal-table' },
        h('caption', { class: 'sr-only' }, `Календарь событий за ${monthFormat.format(month)}`),
        h('thead', {}, h('tr', {}, weekdayShort.map(name => h('th', { scope: 'col' }, name)))),
        h('tbody', {}, rows)),
      h('p', { class: 'ws-cal-note' }, monthLoading ? 'Загрузка календаря…' : `Числа — все события за день · ${zone}`));
  }

  async function loadMonth(targetMonth, { keepSelection = false } = {}) {
    const request = ++monthRequest;
    monthLoading = true;
    renderCalendar();
    try {
      const map = await fetchMonth(targetMonth);
      if (request !== monthRequest) return;
      monthActivity = map;
      monthLoading = false;
      if (!keepSelection) {
        const selectedInMonth = monthKey(parseDay(selectedDay)) === monthKey(targetMonth);
        if (!selectedInMonth) {
          const currentMonth = monthKey(targetMonth) === monthKey(new Date());
          if (currentMonth && map.has(todayKey)) selectedDay = todayKey;
          else {
            const daysWithEvents = [...map.keys()].filter(key => dayTotalMap(key) > 0).sort();
            selectedDay = daysWithEvents.length ? daysWithEvents.at(-1) : dayKey(targetMonth);
          }
        }
      }
    } catch (error) {
      if (request !== monthRequest) return;
      monthLoading = false;
      calendarMount.replaceChildren(h('div', { class: 'ws-cal-error' }, errorMessage(error),
        button('Повторить', { tone: 'quiet', onclick: () => changeMonth(month) })));
      return;
    }
    renderCalendar();
    renderDayHeader();
  }

  async function changeMonth(targetMonth) {
    month = startOfMonth(targetMonth);
    await loadMonth(month);
    await loadDay(true);
  }

  async function chooseDay(key) {
    if (key === selectedDay && !dayError && dayEvents.length) return;
    selectedDay = key;
    selectedCategory = null;
    const targetMonth = startOfMonth(parseDay(key));
    if (monthKey(targetMonth) !== monthKey(month)) {
      month = targetMonth;
      renderCalendar();
      await loadMonth(month, { keepSelection: true });
    }
    renderCalendar();
    renderDayHeader();
    await loadDay(true);
  }

  async function moveDay(delta) {
    const value = parseDay(selectedDay);
    const next = new Date(value.getFullYear(), value.getMonth(), value.getDate() + delta);
    await chooseDay(dayKey(next));
  }

  function renderDayHeader() {
    const selectedDate = parseDay(selectedDay);
    dayTitle.textContent = capitalize(dayFormat.format(selectedDate));
    const categories = dayCategoryMap(selectedDay);
    const total = dayTotalMap(selectedDay);
    const shown = selectedCategory ? (categories.get(selectedCategory) || 0) : total;
    daySummary.textContent = total ? `Событий за день: ${number(total)}${selectedCategory ? ` · выбрано: ${labelForCategory(selectedCategory)} (${number(shown)})` : ''}`
      : 'В этот день событий нет';
    dayNav.replaceChildren(
      button('', { symbol: 'back', title: 'Предыдущий день', 'aria-label': 'Предыдущий день', tone: 'quiet',
        onclick: () => moveDay(-1) }),
      button('Сегодня', { tone: 'quiet', disabled: selectedDay === todayKey, onclick: () => chooseDay(todayKey) }),
      button('', { symbol: 'arrow', title: 'Следующий день', 'aria-label': 'Следующий день', tone: 'quiet',
        onclick: () => moveDay(1) }));
    const chips = [];
    const allChip = h('button', { type: 'button', class: 'ws-chip', 'aria-pressed': String(selectedCategory === null),
      onclick: () => selectCategory(null) }, h('span', {}, 'Все'), h('small', {}, number(total)));
    chips.push(allChip);
    const keys = [...categories.keys()].sort((a, b) => {
      const first = categoryOrder.indexOf(a), second = categoryOrder.indexOf(b);
      return (first < 0 ? 999 : first) - (second < 0 ? 999 : second) || a.localeCompare(b);
    });
    for (const key of keys) {
      chips.push(h('button', { type: 'button', class: 'ws-chip', 'aria-pressed': String(selectedCategory === key),
        onclick: () => selectCategory(key) },
        categoryIcons[key] && icon(categoryIcons[key], 13), h('span', {}, labelForCategory(key)),
        h('small', {}, number(categories.get(key) || 0))));
    }
    chipsMount.replaceChildren(...chips);
  }

  async function selectCategory(category) {
    selectedCategory = category;
    renderDayHeader();
    await loadDay(true);
  }

  function renderMore(total) {
    if (dayLoading || dayLoadingMore || dayError) { moreMount.replaceChildren(); return; }
    if (dayEnd || !dayEvents.length) { moreMount.replaceChildren(); return; }
    const remaining = Math.max(0, total - dayEvents.length);
    moreMount.replaceChildren(button(dayLoadingMore ? 'Загрузка…' : remaining > 0 ? `Показать ещё (${number(remaining)})` : 'Показать ещё',
      { symbol: 'arrow', disabled: dayLoadingMore, onclick: () => loadDay(false) }));
  }

  function compareTable(a, b, key) {
    const values = {
      time: item => Date.parse(item.occurredAt) || 0,
      category: item => labelForCategory(item.category),
      action: item => item.actionLabel || item.action || labelForCategory(item.category),
      screenshot: item => item.context?.screenshotId ? 1 : 0,
      details: item => eventTableDetails(item),
      account: item => eventPerson(item),
      session: item => item.session || '',
    };
    const left = values[key](a), right = values[key](b);
    const order = typeof left === 'number' && typeof right === 'number'
      ? left - right : String(left).localeCompare(String(right), 'ru', { numeric: true });
    return tableSort.desc ? -order : order;
  }

  function renderEventTable(canViewScreenshots) {
    const columns = [
      ['time', 'Время'], ['category', 'Категория'], ['action', 'Что произошло'], ['screenshot', 'Снимок'],
      ['details', 'Подробности'], ['account', 'Пользователь'], ['session', 'Сеанс'],
    ];
    const rows = [...dayEvents].sort((a, b) => compareTable(a, b, tableSort.key));
    const heads = columns.map(([key, label]) => h('th', { scope: 'col', 'aria-sort': tableSort.key === key ? (tableSort.desc ? 'descending' : 'ascending') : null },
      h('button', { type: 'button', class: 'ws-sort-button', 'data-sort': key, onclick: () => {
        tableSort = { key, desc: tableSort.key === key ? !tableSort.desc : false };
        renderFeed();
        feed.querySelector(`.ws-sort-button[data-sort="${key}"]`)?.focus();
      } }, label, h('span', { 'aria-hidden': 'true' }, tableSort.key === key ? (tableSort.desc ? ' ↓' : ' ↑') : ' ↕'))));
    const body = rows.map(item => {
      const at = new Date(item.occurredAt);
      const time = Number.isNaN(at.valueOf()) ? '—' : timeFormat.format(at);
      const context = item.context || {};
      let shot = '—';
      if (item.category === 'screen' && context.screenshotId) {
        if (canViewScreenshots) {
          const src = apiPath(`/fleet/devices/${id(device.id)}/screenshots/${id(context.screenshotId)}`);
          shot = h('button', { type: 'button', class: 'ws-thumb-button', title: 'Открыть снимок экрана',
            'aria-label': `Открыть снимок экрана за ${time}`,
            onclick: event => { event.stopPropagation(); openLightbox(item, device); } },
            h('img', { class: 'ws-thumb', src, alt: '', loading: 'lazy', decoding: 'async' }));
        } else shot = h('span', { class: 'ws-muted' }, 'Закрыт');
      }
      const row = h('tr', { class: 'ws-clickable-row', tabindex: '0',
        onclick: () => openEventDialog(item, device, canViewScreenshots, canInvestigate),
        onkeydown: event => {
          if (event.key === 'Enter' || event.key === ' ') {
            event.preventDefault();
            openEventDialog(item, device, canViewScreenshots, canInvestigate);
          }
        } }, [
        h('td', {}, h('time', { datetime: item.occurredAt }, time)),
        h('td', {}, labelForCategory(item.category)),
        h('td', {}, h('strong', {}, val(item.actionLabel || item.action || labelForCategory(item.category)))),
        h('td', {}, shot),
        h('td', { class: 'ws-details-cell' }, eventTableDetails(item)),
        h('td', {}, eventPerson(item)),
        h('td', {}, val(item.session)),
      ]);
      return row;
    });
    return h('div', { class: 'table-scroll ws-telemetry-table' },
      h('table', {}, h('caption', { class: 'sr-only' }, 'События за день'), h('thead', {}, h('tr', {}, heads)),
        h('tbody', {}, body)));
  }

  function renderFeed() {
    const total = selectedCategory ? (dayCategoryMap(selectedDay).get(selectedCategory) || 0) : dayTotalMap(selectedDay);
    feed.classList.toggle('is-table', viewMode === 'table');
    if (dayLoading && !dayEvents.length) {
      feed.replaceChildren(h('div', { class: 'loading', role: 'status' }, 'Загрузка событий…'));
      renderMore(total);
      return;
    }
    if (dayError) {
      feed.replaceChildren(errorMessage(dayError), button('Повторить запрос', { symbol: 'refresh', onclick: () => loadDay(true) }));
      renderMore(total);
      return;
    }
    if (!dayEvents.length) {
      feed.replaceChildren(h('p', { class: 'empty' }, selectedCategory
        ? `За ${capitalize(dayFormat.format(parseDay(selectedDay)))} событий типа «${labelForCategory(selectedCategory)}» нет. Снимите фильтр или выберите другой день.`
        : `За ${capitalize(dayFormat.format(parseDay(selectedDay)))} событий нет. Выберите день с числом в календаре или нажмите «Сегодня».`));
      renderMore(total);
      return;
    }
    if (viewMode === 'table') {
      feed.replaceChildren(h('div', { class: 'ws-table-view' }, renderEventTable(canViewScreenshots)));
    } else {
      feed.replaceChildren(...dayEvents.map(item => {
        const card = eventCard(item, device, canViewScreenshots);
        card.dataset.eventId = item.id;
        card.classList.add('ws-card-clickable');
        card.tabIndex = 0;
        card.title = 'Открыть подробности события';
        card.addEventListener('click', event => {
          if (event.target.closest('a,button,details,summary,input,select,textarea')) return;
          openEventDialog(item, device, canViewScreenshots, canInvestigate);
        });
        card.addEventListener('keydown', event => {
          if ((event.key === 'Enter' || event.key === ' ') && event.target === card) {
            event.preventDefault();
            openEventDialog(item, device, canViewScreenshots, canInvestigate);
          }
        });
        return card;
      }));
    }
    renderMore(total);
  }

  async function loadDay(reset) {
    if (!reset && dayLoadingMore) return;
    const request = ++dayRequest;
    if (reset) {
      dayEvents = [];
      dayEnd = false;
      dayError = null;
      dayLoading = true;
      dayLoadingMore = false;
    } else {
      dayLoadingMore = true;
      renderMore(selectedCategory ? (dayCategoryMap(selectedDay).get(selectedCategory) || 0) : dayTotalMap(selectedDay));
    }
    if (reset) {
      feedback.replaceChildren();
      renderFeed();
    }
    syncMoreButton();
    const limit = pageSize();
    try {
      const query = new URLSearchParams({ subjectDeviceId: device.id,
        from: startOfDay(selectedDay).toISOString(), to: endOfDay(selectedDay).toISOString(), limit: String(limit) });
      if (selectedCategory) query.set('category', selectedCategory);
      if (!reset && dayEvents.length) query.set('before', dayEvents.at(-1).id);
      const items = list(await api(`/events?${query}`));
      if (request !== dayRequest) return;
      if (reset) dayEvents = items;
      else {
        const known = new Set(dayEvents.map(item => item.id));
        dayEvents = [...dayEvents, ...items.filter(item => !known.has(item.id))];
      }
      dayEnd = items.length < limit;
      dayLoading = false;
      dayLoadingMore = false;
      renderFeed();
      renderMore(selectedCategory ? (dayCategoryMap(selectedDay).get(selectedCategory) || 0) : dayTotalMap(selectedDay));
    } catch (error) {
      if (request !== dayRequest) return;
      dayLoading = false;
      dayLoadingMore = false;
      dayError = error;
      renderFeed();
    }
  }

  function syncMoreButton() {
    const total = selectedCategory ? (dayCategoryMap(selectedDay).get(selectedCategory) || 0) : dayTotalMap(selectedDay);
    renderMore(total);
  }

  function groupDialog() {
    const dialog = h('dialog', { class: 'dialog ws-modal ws-group-dialog', 'aria-labelledby': 'ws-group-title' });
    const body = h('div', { class: 'ws-dialog-body stack' });
    const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
    dialog.append(h('div', { class: 'ws-dialog-shell' }, h('header', { class: 'ws-dialog-head' },
      h('div', {}, h('h2', { id: 'ws-group-title' }, 'Группа компьютера'),
        h('p', { class: 'ws-dialog-sub' }, `${device.hostname} · сейчас: ${device.group || 'без группы'}`)), close), body));
    dialog.addEventListener('close', () => dialog.remove(), { once: true });
    document.body.append(dialog);
    dialog.showModal();
    body.append(h('div', { class: 'loading', role: 'status' }, 'Загрузка групп…'));
    void api('/fleet/groups').then(hierarchy => {
      const parents = new Map(list(hierarchy).map(item => [item.name, item.parent]));
      const path = (name) => {
        const names = [name];
        for (let parent = parents.get(name); parent && !names.includes(parent); parent = parents.get(parent)) names.unshift(parent);
        return names.join(' › ');
      };
      const names = [...new Set([...list(hierarchy).map(item => item.name), device.group].filter(Boolean))].sort((a, b) => a.localeCompare(b, 'ru'));
      const choices = { '': 'Без группы', ...Object.fromEntries(names.map(name => [name, path(name)])) };
      const edit = form([field('Группа компьютера', 'group', { choices, value: device.group || '',
        hint: 'Группа без собственной версии политики наследует родительскую, затем общую.' })], 'Сохранить группу', async values => {
        await api(`/devices/${id(device.id)}/group`, { method: 'PATCH', body: { group: values.get('group').trim() } });
        dialog.close();
        if (refresh) await refresh();
      }, { compact: true });
      body.replaceChildren(h('p', { class: 'ws-dialog-lead' }, 'Группа определяет политику сбора и массовые операции обновления.'), edit);
    }).catch(error => {
      body.replaceChildren(errorMessage(error), button('Повторить', { tone: 'quiet', onclick: () => {
        dialog.close();
        groupDialog();
      } }));
    });
  }

  function openInfoDialog() {
    const dialog = h('dialog', { class: 'dialog ws-modal ws-info-dialog', 'aria-labelledby': 'ws-info-title' });
    const overviewPanel = h('section', { id: 'ws-info-panel-overview', class: 'ws-dialog-body', role: 'tabpanel', 'aria-labelledby': 'ws-tab-overview' });
    const appsPanel = h('section', { id: 'ws-info-panel-apps', class: 'ws-dialog-body', role: 'tabpanel', 'aria-labelledby': 'ws-tab-apps', hidden: true });
    const aiPanel = h('section', { id: 'ws-info-panel-ai', class: 'ws-dialog-body', role: 'tabpanel', 'aria-labelledby': 'ws-tab-ai', hidden: true });
    const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
    const state = { overviewLoaded: false, overviewError: null, coverage: null, inventory: null,
      apps: null, appQuery: '', appPage: 1, appLoading: false, appError: null };
    const overviewContent = h('div', { class: 'ws-info-content' });
    const appsContent = h('div', { class: 'ws-info-content' });
    const aiContent = h('div', { class: 'ws-info-content' });
    overviewPanel.append(overviewContent);
    const tabOverview = h('button', { type: 'button', class: 'ws-tab', id: 'ws-tab-overview', role: 'tab',
      'aria-selected': 'true', 'aria-controls': 'ws-info-panel-overview' }, 'Компьютер и пользователи');
    const tabApps = h('button', { type: 'button', class: 'ws-tab', id: 'ws-tab-apps', role: 'tab',
      'aria-selected': 'false', 'aria-controls': 'ws-info-panel-apps' }, 'Установленные приложения');
    const tabAi = h('button', { type: 'button', class: 'ws-tab', id: 'ws-tab-ai', role: 'tab',
      'aria-selected': 'false', 'aria-controls': 'ws-info-panel-ai' }, 'ИИ-клиенты');
    const tabs = h('div', { class: 'ws-tabs', role: 'tablist', 'aria-label': 'Сведения о компьютере' }, tabOverview, tabApps, tabAi);
    const panels = { overview: overviewPanel, apps: appsPanel, ai: aiPanel };
    const tabButtons = { overview: tabOverview, apps: tabApps, ai: tabAi };
    const tabOrder = ['overview', 'apps', 'ai'];
    const showTab = (name) => {
      for (const key of tabOrder) {
        const selected = key === name;
        tabButtons[key].setAttribute('aria-selected', String(selected));
        panels[key].hidden = !selected;
      }
    };
    tabOverview.addEventListener('click', () => showTab('overview'));
    tabApps.addEventListener('click', () => showTab('apps'));
    tabAi.addEventListener('click', () => showTab('ai'));
    tabs.addEventListener('keydown', event => {
      if (event.key !== 'ArrowRight' && event.key !== 'ArrowLeft') return;
      event.preventDefault();
      const current = tabOrder.find(key => tabButtons[key].getAttribute('aria-selected') === 'true') || 'overview';
      const next = tabOrder[(tabOrder.indexOf(current) + (event.key === 'ArrowRight' ? 1 : tabOrder.length - 1)) % tabOrder.length];
      showTab(next);
      tabButtons[next].focus();
    });
    appsPanel.append(appsContent);
    aiPanel.append(aiContent);
    dialog.append(h('div', { class: 'ws-dialog-shell' },
      h('header', { class: 'ws-dialog-head' }, h('div', {},
        h('h2', { id: 'ws-info-title' }, 'Сведения о компьютере'),
        h('p', { class: 'ws-dialog-sub' }, `${device.hostname} · ${device.os} · клиент ${device.version} · ${device.group ? `группа «${device.group}»` : 'общая политика (без группы)'}`)), close),
      tabs, overviewPanel, appsPanel, aiPanel));
    dialog.addEventListener('close', () => dialog.remove(), { once: true });
    document.body.append(dialog);
    dialog.showModal();

    function renderOverview() {
      if (state.overviewError) {
        overviewContent.replaceChildren(errorMessage(state.overviewError),
          button('Повторить запрос', { tone: 'quiet', onclick: () => loadOverview() }));
        return;
      }
      if (!state.overviewLoaded) {
        overviewContent.replaceChildren(h('div', { class: 'loading', role: 'status' }, 'Загрузка сведений о компьютере…'));
        return;
      }
      const hardware = state.inventory?.hardware;
      const inventory = state.inventory?.inventory;
      const accounts = accountsFromCoverage(state.coverage);
      const sources = sourceListFromCoverage(state.coverage);
      const hardwareBlock = hardware ? listDetails([
        ['Архитектура', hardware.architecture || '—'],
        ['Логические процессоры', number(hardware.logicalCpuCount)],
        ['Установленная память', memoryText(hardware.memoryBytes)],
        ['Снимок оборудования', hardware.collectedAt ? date(hardware.collectedAt) : '—'],
      ]) : h('p', { class: 'ws-empty-note' }, 'Снимок оборудования ещё не поступал. Включите категорию «Оборудование Windows» в политике.');
      const deviceBlock = listDetails([
        ['Компьютер', device.hostname], ['Операционная система', device.os || '—'],
        ['Домен', device.hostDomain || 'Не в домене'],
        ['IP-адреса', list(device.ipAddresses).join(', ') || '—'],
        ['Активная учётная запись', device.activeAccount || '—'],
        ['Группа', device.group || 'Не назначена (общая политика)'],
        ['Клиент', `${device.version || '—'} · политика v${device.policyVersion ?? 0}`],
        ['Последний сигнал', device.lastSeen ? date(device.lastSeen) : '—'],
        ['Зарегистрирован', date(device.registeredAt)],
      ]);
      const accountsBlock = accounts.length ? h('ul', { class: 'ws-people' }, accounts.slice(0, 12).map(item => {
        const apps = [...item.applications.entries()].sort((a, b) => b[1] - a[1]).slice(0, 3).map(([name]) => name);
        return h('li', {},
          h('span', { class: 'ws-avatar', 'aria-hidden': 'true' }, icon('users', 16)),
          h('div', { class: 'ws-person-main' }, h('strong', {}, personLabel(item)),
            h('small', {}, [
              item.sessions.size ? `Сеансы: ${[...item.sessions].join(', ')}` : '',
              item.duration ? `наблюдалось ${durationText(item.duration)}` : '',
              apps.length ? `приложения: ${apps.join(', ')}` : '',
            ].filter(Boolean).join(' · '))));
      })) : h('p', { class: 'ws-empty-note' }, 'Учётные записи появятся после событий сеансов или измерений приложений.');
      const sourcesBlock = sources.length ? h('ul', { class: 'ws-sources' }, sources.slice(0, 30).map(item => {
        const status = item.status || (item.revoked ? 'revoked' : item.currentBinding ? 'ready' : '');
        return h('li', {}, h('div', { class: 'ws-source-name' }, h('strong', {}, sourceLabels[item.source] || item.name || item.source),
          item.count > 0 ? h('small', {}, `Событий: ${number(item.count)}`) : null),
        h('span', { class: 'ws-source-state' }, pill(statusLabels[status] || status || '—', statusTone(status))));
      })) : h('p', { class: 'ws-empty-note' }, 'Диагностика источников ещё не поступала.');
      overviewContent.replaceChildren(
        h('div', { class: 'ws-info-grid' },
          h('section', { class: 'ws-info-section' }, h('h3', {}, 'Устройство и сеть'), deviceBlock),
          h('section', { class: 'ws-info-section' }, h('h3', {}, 'Оборудование'), hardwareBlock)),
        h('div', { class: 'ws-info-grid' },
          h('section', { class: 'ws-info-section' }, h('h3', {}, 'Пользователи'),
            h('p', { class: 'ws-section-note' }, `По наблюдениям за последние 30 дней · ${zone}`), accountsBlock),
          h('section', { class: 'ws-info-section' }, h('h3', {}, 'Источники и состояние сбора'), sourcesBlock)),
        h('div', { class: 'ws-info-links' },
          h('p', { class: 'ws-muted' }, `Снимок ПО: ${inventory?.softwareAt ? date(inventory.softwareAt) : 'ещё не поступал'}${inventory?.softwareCount != null ? ` · приложений: ${number(inventory.softwareCount)}` : ''}.`),
          button('Открыть приложения', { tone: 'quiet', symbol: 'software', onclick: () => { showTab('apps'); tabApps.focus(); } }),
          h('p', { class: 'ws-muted' }, `Снимок ИИ-клиентов: ${state.inventory?.ai?.collectedAt ? date(state.inventory.ai.collectedAt) : 'ещё не поступал'}${state.inventory?.ai?.count != null ? ` · найдено: ${number(state.inventory.ai.count)}` : ''}.`),
          button('Открыть ИИ-клиенты', { tone: 'quiet', symbol: 'lock', onclick: () => { showTab('ai'); tabAi.focus(); } })));
      renderAi();
    }

    function renderAi() {
      const snapshot = state.inventory?.ai;
      if (!snapshot) {
        aiContent.replaceChildren(h('p', { class: 'ws-empty-note' }, 'Снимок ИИ-клиентов ещё не поступал. Включите категорию «Контроль ИИ» в политике.'));
        return;
      }
      const kindNames = { desktop: 'Настольное приложение', cli: 'CLI', 'editor-extension': 'Расширение редактора' };
      const rows = list(snapshot.items);
      aiContent.replaceChildren(
        h('p', { class: 'ws-muted' }, `Снимок ИИ-клиентов: ${snapshot.collectedAt ? date(snapshot.collectedAt) : '—'} · найдено: ${number(snapshot.count || 0)}`),
        rows.length ? h('ul', { class: 'ws-apps-list' }, rows.map(item => h('li', {},
          h('div', { class: 'ws-app-main' }, h('strong', { class: 'ws-app-name' }, val(item.name)),
            h('small', { class: 'ws-app-pub' }, kindNames[item.kind] || val(item.kind))),
          h('span', { class: 'ws-app-ver' }, val(item.version || '—')))))
          : h('p', { class: 'ws-empty-note' }, 'ИИ-клиенты не найдены.'));
    }

    async function loadOverview() {
      state.overviewLoaded = false;
      state.overviewError = null;
      renderOverview();
      try {
        const now = new Date();
        const from = new Date(now.valueOf() - 30 * 86_400_000);
        const [inventory, coverage] = await Promise.all([
          api(`/events/workstations/${id(device.id)}?${new URLSearchParams({ q: state.appQuery, page: String(state.appPage) })}`),
          api(`/events/coverage/${id(device.id)}?${new URLSearchParams({ from: from.toISOString(), to: now.toISOString() })}`),
        ]);
        state.inventory = inventory;
        state.coverage = coverage;
        state.overviewLoaded = true;
      } catch (error) { state.overviewError = error; }
      renderOverview();
    }

    function renderApps() {
      if (state.appError) {
        appsContent.replaceChildren(errorMessage(state.appError),
          button('Повторить запрос', { tone: 'quiet', onclick: () => loadApps(state.appQuery, state.appPage) }));
        return;
      }
      if (state.appLoading) {
        appsContent.replaceChildren(h('div', { class: 'loading', role: 'status' }, 'Загрузка установленных приложений…'));
        return;
      }
      const inventory = state.apps?.inventory;
      if (!inventory) { appsContent.replaceChildren(h('p', { class: 'ws-empty-note' }, 'Сведений о приложениях пока нет.')); return; }
      const search = form([field('Поиск по названию приложения', 'q', { type: 'search', maxlength: 180,
        value: state.appQuery, placeholder: 'Например, браузер или офис' })], 'Найти', async values => {
        state.appQuery = values.get('q').trim();
        state.appPage = 1;
        await loadApps(state.appQuery, 1);
      }, { compact: true });
      search.classList.add('ws-app-search');
      const rows = list(inventory.software);
      const listBlock = !inventory.softwareAt
        ? h('p', { class: 'ws-empty-note' }, 'Снимок инвентаризации ещё не поступал. Включите категорию «Установленные приложения Windows» в политике.')
        : rows.length ? h('ul', { class: 'ws-apps-list' }, rows.map(app => h('li', {},
          h('div', { class: 'ws-app-main' }, h('strong', { class: 'ws-app-name' }, val(app.name)),
            app.publisher && h('small', { class: 'ws-app-pub' }, app.publisher)),
          h('span', { class: 'ws-app-ver' }, val(app.version)))))
          : h('p', { class: 'ws-empty-note' }, state.appQuery ? 'По запросу приложений не найдено. Уточните название.' : 'Установленные приложения не найдены.');
      const pageCount = Math.max(1, Math.ceil((inventory.softwareCount || 0) / 50));
      const pager = inventory.softwareCount > 50 ? h('div', { class: 'ws-pager' },
        button('Назад', { symbol: 'back', disabled: inventory.page <= 1, onclick: () => loadApps(state.appQuery, inventory.page - 1) }),
        h('span', {}, `Страница ${number(inventory.page)} из ${number(pageCount)}`),
        button('Далее', { symbol: 'arrow', disabled: inventory.page >= pageCount, onclick: () => loadApps(state.appQuery, inventory.page + 1) })) : null;
      appsContent.replaceChildren(
        h('p', { class: 'ws-muted' }, `Снимок ПО: ${inventory.softwareAt ? date(inventory.softwareAt) : '—'} · приложений: ${number(inventory.softwareCount || 0)}${state.appQuery ? ` · найдено: ${number(inventory.softwareCount || 0)}` : ''}`),
        search, listBlock, pager);
    }

    async function loadApps(query, page) {
      state.appLoading = true;
      state.appError = null;
      state.appQuery = query || '';
      state.appPage = page || 1;
      renderApps();
      try {
        const data = await api(`/events/workstations/${id(device.id)}?${new URLSearchParams({ q: state.appQuery, page: String(state.appPage) })}`);
        state.apps = data;
        if (!state.inventory) state.inventory = data;
      } catch (error) { state.appError = error; }
      state.appLoading = false;
      renderApps();
    }

    renderOverview();
    renderApps();
    renderAi();
    void loadOverview();
    void loadApps('', 1);
  }

  const status = deviceState(device);
  const moreActions = h('details', { class: 'action-menu ws-action-menu' },
    h('summary', { class: 'button quiet ws-more-button', 'aria-label': 'Другие действия', title: 'Другие действия' }, icon('more', 18)),
    h('div', { class: 'action-menu-panel', role: 'menu' },
      canManage && button('Группа', { symbol: 'settings', tone: 'quiet', onclick: () => { moreActions.open = false; groupDialog(); } }),
      h('a', { class: 'button quiet', href: timelineHref({ subjectDeviceId: device.id }), role: 'menuitem',
        onclick: () => { moreActions.open = false; } }, icon('history', 16), 'Хронология'),
      canManage && button('Снимки и очистка', { tone: 'quiet', symbol: 'image', onclick: () => { moreActions.open = false; void openScreenshotsDialog({ device, canViewScreenshots }); } }),
      canManage && button('Видео и звук', { tone: 'quiet', symbol: 'monitor', onclick: () => { moreActions.open = false; void openRecordingsDialog({ device, canPlay: canInvestigate }); } }),
      canManage && button('Удалить компьютер', { tone: 'danger-text', symbol: 'trash', onclick: async () => {
        moreActions.open = false;
        if (await deleteDevice(device, feedback)) location.hash = '#devices';
      } })));
  const closeMore = event => {
    if (!moreActions.open) return;
    if (event.type === 'keydown') {
      if (event.key !== 'Escape') return;
      moreActions.open = false;
      moreActions.querySelector('summary')?.focus();
      return;
    }
    if (!moreActions.contains(event.target)) moreActions.open = false;
  };
  moreActions.addEventListener('toggle', () => {
    document.removeEventListener('pointerdown', closeMore, true);
    document.removeEventListener('keydown', closeMore, true);
    if (moreActions.open) {
      document.addEventListener('pointerdown', closeMore, true);
      document.addEventListener('keydown', closeMore, true);
    }
  });
  const actionButtons = h('div', { class: 'actions ws-actions' },
    button('Сведения о компьютере', { tone: 'primary', symbol: 'monitor', onclick: () => openInfoDialog() }),
    button('Обновить клиент', { symbol: 'releases', onclick: () => void openUpdateDialog({ device, refresh }) }),
    moreActions,
    button('', { symbol: 'refresh', tone: 'quiet', title: 'Обновить сведения', 'aria-label': 'Обновить сведения',
      onclick: () => refresh ? refresh() : location.reload() }));
  const summaryCells = [
    ['Клиент', mono(device.version), 'Версия агента'],
    ['Последний сигнал', device.lastSeen ? date(device.lastSeen) : '—', status[0]],
    ['Политика', `v${device.policyVersion ?? 0}`, device.group ? `Группа: ${device.group}` : 'Общая политика'],
    ['Очередь', number(device.queueDepth || 0), 'Событий к отправке'],
    ['Снимки', number(device.screenshotCount || 0), `${bytesText(device.screenshotBytes)}${device.caseScreenshotCount ? ` · в делах: ${number(device.caseScreenshotCount)}` : ''}`],
    ['Записи', number(device.recordingCount || 0), `${bytesText(device.recordingBytes)}${device.caseRecordingCount ? ` · в делах: ${number(device.caseRecordingCount)}` : ''}`],
    ['Регистрация', device.registeredAt ? date(device.registeredAt) : '—', device.revoked ? 'Регистрация отозвана' : 'Действующая'],
  ];
  const hero = h('section', { class: 'ws-hero', 'aria-labelledby': 'ws-hostname' },
    h('div', { class: 'ws-hero-main' },
      h('div', { class: 'ws-crumb' }, link('Устройства', '#devices', { tone: 'quiet', symbol: 'back' })),
      h('div', { class: 'ws-title-line' }, h('h1', { id: 'ws-hostname', tabindex: '-1' }, device.hostname),
        pill(...status)),
      h('p', { class: 'ws-hero-sub' }, `${device.os || 'Операционная система не указана'} · ${device.group ? `группа «${device.group}»` : 'группа не назначена, действует общая политика'}`),
      h('div', { class: 'ws-identity' },
        h('span', {}, icon('monitor', 13), device.hostDomain ? `Домен: ${device.hostDomain}` : 'Не в домене'),
        h('span', {}, icon('sources', 13), `IP: ${list(device.ipAddresses).join(', ') || '—'}`),
        h('span', {}, icon('users', 13), `Активная запись: ${device.activeAccount || '—'}`)),
      device.error && h('p', { class: 'ws-error-line' }, `Ошибка на станции: ${device.error}`)),
    actionButtons);
  const metrics = h('dl', { class: 'ws-summary-grid' }, summaryCells.map(([label, value, hint]) =>
    h('div', { class: 'ws-summary-item' }, h('dt', {}, label), h('dd', {}, value), h('small', {}, hint))));

  const calendarPanel = h('aside', { class: 'ws-side', id: 'ws-calendar-panel' }, calendarMount);
  const calendarToggleLabel = h('span', {}, calendarCollapsed ? 'Показать календарь' : 'Скрыть календарь');
  const calendarToggle = h('button', { type: 'button', class: 'button quiet ws-calendar-toggle', 'aria-controls': 'ws-calendar-panel',
    'aria-expanded': String(!calendarCollapsed), onclick: () => {
      calendarCollapsed = !calendarCollapsed;
      try { localStorage.setItem('dlp-ws-calendar-collapsed', calendarCollapsed ? '1' : '0'); } catch { /* storage unavailable */ }
      syncCalendar();
    } }, icon('calendar', 16), calendarToggleLabel);
  const telemetry = h('section', { class: `panel ws-telemetry${calendarCollapsed ? ' is-calendar-collapsed' : ''}`, 'aria-labelledby': 'ws-telemetry-title' },
    h('header', { class: 'panel-header ws-telemetry-head' },
      h('div', {}, h('h2', { id: 'ws-telemetry-title' }, 'Телеметрия'),
        h('p', { class: 'ws-telemetry-sub' }, 'Ввод, снимки экрана, страницы и события — по дням.')),
      h('div', { class: 'ws-telemetry-tools' }, calendarToggle, viewToggle, h('span', { class: 'count' }, 'Время в вашем часовом поясе'))),
    h('div', { class: 'ws-telemetry-body' },
      calendarPanel,
      h('div', { class: 'ws-main' },
        h('header', { class: 'ws-day-head' },
          h('div', { class: 'ws-day-title' }, dayTitle, daySummary),
          dayNav),
        chipsMount,
        feedback,
        feed,
        moreMount)));
  function syncCalendar() {
    calendarPanel.hidden = calendarCollapsed;
    telemetry.classList.toggle('is-calendar-collapsed', calendarCollapsed);
    calendarToggle.setAttribute('aria-expanded', String(!calendarCollapsed));
    calendarToggle.title = calendarCollapsed ? 'Показать календарь' : 'Свернуть календарь';
    calendarToggleLabel.textContent = calendarCollapsed ? 'Показать календарь' : 'Скрыть календарь';
  }
  syncCalendar();

  main.replaceChildren(hero, metrics, telemetry);
  renderCalendar();
  renderDayHeader();
  renderFeed();
  await loadMonth(month, { keepSelection: true });
  if (!dayTotalMap(selectedDay)) {
    const activeDays = [...monthActivity.keys()].filter(key => dayTotalMap(key) > 0).sort();
    if (activeDays.length) {
      selectedDay = activeDays.at(-1);
      renderCalendar();
    }
  }
  dayTitle.textContent = capitalize(dayFormat.format(parseDay(selectedDay)));
  renderDayHeader();
  await loadDay(true);
}
