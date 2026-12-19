import { api, button, confirmAction, copy, date, disclosure, errorMessage, field, form, h, id, link, list,
  listDetails, metadata, mono, panel, pill, severityNames, table, title, val } from './ui.js';
import { categoryName, commonCategories, deviceGroupForm } from './pages.js';
import { directoryCaField, directoryProfile } from './directory-profile.js';
import { browserBindingEditor } from './browser-binding.js';
import { incidentDelivery } from './integration-actions.js';
import { openAddToCaseDialog } from './case-link.js';

const sourceTypes = { browser: 'Браузер', wef: 'Windows Event Forwarding', directory: 'Каталог',
  corporate: 'Корпоративная система', security: 'Система информационной безопасности', exchange: 'Exchange Server',
  keycloak: 'Keycloak Admin Events', 'document-gateway': 'Документный шлюз S3',
  'postfix-milter': 'Проверка вложений Postfix' };
const supportedFields = {
  action: 'Действие', result: 'Результат', source: 'Источник', account: 'Учётная запись', provider: 'Поставщик событий',
  channel: 'Канал', domain: 'Домен', application: 'Имя приложения', processName: 'Имя процесса',
  eventId: 'Идентификатор события источника', logonType: 'Тип входа', targetAccount: 'Целевая учётная запись',
  status: 'Статус', reason: 'Причина', ruleId: 'Идентификатор правила', protocol: 'Протокол',
  sha256: 'Контрольная сумма SHA-256', policyVersion: 'Версия политики', sourceState: 'Состояние источника',
  messageText: 'Текст сообщения (корпоративный источник, почта, мессенджер)', searchQuery: 'Поисковый запрос корпоративного источника',
  commandText: 'Текст команды корпоративного источника',
  documentText: 'Извлечённый текст документа', documentMedia: 'Тип документа', documentBytes: 'Размер документа в байтах',
  keyboardText: 'Введённый текст', clipboardText: 'Текст из буфера обмена',
  scriptText: 'Команда или сценарий PowerShell',
  commandLine: 'Командная строка процесса',
  clipboardFileCount: 'Число файлов в буфере обмена', clipboardFileNames: 'Имена файлов в буфере обмена',
  clipboardImageWidth: 'Ширина изображения из буфера', clipboardImageHeight: 'Высота изображения из буфера',
  clipboardImageBytes: 'Размер изображения из буфера, байт', clipboardImageSha256: 'SHA-256 изображения из буфера',
  screenshotId: 'Идентификатор снимка экрана',
  recordingId: 'Идентификатор видеозаписи или аудиозаписи', durationMs: 'Длительность записи, мс',
  format: 'Формат записи (dlpmedia, wav)', frames: 'Число кадров записи', target: 'Область записи (screen, window)',
  wmClass: 'WM_CLASS окна Linux', tty: 'Терминал или история команд', logPath: 'Путь лог-файла',
  logLine: 'Строка лог-файла', commandText: 'Команда терминала Linux/macOS',
  pageUrl: 'Адрес страницы', requestUrl: 'Адрес запроса', requestStatus: 'Код или состояние запроса',
  requestType: 'Тип ресурса', requestMethod: 'Метод запроса', requestError: 'Ошибка запроса',
  subject: 'Тема письма', sender: 'Отправитель', recipients: 'Получатели', attachmentCount: 'Число вложений',
  attachmentNames: 'Имена вложений', remoteAddress: 'Удалённый IP-адрес', remotePort: 'Удалённый порт', localAddress: 'Локальный IP-адрес',
  networkService: 'Служба (http, https, smtp, imap, vpn, p2p…)', queryType: 'Тип DNS-запроса',
  fileName: 'Имя файла', fileSize: 'Размер файла, байт', mediaType: 'Тип файла', direction: 'Направление',
  service: 'Сервис или узел', formAction: 'Адрес отправки формы', formMethod: 'Метод формы',
  formFieldCount: 'Число полей формы', formFields: 'Типы полей формы',
  initiatorPid: 'PID инициатора (ETW)', initiatorApplication: 'Приложение-инициатор (ETW)',
  initiatorSource: 'Источник атрибуции инициатора',
};
const modes = { equals: 'Точное совпадение', contains: 'Содержит', regex: 'Регулярное выражение', dictionary: 'Словарь',
  detector: 'Встроенный детектор (ru-inn, ru-snils, bank-card, email, password-like)' };
const logicNames = { all: 'Все условия (И)', any: 'Любое условие (ИЛИ)' };
const statuses = { new: 'Новый', review: 'На рассмотрении', resolved: 'Решён' };
const priorities = { low: 'Низкий', medium: 'Средний', high: 'Высокий', critical: 'Критический' };
const priorityTone = { low: 'neutral', medium: 'info', high: 'warn', critical: 'bad' };
const severity = { low: 'neutral', medium: 'info', high: 'warn', critical: 'bad' };
const severityPill = (value) => pill(severityNames[value] || val(value), severity[value]);

export async function sources(main, { refresh }) {
  const [items, integrations] = await Promise.all([api('/sources').then(list), api('/integrations').then(list)]);
  const destinations = new Map(integrations.filter(item => item.kind === 's3').map(item => [item.id, item.name]));
  const feedback = h('div', { role: 'status' });
  const exchangeScope = field('Код области Exchange', 'exchangeScope', {
    maxlength: 48, pattern: '[a-z0-9][a-z0-9._\\-]{0,47}', autocomplete: 'off',
    hint: 'Укажите согласованный код, например audit-inbox-a.',
  });
  const destination = field('Хранилище назначения', 'destinationId', {
    choices: Object.fromEntries([['', 'Выберите S3-хранилище'], ...destinations]),
  });
  const create = form([field('Название источника', 'name', { required: true, maxlength: 120 }),
    field('Тип источника', 'kind', { choices: sourceTypes, required: true }), exchangeScope, destination], 'Зарегистрировать источник', async (values) => {
    const result = await api('/sources', { method: 'POST', body: Object.fromEntries(values) });
    const copied = h('small', { role: 'status' });
    create.replaceWith(h('section', { class: 'mfa-key' }, h('h3', {}, 'Данные зарегистрированного источника'),
      h('p', {}, 'Сохраните ключ в защищённом месте. После закрытия значение больше не отображается.'),
      listDetails([['Идентификатор', mono(result.deviceId)], ['Ключ доступа', h('span', { class: 'mfa-value' }, mono(result.deviceToken))]]),
      h('div', { class: 'actions' }, button('Скопировать ключ', { onclick: () => copy(result.deviceToken, copied) }),
        button('Ключ сохранён', { tone: 'primary', onclick: refresh })), copied));
    main.querySelector('.mfa-key button').focus();
  });
  function showSettings() {
    const kind = create.elements.kind.value;
    for (const [field, name, active] of [
      [exchangeScope, 'exchangeScope', kind === 'exchange'],
      [destination, 'destinationId', kind === 'document-gateway'],
    ]) {
      field.hidden = !active;
      create.elements[name].required = active;
      create.elements[name].disabled = !active;
    }
  }
  create.elements.kind.addEventListener('change', showSettings);
  showSettings();
  const rows = items.map((item) => {
    const name = item.name || item.hostname || item.id;
    const kind = item.sourceKind || item.kind || item.sourceStatus?.kind;
    const lastContact = item.lastSeen === item.registeredAt ? null : item.lastSeen;
    const revoke = !item.revoked && button('Отозвать', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Отозвать источник?', `${name} больше не сможет отправлять события.`, 'Отозвать источник')) return;
      try { await api(`/devices/${id(item.id)}/revoke`, { method: 'POST' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } });
    const binding = item.browserBinding;
    const bindingCaption = kind === 'browser' && !item.revoked && (binding?.active ? `Привязан к ${binding.hostname}`
      : binding ? 'Регистрация Windows отозвана' : 'Без привязки к Windows');
    const caption = kind === 'exchange' ? (item.lastEventReceivedAt ? `Последний приём журнала · ${date(item.lastEventReceivedAt)}`
      : 'Записи журнала ещё не приняты') : bindingCaption;
    return [h('div', { class: 'cell-stack' }, h('strong', {}, name), caption && h('small', {}, caption)),
      sourceTypes[kind] || val(kind), mono(item.id), date(lastContact),
      pill(item.revoked ? 'Отозван' : 'Зарегистрирован', item.revoked ? 'bad' : 'good'),
      disclosure('Сведения', [kind === 'exchange' && listDetails([['Код области Exchange', item.exchangeScope]]),
        kind === 'document-gateway' && listDetails([['Хранилище назначения', destinations.get(item.destinationId) || 'Недоступно']]),
        item.sourceStatus && metadata(item.sourceStatus), !item.revoked && deviceGroupForm(item, refresh),
        kind === 'browser' && !item.revoked && browserBindingEditor(item, refresh), revoke])];
  });
  main.replaceChildren(title('Источники аудита', 'Зарегистрируйте внешнюю систему для передачи разрешённых событий.'), feedback,
    disclosure('Новый источник', create), panel('Подключения', table('Источники аудита',
      ['Название', 'Тип', 'Идентификатор', 'Последняя активность', 'Статус', 'Управление'], rows,
      'Источники ещё не зарегистрированы.')));
}

function ruleCondition() {
  return h('div', { class: 'rule-condition' }, field('Поле', 'field', { choices: supportedFields, required: true }),
    field('Сравнение', 'mode', { choices: modes, value: 'contains' }),
    field('Значение или шаблон', 'pattern', { type: 'textarea', rows: 2, required: true, maxlength: 8192,
      hint: 'Словарь — по одному слову в строке. Детектор — имя: ru-inn, ru-snils, bank-card, email или password-like.' }));
}

function setRuleCondition(container, condition = {}) {
  container.querySelector('[name=field]').value = condition.field || 'action';
  container.querySelector('[name=mode]').value = condition.mode || 'contains';
  container.querySelector('[name=pattern]').value = condition.pattern || '';
}

export async function rules(main, { refresh }) {
  const [items, presets] = await Promise.all([api('/rules').then(list), api('/rules/presets').then(list)]);
  const feedback = h('div', { role: 'status' });
  const extra = h('div', { class: 'stack' });
  const primary = ruleCondition();
  const add = button('Добавить условие', { symbol: 'plus', onclick: () => appendCondition() });
  function appendCondition(condition) {
    if (extra.children.length >= 7) return;
    const remove = button('Убрать условие', { tone: 'quiet', onclick: () => {
      group.remove();
      add.disabled = false;
      add.focus();
    } });
    const group = h('fieldset', { class: 'rule-group' }, h('legend', {}, 'Дополнительное условие'), ruleCondition(), remove);
    if (condition) setRuleCondition(group, condition);
    extra.append(group);
    add.disabled = extra.children.length >= 7;
  }
  const effect = field('Действие шлюза', 'effect', {
    choices: { detect: 'Зарегистрировать инцидент', block: 'Остановить передачу и зарегистрировать инцидент' },
  });
  const create = form([
    field('Название правила', 'label', { maxlength: 120, required: true }),
    h('div', { class: 'field-row' }, field('Категория', 'category', { choices: { '': 'Все категории', ...commonCategories } }),
      field('Критичность', 'severity', { choices: severityNames, value: 'medium' })),
    h('div', { class: 'field-row' }, field('Логика условий', 'logic', { choices: logicNames, value: 'all' }),
      field('Группа правила', 'group', { maxlength: 80, hint: 'Необязательная подпись для группировки в списке.' })),
    field('Описание правила', 'description', { type: 'textarea', rows: 2, maxlength: 360 }),
    effect,
    h('fieldset', { class: 'rule-group' }, h('legend', {}, 'Основное условие'), primary), extra,
    h('div', { class: 'actions' }, add)], 'Создать правило', async (values) => {
    await api('/rules', { method: 'POST', body: draftBody(values) });
    await refresh();
  });
  function draftBody(values) {
    const fields = values.getAll('field');
    const comparisons = values.getAll('mode');
    const patterns = values.getAll('pattern');
    const [first, ...conditions] = fields.map((fieldName, index) => ({
      field: fieldName, mode: comparisons[index], pattern: patterns[index] }));
    return { ...first, conditions, label: values.get('label'), category: values.get('category'),
      severity: values.get('severity'), effect: values.get('effect') || 'detect', logic: values.get('logic'),
      group: values.get('group') || '', description: values.get('description') || '' };
  }
  function showEffect() {
    effect.hidden = create.elements.category.value !== 'file';
    create.elements.effect.disabled = effect.hidden;
  }
  create.elements.category.addEventListener('change', showEffect);
  showEffect();
  const presetControl = field('Готовый шаблон', 'rulePreset', {
    choices: { '': 'Выберите шаблон…', ...Object.fromEntries(presets.map(item => [item.key, item.label])) },
    hint: 'Шаблон заполнит форму, после чего её можно изменить и проверить на событиях.',
  });
  const presetSelect = presetControl.querySelector('select');
  presetSelect.addEventListener('change', () => {
    const preset = presets.find(item => item.key === presetSelect.value);
    if (!preset) return;
    create.elements.label.value = preset.label;
    create.elements.category.value = preset.category;
    create.elements.severity.value = preset.severity;
    create.elements.logic.value = preset.logic;
    create.elements.group.value = 'Типовые правила';
    create.elements.description.value = preset.description || '';
    create.elements.effect.value = 'detect';
    showEffect();
    setRuleCondition(primary, preset);
    extra.replaceChildren();
    add.disabled = false;
    for (const condition of list(preset.conditions)) appendCondition(condition);
    presetSelect.focus();
  });
  const simulation = h('div', { role: 'status' });
  const check = button('Проверить на событиях', { onclick: async () => {
    check.disabled = true;
    simulation.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Проверка событий…'));
    try {
      const result = await api('/rules/simulate', { method: 'POST', body: draftBody(new FormData(create)) });
      const samples = list(result.samples);
      simulation.replaceChildren(
        h('p', {}, `Проверено событий: ${result.checkedCount}. Совпало: ${result.matched}.` +
          (result.truncated ? ' Учтены последние события выборки.' : '')),
        samples.length > 0 && h('ul', { class: 'condition-list' }, samples.slice(0, 5).map(sample =>
          h('li', {}, date(sample.occurredAt), ' · ', val(sample.eventHostname), ' · ',
            val(sample.accountName || sample.account || ''), ' · ', val(sample.actionLabel)))),
        samples.length > 0 && h('small', { class: 'subtle' }, 'Показаны первые совпадения; правило не сохранено.'));
    } catch (error) { simulation.replaceChildren(errorMessage(error)); }
    finally { check.disabled = false; }
  } });
  const rows = items.map((item) => {
    const conditions = [item, ...list(item.conditions)].map((clause) => h('li', {},
      `${supportedFields[clause.field] || clause.field} · ${modes[clause.mode] || clause.mode} · `, mono(clause.pattern)));
    const disable = item.enabled && button('Отключить', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Отключить правило?', `Новые события больше не будут проверяться правилом «${item.label}».`, 'Отключить правило')) return;
      try { await api(`/rules/${id(item.id)}/disable`, { method: 'POST' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } });
    return [h('div', { class: 'cell-stack' }, h('strong', {}, item.label),
      item.builtin && h('small', {}, 'Встроенное правило'),
      item.group && h('small', {}, item.group),
      item.effect === 'block' && h('small', {}, 'Останавливает передачу')),
      item.category ? categoryName(item.category) : 'Все категории', severityPill(item.severity),
      pill(item.enabled ? 'Включено' : 'Выключено', item.enabled ? 'good' : 'neutral'),
      disclosure('Условия', [item.description && h('p', {}, item.description),
        h('small', {}, `Логика: ${logicNames[item.logic] || logicNames.all}`),
        h('ul', { class: 'condition-list' }, conditions), disable])];
  });
  main.replaceChildren(title('Правила анализа',
    'Инцидент возникает, когда событие соответствует всем условиям (И) или хотя бы одному условию (ИЛИ). Встроенные правила поставляются включёнными и могут быть отключены.'), feedback,
    disclosure('Новое правило', [presetControl, create, h('div', { class: 'actions' }, check), simulation]),
    panel('Условия выявления', table('Правила анализа',
      ['Правило', 'Категория', 'Критичность', 'Статус', 'Настройка'], rows, 'Правила ещё не созданы.')));
}

export async function incidents(main, { refresh }) {
  const params = new URLSearchParams(location.hash.split('?')[1] || '');
  const eventId = params.get('eventId');
  const archived = params.get('archived') === '1';
  const query = new URLSearchParams();
  if (eventId) query.set('eventId', eventId);
  query.set('archived', archived ? 'true' : 'false');
  const [items, connectors, stats] = await Promise.all([
    api(`/incidents?${query}`).then(list), api('/integration-actions').then(list),
    api('/incidents/stats').catch(() => null),
  ]);
  const setStatus = async (item, status, message) => {
    try {
      await api(`/incidents/${id(item.id)}/status`, { method: 'POST', body: { status } });
      await refresh();
    } catch (error) { message.replaceChildren(errorMessage(error)); }
  };
  const archive = async (item, restore, message) => {
    try {
      await api(`/incidents/${id(item.id)}/${restore ? 'restore' : 'archive'}`, { method: 'POST' });
      await refresh();
    } catch (error) { message.replaceChildren(errorMessage(error)); }
  };
  const rows = items.map((item) => {
    const message = h('div', { role: 'status' });
    const comments = list(item.comments);
    const quick = h('div', { class: 'actions' },
      item.status === 'new' && button('Взять в работу', { onclick: () => void setStatus(item, 'review', message) }),
      item.status !== 'resolved' && button('Решён', { onclick: () => void setStatus(item, 'resolved', message) }),
      item.status !== 'new' && button('Открыть заново', { tone: 'quiet', onclick: () => void setStatus(item, 'new', message) }));
    const archiveButton = button(archived ? 'Восстановить' : 'В архив', { tone: 'quiet',
      onclick: () => void archive(item, archived, message) });
    return [
      h('input', { type: 'checkbox', name: 'incidentIds', value: item.id, 'aria-label': `Выбрать инцидент ${item.label}` }),
      date(item.createdAt),
      h('div', { class: 'cell-stack' }, h('strong', {}, val(item.label)), h('small', {}, val(item.action)),
        item.group && h('small', {}, `Группа: ${item.group}`),
        item.assignee && h('small', {}, `Ответственный: ${item.assignee}`)),
      h('div', { class: 'cell-stack' }, severityPill(item.severity),
        pill(priorities[item.priority] || val(item.priority), priorityTone[item.priority] || 'neutral')),
      pill(statuses[item.status] || val(item.status), item.status === 'resolved' ? 'good' : 'info'),
      disclosure('Открыть', [
        h('div', { class: 'actions' },
          button('В дело', { tone: 'primary', symbol: 'plus', onclick: () => openAddToCaseDialog({
            event: { id: item.eventId, occurredAt: item.occurredAt || item.createdAt, action: item.action,
              actionLabel: item.label, category: 'Инцидент' },
          }) }),
          link('Хронология устройства', `#events?deviceId=${id(item.deviceId)}`, { tone: 'quiet', symbol: 'arrow' }),
          archiveButton),
        h('div', { class: 'incident-quick' }, h('small', {}, 'Изменить статус в один клик:'), quick), message,
        listDetails([['Событие', mono(item.eventId)], ['Устройство', mono(item.deviceId)],
          ['Ответственный', val(item.assignee)], ['Приоритет', priorities[item.priority] || val(item.priority)],
          ['Группа', val(item.group)], ['Обновлён', date(item.updatedAt)],
          ['Закрыт', item.closedAt ? date(item.closedAt) : '—'], ['Решение', val(item.resolution)]]),
        archived && listDetails([['В архиве с', date(item.archivedAt)], ['Кто архивировал', val(item.archivedBy)]]),
        incidentDelivery(item, connectors),
        form([
          h('div', { class: 'field-row' },
            field('Статус', 'status', { choices: statuses, value: item.status }),
            field('Приоритет', 'priority', { choices: priorities, value: item.priority || 'medium' })),
          field('Группа или очередь', 'group', { value: item.group || '', maxlength: 80 }),
          field('Ответственный', 'assignee', { value: item.assignee || '', maxlength: 160 }),
          field('Решение', 'resolution', { type: 'textarea', rows: 3, maxlength: 4000, value: item.resolution || '' }),
        ], 'Сохранить инцидент', async (values) => {
          await api(`/incidents/${id(item.id)}/status`, { method: 'POST', body: {
            status: values.get('status'), assignee: values.get('assignee'), resolution: values.get('resolution'),
            priority: values.get('priority'), group: values.get('group'),
          } });
          await refresh();
        }),
        h('section', { class: 'incident-comments' }, h('h3', {}, `Комментарии · ${comments.length}`),
          comments.length ? h('ul', { class: 'comment-list' }, comments.map(comment => h('li', {},
            h('small', {}, `${comment.author} · ${date(comment.createdAt)}`),
            h('p', {}, comment.body)))) : h('p', { class: 'subtle' }, 'Комментариев пока нет.'),
          form([field('Комментарий', 'text', { type: 'textarea', rows: 2, required: true, maxlength: 4000 })],
            'Добавить комментарий', async (values) => {
              await api(`/incidents/${id(item.id)}/comments`, { method: 'POST', body: { text: values.get('text') } });
              await refresh();
            }, { compact: true }))])];
  });
  const bulkForm = form([
    field('Массовое действие', 'action', { choices: { status: 'Изменить статус', priority: 'Изменить приоритет',
      assignee: 'Назначить ответственного', group: 'Назначить группу', archive: 'В архив', restore: 'Восстановить' } }),
    field('Значение', 'value', { maxlength: 160, placeholder: 'Например: high, review или имя ответственного',
      hint: 'Для статуса: new, review, resolved. Для приоритета: low, medium, high, critical. Для архива и восстановления значение не нужно.' }),
  ], 'Применить к отмеченным', async (values) => {
    const ids = [...main.querySelectorAll('input[name="incidentIds"]:checked')].map(control => control.value);
    if (!ids.length) throw new Error('Отметьте хотя бы один инцидент в таблице.');
    await api('/incidents/bulk', { method: 'POST', body: {
      ids, action: values.get('action'), value: (values.get('value') || '').trim(),
    } });
    await refresh();
  }, { compact: true });
  const cards = stats ? [
    ['Всего за 30 дней', stats.total], ['Открытые', stats.open], ['Решённые', stats.resolved],
    ['Критические', stats.critical], ['В архиве', stats.archived],
  ].map(([label, value]) => h('article', { class: 'summary-kpi' },
    h('span', { class: 'summary-kpi-label' }, label), h('strong', { class: 'summary-kpi-value' }, Number(value || 0).toLocaleString('ru-RU')))) : [];
  const toggle = archived
    ? link('Активные инциденты', '#incidents', { tone: 'quiet', symbol: 'arrow' })
    : link('Архив инцидентов', '#incidents?archived=1', { tone: 'quiet', symbol: 'arrow' });
  main.replaceChildren(
    title(archived ? 'Архив инцидентов' : 'Инциденты',
      eventId ? 'Срабатывания правил на выбранном событии.' : 'Срабатывания правил, назначение ответственных и контроль обработки.',
      toggle, eventId ? link('Все инциденты', '#incidents', { tone: 'quiet' }) : null,
      button('Обновить', { symbol: 'refresh', onclick: refresh })),
    cards.length ? h('div', { class: 'summary-kpis' }, cards) : null,
    !archived && disclosure('Массовые действия', [h('p', { class: 'subtle' }, 'Отметьте нужные строки в таблице и выберите действие.'), bulkForm]),
    panel('Срабатывания', table('Инциденты',
      ['Выбор', 'Создан', 'Правило и событие', 'Важность', 'Статус', 'Управление'], rows,
      archived ? 'Архив инцидентов пуст.' : 'Срабатываний правил пока нет.')));
}

export async function retention(main, { refresh }) {
  const items = list(await api('/retention-rules'));
  const idInput = h('input', { type: 'hidden', name: 'id' });
  const nameField = field('Название правила', 'name', { required: true, maxlength: 120 });
  const categoryField = field('Категория событий', 'category', { required: true,
    choices: Object.fromEntries(Object.entries(commonCategories).filter(([key]) => key !== 'screen-events' && key !== 'screen-continuous')) });
  const daysField = field('Срок хранения, дней', 'days', { type: 'number', required: true, min: 1, max: 3650 });
  const enabledField = field('Правило включено', 'enabled', { choices: { true: 'Да', false: 'Нет' }, value: 'true' });
  const create = form([idInput, nameField, categoryField, daysField, enabledField], 'Сохранить правило', async values => {
    const body = { name: values.get('name'), category: values.get('category'), days: Number(values.get('days')),
      enabled: values.get('enabled') === 'true' };
    const existing = values.get('id');
    if (existing) await api(`/retention-rules/${id(existing)}`, { method: 'PATCH', body });
    else await api('/retention-rules', { method: 'POST', body });
    await refresh();
  });
  function edit(item) {
    idInput.value = item.id;
    nameField.querySelector('input').value = item.name;
    categoryField.querySelector('select').value = item.category;
    daysField.querySelector('input').value = item.days;
    enabledField.querySelector('select').value = item.enabled ? 'true' : 'false';
    create.scrollIntoView({ behavior: 'smooth', block: 'center' });
  }
  const rows = items.map(item => [
    h('strong', {}, item.name), categoryName(item.category), `${item.days} дн.`,
    pill(item.enabled ? 'Включено' : 'Выключено', item.enabled ? 'good' : 'neutral'),
    h('div', { class: 'actions' },
      button('Изменить', { tone: 'quiet', onclick: () => edit(item) }),
      button('Удалить', { tone: 'danger-text', onclick: async () => {
        if (!await confirmAction('Удалить правило хранения?',
          `Для категории «${categoryName(item.category)}» снова будет действовать срок из настроек системы.`, 'Удалить правило')) return;
        try { await api(`/retention-rules/${id(item.id)}`, { method: 'DELETE' }); await refresh(); }
        catch (error) { create.querySelector('.form-message').replaceChildren(errorMessage(error)); }
      } })),
  ]);
  main.replaceChildren(title('Хранение данных',
    'Сроки хранения по категориям событий. Если для категории правило не задано, применяются сроки из настроек системы. Связанные с расследованиями и открытыми инцидентами события не удаляются.',
    button('Обновить', { symbol: 'refresh', onclick: refresh })),
    disclosure('Правило хранения', [create, h('p', { class: 'subtle' }, 'Повторное сохранение правила для той же категории обновляет существующее правило.')]),
    panel('Правила по категориям', table('Правила хранения',
      ['Название', 'Категория', 'Срок', 'Статус', 'Управление'], rows, 'Правил по категориям пока нет.')));
}

const integrationTypes = { ldaps: 'Каталог AD по LDAPS', smtp: 'SMTP с STARTTLS', exchange: 'HTTPS-интерфейс Exchange',
  syslog: 'Syslog/CEF по TLS', s3: 'S3-совместимое хранилище', ollama: 'Локальный API Ollama',
  webhook: 'Webhook (HTTPS)' };
const schemes = { ldaps: 'ldaps', smtp: 'smtp', syslog: 'tls' };
const integrationStatus = (value) => value === 'ok' ? pill('Связь подтверждена', 'good')
  : value === 'error' ? pill('Ошибка проверки', 'bad') : pill('Не проверено');
const probeStages = { address: 'Адрес каталога', bind: 'TLS и служебный вход', search: 'Чтение Base DN', complete: 'Чтение Base DN подтверждено' };
const integrationOperations = { incident_notice: 'Уведомление об инциденте', incident_syslog: 'Отправка события в SIEM',
  document_delivery: 'Передача проверенного документа',
  material_analysis: 'Анализ материала', material_s3_copy: 'Сохранение копии в S3', material_s3_read: 'Чтение копии из S3',
  directory_sync: 'Синхронизация каталога', saved_report: 'Рассылка отчёта', webhook_delivery: 'Доставка Webhook' };

export async function integrations(main, { refresh, session }) {
  const items = list(await api('/integrations'));
  const liveFeedback = h('div', { role: 'status' });
  const kindControl = field('Тип интеграции', 'kind', { choices: integrationTypes });
  const parameters = h('div', { class: 'stack' });
  const renderParameters = () => {
    const kind = kindControl.querySelector('select').value;
    const scheme = schemes[kind] || 'https';
    const identity = !['syslog', 'webhook'].includes(kind);
    const needAuth = ['ldaps', 's3'].includes(kind);
    parameters.replaceChildren(field(kind === 'ldaps' ? 'Адрес контроллера домена' : 'Адрес службы', 'endpoint', { type: 'url', required: true, maxlength: 800,
      placeholder: kind === 'ldaps' ? 'ldaps://dc01.example.org:636' : kind === 'webhook' ? 'https://hooks.example.org/dlpsimple' : `${scheme}://server.example.org`,
      hint: kind === 'ldaps' ? 'Используйте служебную запись с правом чтения. DNS-имя должно совпадать с именем в сертификате контроллера домена.'
        : kind === 'webhook' ? 'HTTPS-адрес приёмника событий. Подпись HMAC-SHA256 передаётся в заголовке X-DLP-Signature.' : `Схема подключения ${scheme}://.` }), ...(identity ? [h('div', { class: 'field-row' },
      field(kind === 'ldaps' ? 'Служебное имя (Bind DN или UPN)' : kind === 's3' ? 'Ключ доступа' : 'Учётная запись',
        'username', { required: needAuth, maxlength: 512, autocomplete: 'off' }),
      field(kind === 's3' ? 'Секретный ключ' : 'Пароль или секрет', 'password', { type: 'password', required: needAuth, maxlength: 512, autocomplete: 'new-password' }))] : []),
    ...(kind === 'webhook' ? [field('Секрет подписи (HMAC-SHA256)', 'password', { type: 'password', required: true,
      minlength: 16, maxlength: 128, autocomplete: 'new-password',
      hint: 'Не менее 16 символов. Не отображается после сохранения.' })] : []),
    ...(kind === 'ldaps' ? [field('Base DN проверяемой области', 'scope', { placeholder: 'DC=example,DC=org', maxlength: 512, required: true,
      hint: 'Укажите точную запись, на которую у служебной учётной записи есть право чтения.' })] : []),
    ...(['ldaps', 'syslog'].includes(kind) ? [disclosure(kind === 'ldaps' ? 'УЦ этого профиля' : 'УЦ приёмника Syslog',
      [h('p', { class: 'subtle' }, kind === 'ldaps'
        ? 'Оставьте поле пустым, чтобы использовать системные УЦ.'
        : 'Проверка TLS-сертификата Syslog по частному УЦ. Пустое поле использует системные УЦ.'), directoryCaField()])] : []),
    ...(kind === 'smtp' ? [h('div', { class: 'field-row' }, field('Отправитель тестового письма', 'scope', { type: 'email', required: true, maxlength: 512 }),
      field('Получатель тестового письма', 'target', { type: 'email', required: true, maxlength: 512 }))] : []),
    ...(kind === 's3' ? [h('div', { class: 'field-row' }, field('Бакет', 'scope', { required: true, maxlength: 512 }),
      field('Ключ тестового объекта', 'target', { maxlength: 512 }))] : []),
    ...(kind === 'ollama' ? [field('Разрешённая модель', 'target', { placeholder: 'model:tag', maxlength: 512,
      hint: 'Точное имя модели на сервере Ollama для анализа материалов дела.' })] : []));
  };
  kindControl.addEventListener('change', renderParameters);
  renderParameters();
  const create = form([field('Название интеграции', 'name', { required: true, maxlength: 128 }), kindControl, parameters],
    'Добавить интеграцию', async (values) => {
      await api('/integrations', { method: 'POST', body: Object.fromEntries(values) });
      await refresh();
    });
  const rows = items.map((item) => {
    const resultNote = (result) => [integrationStatus(result.status), result.stage && h('small', {}, probeStages[result.stage] || result.stage),
      result.message && h('small', {}, result.message)];
    const status = h('div', { class: 'cell-stack' }, resultNote(item));
    const tested = h('span', {}, date(item.testedAt));
    const check = button('Проверить', { onclick: async (event) => {
      const control = event.currentTarget;
      if (['smtp', 'syslog'].includes(item.kind) && !await confirmAction('Проверить подключение?', item.kind === 'smtp'
        ? 'Сервер отправит тестовое письмо указанному получателю.' : 'Сервер отправит синтетическое CEF-сообщение через Syslog по TLS.', 'Выполнить проверку')) return;
      control.disabled = true;
      try {
        const result = await api(`/integrations/${id(item.id)}/test`, { method: 'POST' });
        status.replaceChildren(...resultNote(result).filter(Boolean));
        tested.textContent = date(new Date());
        liveFeedback.replaceChildren(h('p', { class: `notice ${result.status === 'ok' ? 'success' : 'error'}` }, item.name, '. ', result.message));
      } catch (error) { liveFeedback.replaceChildren(errorMessage(error)); }
      finally { control.disabled = false; }
    } });
    const remove = button('Удалить', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Удалить интеграцию?', `Настройки «${item.name}» будут удалены.`, 'Удалить интеграцию')) return;
      try { await api(`/integrations/${id(item.id)}`, { method: 'DELETE' }); await refresh(); }
      catch (error) { liveFeedback.replaceChildren(errorMessage(error)); }
    } });
    const flow = item.flowAt ? h('div', { class: 'cell-stack' },
      pill(item.flowStatus === 'ok' ? 'Обмен подтверждён' : 'Ошибка обмена', item.flowStatus === 'ok' ? 'good' : 'bad'),
      h('small', {}, integrationOperations[item.flowOperation] || item.flowOperation),
      h('small', {}, date(item.flowAt)))
      : ['smtp', 'syslog', 'ollama', 's3', 'ldaps', 'webhook'].includes(item.kind) ? 'Обмена ещё не было' : '—';
    return [h('strong', {}, item.name), integrationTypes[item.kind], mono(item.endpoint), status, tested, flow,
      h('div', { class: 'actions' }, check, remove)];
  });
  const directories = items.filter(item => item.kind === 'ldaps');
  const newProfile = disclosure('Новая интеграция', create);
  if (new URLSearchParams(location.hash.split('?')[1]).get('kind') === 'ldaps') {
    kindControl.querySelector('select').value = 'ldaps';
    renderParameters();
    newProfile.open = directories.length === 0;
  }
  main.replaceChildren(...[title('Интеграции', 'Подключения к внешним службам и результаты обмена.'), liveFeedback,
    newProfile, panel('Подключения', table('Интеграции',
      ['Название', 'Тип', 'Адрес', 'Подключение', 'Проверено', 'Последний обмен', 'Управление'], rows,
      'Интеграции ещё не настроены.', { report: 'integrations', columns: [0,1,2,3,4,5] })),
    directories.length > 0 && panel('Каталоги LDAPS', h('div', { class: 'panel-body stack' },
      h('p', {}, 'Здесь доступны профильные УЦ и чтение каталога. Если у каталога есть связанные пользователи консоли, доверие меняет владелец.'),
      directories.map(item => directoryProfile(item, refresh, session.role === 'owner'))))].filter(Boolean));
}
