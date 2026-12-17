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
  messageText: 'Текст корпоративного сообщения', searchQuery: 'Поисковый запрос корпоративного источника',
  commandText: 'Текст команды корпоративного источника',
  documentText: 'Извлечённый текст документа', documentMedia: 'Тип документа', documentBytes: 'Размер документа в байтах',
  keyboardText: 'Введённый текст', scriptText: 'Команда или сценарий PowerShell',
  screenshotId: 'Идентификатор снимка экрана',
  pageUrl: 'Адрес страницы', requestUrl: 'Адрес запроса', requestStatus: 'Код или состояние запроса',
  requestType: 'Тип ресурса', requestMethod: 'Метод запроса', requestError: 'Ошибка запроса',
};
const modes = { equals: 'Точное совпадение', contains: 'Содержит', regex: 'Регулярное выражение', dictionary: 'Словарь' };
const statuses = { new: 'Новый', review: 'На рассмотрении', resolved: 'Решён' };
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
      hint: 'Для словаря укажите по одному слову или выражению в строке.' }));
}

export async function rules(main, { refresh }) {
  const items = list(await api('/rules'));
  const feedback = h('div', { role: 'status' });
  const extra = h('div', { class: 'stack' });
  const add = button('Добавить условие', { symbol: 'plus', onclick: () => {
    const remove = button('Убрать условие', { tone: 'quiet', onclick: () => {
      group.remove();
      add.disabled = false;
      add.focus();
    } });
    const group = h('fieldset', { class: 'rule-group' }, h('legend', {}, 'Дополнительное условие'), ruleCondition(), remove);
    extra.append(group);
    group.querySelector('select').focus();
    add.disabled = extra.children.length >= 7;
  } });
  const effect = field('Действие шлюза', 'effect', {
    choices: { detect: 'Зарегистрировать инцидент', block: 'Остановить передачу и зарегистрировать инцидент' },
  });
  const create = form([field('Название правила', 'label', { maxlength: 120, required: true }),
    h('div', { class: 'field-row' }, field('Категория', 'category', { choices: { '': 'Все категории', ...commonCategories } }),
      field('Критичность', 'severity', { choices: severityNames, value: 'medium' })),
    effect,
    h('fieldset', { class: 'rule-group' }, h('legend', {}, 'Основное условие'), ruleCondition()), extra,
    h('div', { class: 'actions' }, add)], 'Создать правило', async (values) => {
    const fields = values.getAll('field');
    const comparisons = values.getAll('mode');
    const patterns = values.getAll('pattern');
    const [first, ...conditions] = fields.map((fieldName, index) => ({ field: fieldName, mode: comparisons[index], pattern: patterns[index] }));
    await api('/rules', { method: 'POST', body: { ...first, conditions, label: values.get('label'), category: values.get('category'),
      severity: values.get('severity'), effect: values.get('effect') } });
    await refresh();
  });
  function showEffect() {
    effect.hidden = create.elements.category.value !== 'file';
    create.elements.effect.disabled = effect.hidden;
  }
  create.elements.category.addEventListener('change', showEffect);
  showEffect();
  const rows = items.map((item) => {
    const conditions = [item, ...list(item.conditions)].map((clause) => h('li', {}, `${supportedFields[clause.field] || clause.field} · ${modes[clause.mode]} · `, mono(clause.pattern)));
    const disable = item.enabled && button('Отключить', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Отключить правило?', `Новые события больше не будут проверяться правилом «${item.label}».`, 'Отключить правило')) return;
      try { await api(`/rules/${id(item.id)}/disable`, { method: 'POST' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } });
    return [h('div', { class: 'cell-stack' }, h('strong', {}, item.label),
      item.builtin && h('small', {}, 'Встроенное правило'),
      item.effect === 'block' && h('small', {}, 'Останавливает передачу')),
      item.category ? categoryName(item.category) : 'Все категории', severityPill(item.severity),
      pill(item.enabled ? 'Включено' : 'Выключено', item.enabled ? 'good' : 'neutral'), disclosure('Условия', [h('ul', { class: 'condition-list' }, conditions), disable])];
  });
  main.replaceChildren(title('Правила анализа', 'Инцидент возникает, когда событие соответствует всем условиям правила. Встроенные правила поставляются включёнными и могут быть отключены.'), feedback,
    disclosure('Новое правило', create), panel('Условия выявления', table('Правила анализа',
      ['Правило', 'Категория', 'Критичность', 'Статус', 'Настройка'], rows, 'Правила ещё не созданы.')));
}

export async function incidents(main, { refresh }) {
  const eventId = new URLSearchParams(location.hash.split('?')[1] || '').get('eventId');
  const [items, connectors] = await Promise.all([
    api(eventId ? `/incidents?eventId=${id(eventId)}` : '/incidents').then(list), api('/integration-actions').then(list),
  ]);
  const setStatus = async (item, status, message) => {
    try {
      await api(`/incidents/${id(item.id)}/status`, { method: 'POST', body: { status } });
      await refresh();
    } catch (error) { message.replaceChildren(errorMessage(error)); }
  };
  const rows = items.map((item) => {
    const message = h('div', { role: 'status' });
    const quick = h('div', { class: 'actions' },
      item.status === 'new' && button('Взять в работу', { onclick: () => void setStatus(item, 'review', message) }),
      item.status !== 'resolved' && button('Решён', { onclick: () => void setStatus(item, 'resolved', message) }),
      item.status !== 'new' && button('Открыть заново', { tone: 'quiet', onclick: () => void setStatus(item, 'new', message) }));
    return [date(item.createdAt), h('div', { class: 'cell-stack' }, h('strong', {}, val(item.label)), h('small', {}, val(item.action))),
      severityPill(item.severity), pill(statuses[item.status] || val(item.status), item.status === 'resolved' ? 'good' : 'info'),
      disclosure('Открыть', [
        h('div', { class: 'actions' },
          button('В дело', { tone: 'primary', symbol: 'plus', onclick: () => openAddToCaseDialog({
            event: { id: item.eventId, occurredAt: item.occurredAt || item.createdAt, action: item.action,
              actionLabel: item.label, category: 'Инцидент' },
          }) }),
          link('Хронология устройства', `#events?deviceId=${id(item.deviceId)}`, { tone: 'quiet', symbol: 'arrow' })),
        h('div', { class: 'incident-quick' }, h('small', {}, 'Изменить статус в один клик:'), quick), message,
        listDetails([['Событие', mono(item.eventId)], ['Устройство', mono(item.deviceId)]]),
        incidentDelivery(item, connectors),
        form([field('Статус', 'status', { choices: statuses, value: item.status })], 'Сохранить статус', async (values) => {
          await api(`/incidents/${id(item.id)}/status`, { method: 'POST', body: { status: values.get('status') } });
          await refresh();
        })])];
  });
  main.replaceChildren(title('Инциденты', eventId ? 'Срабатывания правил на выбранном событии.' : 'Срабатывания правил на поступивших событиях.',
    eventId ? link('Все инциденты', '#incidents', { tone: 'quiet' }) : button('Обновить', { symbol: 'refresh', onclick: refresh })),
    panel('Срабатывания', table('Инциденты', ['Создан', 'Правило и событие', 'Критичность', 'Статус', 'Управление'], rows, 'Срабатываний правил пока нет.')));
}

const integrationTypes = { ldaps: 'Каталог AD по LDAPS', smtp: 'SMTP с STARTTLS', exchange: 'HTTPS-интерфейс Exchange',
  syslog: 'Syslog по TLS', s3: 'S3-совместимое хранилище', ollama: 'Локальный API Ollama' };
const schemes = { ldaps: 'ldaps', smtp: 'smtp', syslog: 'tls' };
const integrationStatus = (value) => value === 'ok' ? pill('Связь подтверждена', 'good')
  : value === 'error' ? pill('Ошибка проверки', 'bad') : pill('Не проверено');
const probeStages = { address: 'Адрес каталога', bind: 'TLS и служебный вход', search: 'Чтение Base DN', complete: 'Чтение Base DN подтверждено' };
const integrationOperations = { incident_notice: 'Уведомление об инциденте', incident_syslog: 'Отправка события в SIEM',
  document_delivery: 'Передача проверенного документа',
  material_analysis: 'Анализ материала', material_s3_copy: 'Сохранение копии в S3', material_s3_read: 'Чтение копии из S3',
  directory_sync: 'Синхронизация каталога' };

export async function integrations(main, { refresh, session }) {
  const items = list(await api('/integrations'));
  const liveFeedback = h('div', { role: 'status' });
  const kindControl = field('Тип интеграции', 'kind', { choices: integrationTypes });
  const parameters = h('div', { class: 'stack' });
  const renderParameters = () => {
    const kind = kindControl.querySelector('select').value;
    const scheme = schemes[kind] || 'https';
    const identity = kind !== 'syslog';
    const needAuth = ['ldaps', 's3'].includes(kind);
    parameters.replaceChildren(field(kind === 'ldaps' ? 'Адрес контроллера домена' : 'Адрес службы', 'endpoint', { type: 'url', required: true, maxlength: 800,
      placeholder: kind === 'ldaps' ? 'ldaps://dc01.example.org:636' : `${scheme}://server.example.org`,
      hint: kind === 'ldaps' ? 'Используйте служебную запись с правом чтения. DNS-имя должно совпадать с именем в сертификате контроллера домена.' : `Схема подключения ${scheme}://.` }), ...(identity ? [h('div', { class: 'field-row' },
      field(kind === 'ldaps' ? 'Служебное имя (Bind DN или UPN)' : kind === 's3' ? 'Ключ доступа' : 'Учётная запись',
        'username', { required: needAuth, maxlength: 512, autocomplete: 'off' }),
      field(kind === 's3' ? 'Секретный ключ' : 'Пароль или секрет', 'password', { type: 'password', required: needAuth, maxlength: 512, autocomplete: 'new-password' }))] : []),
    ...(kind === 'ldaps' ? [field('Base DN проверяемой области', 'scope', { placeholder: 'DC=example,DC=org', maxlength: 512, required: true,
      hint: 'Укажите точную запись, на которую у служебной учётной записи есть право чтения.' }),
      disclosure('УЦ этого профиля', [h('p', { class: 'subtle' }, 'Оставьте поле пустым, чтобы использовать системные УЦ.'), directoryCaField()])] : []),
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
        ? 'Сервер отправит тестовое письмо указанному получателю.' : 'Сервер отправит синтетическое сообщение в Syslog.', 'Выполнить проверку')) return;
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
      : ['smtp', 'syslog', 'ollama', 's3', 'ldaps'].includes(item.kind) ? 'Обмена ещё не было' : '—';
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
