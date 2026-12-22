import { api, apiPath, button, confirmAction, date, disclosure, errorMessage, field, form, h, id, link,
  list, panel, pill, table, title, val } from './ui.js';
import { commonCategories } from './pages.js';

const kindNames = { events: 'Список событий', activity: 'Активность по измерениям',
  worktime: 'Рабочее время', incidents: 'Инциденты' };
const groupNames = { '': 'Без группировки', day: 'По дням', category: 'По категориям', device: 'По компьютерам',
  account: 'По пользователям', application: 'По приложениям', status: 'По статусам', severity: 'По критичности',
  priority: 'По приоритетам', assignee: 'По ответственным', group: 'По группам' };
const groupByKind = { events: [''], activity: ['day', 'category', 'device', 'account'],
  worktime: ['day', 'account', 'device', 'application'],
  incidents: ['day', 'status', 'severity', 'priority', 'assignee', 'group'] };
const scheduleNames = { none: 'Вручную', daily: 'Ежедневно', weekly: 'Еженедельно' };
const weekdays = { 1: 'Понедельник', 2: 'Вторник', 3: 'Среда', 4: 'Четверг', 5: 'Пятница', 6: 'Суббота', 7: 'Воскресенье' };
const origins = { '': 'Все источники', browser: 'Браузер', 'windows-security': 'Журнал Windows Security',
  powershell: 'PowerShell', wef: 'Windows Event Forwarding', windows: 'Агент Windows', directory: 'Каталог',
  corporate: 'Корпоративный источник', security: 'Система безопасности', exchange: 'Exchange Server',
  keycloak: 'Keycloak', 'windows-print': 'Печать Windows', 'windows-file-audit': 'Доступ к файлам Windows',
  'windows-usb-audit': 'USB-накопители Windows', 'nextcloud-talk': 'Nextcloud Talk',
  'nextcloud-files-search': 'Поиск Nextcloud Files', 'postfix-delivery': 'Доставка Postfix',
  'document-gateway': 'Документный шлюз S3', 'postfix-milter': 'Проверка вложений Postfix' };

function scheduleText(item) {
  if (item.scheduleKind === 'none') return 'Вручную';
  if (item.scheduleKind === 'daily') return `${item.scheduleTime} UTC ежедневно`;
  return `${item.scheduleTime} UTC, ${weekdays[item.scheduleWeekday] || '—'}`;
}
function statusText(item) {
  if (item.lastStatus === 'ok') return ['Отправлен', 'good'];
  if (item.lastStatus === 'error') return ['Ошибка', 'bad'];
  return ['Не запускался', 'neutral'];
}

export async function reportsPage(main, { refresh }) {
  const [items, presets, actions] = await Promise.all([
    api('/reports/definitions').then(list), api('/reports/presets').then(list),
    api('/integration-actions').then(list),
  ]);
  const smtp = actions.filter(item => item.kind === 'smtp');
  const smtpChoices = { '': 'Не выбрана', ...Object.fromEntries(smtp.map(item => [item.id, item.name])) };
  const reportIdInput = h('input', { type: 'hidden', name: 'reportId' });
  const nameField = field('Название отчёта', 'name', { required: true, maxlength: 120 });
  const descriptionField = field('Описание', 'description', { type: 'textarea', rows: 2, maxlength: 360 });
  const kindField = field('Тип отчёта', 'kind', { choices: kindNames, value: 'events' });
  const groupField = field('Группировка', 'groupBy', { choices: groupNames, value: '' });
  const periodField = field('Период по умолчанию, дней', 'periodDays', { type: 'number', min: 1, max: 366, value: 7, required: true });
  const categoryField = field('Категория событий', 'category', { choices: { '': 'Все категории', ...commonCategories } });
  const originField = field('Источник событий', 'origin', { choices: origins });
  const accountField = field('Пользователь', 'accountName', { maxlength: 160, placeholder: 'Имя или логин' });
  const queryField = field('Поиск по действию или результату', 'query', { maxlength: 120 });
  const statusField = field('Статус инцидента', 'filterStatus', { choices: { '': 'Все статусы', new: 'Новый',
    review: 'На рассмотрении', resolved: 'Решён' } });
  const severityField = field('Критичность инцидента', 'filterSeverity', { choices: { '': 'Любая', low: 'Низкая',
    medium: 'Средняя', high: 'Высокая', critical: 'Критическая' } });
  const assigneeField = field('Ответственный', 'filterAssignee', { maxlength: 160 });
  const scheduleField = field('Расписание', 'scheduleKind', { choices: scheduleNames, value: 'none' });
  const scheduleTimeField = field('Время отправки (UTC)', 'scheduleTime', { type: 'time', value: '08:00' });
  const weekdayField = field('День недели', 'scheduleWeekday', { choices: weekdays, value: '1' });
  const integrationField = field('SMTP-интеграция', 'integrationId', { choices: smtpChoices,
    hint: smtp.length ? 'Используется для расписания и ручной отправки.' : 'Сначала добавьте SMTP-интеграцию в разделе «Интеграции».' });
  const recipientsField = field('Получатели e-mail', 'recipients', { type: 'textarea', rows: 2, maxlength: 2000,
    placeholder: 'analyst@example.test, manager@example.test',
    hint: 'Адреса через запятую или с новой строки. До 20 получателей.' });
  const deliveryDisclosure = disclosure('Отправка по расписанию и e-mail', [integrationField, recipientsField]);
  const presetField = field('Готовый шаблон', 'reportPreset', {
    choices: { '': 'Выберите шаблон…', ...Object.fromEntries(presets.map(item => [item.key, item.name])) },
    hint: 'Шаблон заполнит форму; его можно изменить перед сохранением.',
  });
  const formDisclosure = disclosure('Новый отчёт', [presetField,
    form([reportIdInput, nameField, descriptionField,
      h('div', { class: 'field-row' }, kindField, groupField, periodField),
      h('div', { class: 'field-row' }, categoryField, originField),
      h('div', { class: 'field-row' }, accountField, queryField),
      h('div', { class: 'field-row' }, statusField, severityField, assigneeField),
      h('div', { class: 'field-row' }, scheduleField, scheduleTimeField, weekdayField),
      deliveryDisclosure], 'Сохранить отчёт', async values => {
      const body = draftBody(values);
      const existing = values.get('reportId');
      if (existing) await api(`/reports/definitions/${id(existing)}`, { method: 'PATCH', body });
      else await api('/reports/definitions', { method: 'POST', body });
      await refresh();
    })]);
  const create = formDisclosure.querySelector('form');
  const presetSelect = presetField.querySelector('select');
  const groupSelect = groupField.querySelector('select');
  function setVisible(wrapper, visible) {
    wrapper.hidden = !visible;
    for (const control of wrapper.querySelectorAll('input,select,textarea')) control.disabled = !visible;
  }
  function showKind() {
    const kind = create.elements.kind.value;
    const allowed = groupByKind[kind] || [''];
    groupSelect.replaceChildren(...allowed.map(key => h('option', { value: key }, groupNames[key])));
    groupSelect.value = allowed[0];
    setVisible(groupField, kind !== 'events');
    setVisible(categoryField, kind === 'events' || kind === 'activity');
    setVisible(originField, kind === 'events' || kind === 'activity');
    setVisible(queryField, kind === 'events' || kind === 'activity');
    setVisible(accountField, kind !== 'incidents');
    setVisible(statusField, kind === 'incidents');
    setVisible(severityField, kind === 'incidents');
    setVisible(assigneeField, kind === 'incidents');
  }
  function showSchedule() {
    const kind = create.elements.scheduleKind.value;
    setVisible(scheduleTimeField, kind !== 'none');
    setVisible(weekdayField, kind === 'weekly');
    deliveryDisclosure.open = kind !== 'none';
  }
  function draftBody(values) {
    const kind = values.get('kind');
    const filters = kind === 'incidents'
      ? { status: values.get('filterStatus') || null, severity: values.get('filterSeverity') || null,
          assignee: values.get('filterAssignee') || null }
      : { category: values.get('category') || null, origin: values.get('origin') || null,
          accountName: values.get('accountName') || null,
          query: kind === 'worktime' ? null : (values.get('query') || null) };
    return {
      name: values.get('name'), description: values.get('description') || '', kind,
      groupBy: values.get('groupBy') || '', periodDays: Number(values.get('periodDays')), filters,
      scheduleKind: values.get('scheduleKind') || 'none', scheduleTime: values.get('scheduleTime') || '08:00',
      scheduleWeekday: Number(values.get('scheduleWeekday') || 1), recipients: values.get('recipients') || '',
      integrationId: values.get('integrationId') || null,
    };
  }
  function resetFilters() {
    for (const name of ['category', 'origin', 'accountName', 'query', 'filterStatus', 'filterSeverity', 'filterAssignee']) {
      create.elements[name].value = '';
    }
  }
  create.elements.kind.addEventListener('change', showKind);
  create.elements.scheduleKind.addEventListener('change', showSchedule);
  presetSelect.addEventListener('change', () => {
    const preset = presets.find(item => item.key === presetSelect.value);
    if (!preset) return;
    create.elements.reportId.value = '';
    create.elements.name.value = preset.name;
    create.elements.description.value = preset.description || '';
    create.elements.kind.value = preset.kind;
    showKind();
    if (preset.kind !== 'events') create.elements.groupBy.value = preset.groupBy || groupByKind[preset.kind][0];
    create.elements.periodDays.value = preset.periodDays;
    resetFilters();
    showKind();
    if (preset.kind !== 'events') create.elements.groupBy.value = preset.groupBy || groupByKind[preset.kind][0];
    showSchedule();
  });
  function loadEntry(item) {
    create.elements.reportId.value = item.id;
    create.elements.name.value = item.name;
    create.elements.description.value = item.description || '';
    create.elements.kind.value = item.kind;
    showKind();
    if (item.kind !== 'events') create.elements.groupBy.value = item.groupBy || groupByKind[item.kind][0];
    create.elements.periodDays.value = item.periodDays;
    const filters = item.filters || {};
    create.elements.category.value = filters.category || '';
    create.elements.origin.value = filters.origin || '';
    create.elements.accountName.value = filters.accountName || '';
    create.elements.query.value = filters.query || '';
    create.elements.filterStatus.value = filters.status || '';
    create.elements.filterSeverity.value = filters.severity || '';
    create.elements.filterAssignee.value = filters.assignee || '';
    create.elements.scheduleKind.value = item.scheduleKind || 'none';
    create.elements.scheduleTime.value = item.scheduleTime || '08:00';
    create.elements.scheduleWeekday.value = String(item.scheduleWeekday || 1);
    create.elements.integrationId.value = item.integrationId || '';
    create.elements.recipients.value = item.recipients || '';
    showKind();
    if (item.kind !== 'events') create.elements.groupBy.value = item.groupBy || groupByKind[item.kind][0];
    showSchedule();
    formDisclosure.open = true;
    formDisclosure.scrollIntoView({ behavior: 'smooth', block: 'start' });
  }
  showKind();
  showSchedule();

  const rows = items.map(item => {
    const preview = h('div', { class: 'stack' });
    const [statusLabel, statusTone] = statusText(item);
    const show = button('Показать', { symbol: 'search', onclick: async () => {
      preview.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Формируем отчёт…'));
      try {
        const result = await api(`/reports/definitions/${id(item.id)}/run?format=json`);
        const data = list(result.rows).slice(0, 200);
        preview.replaceChildren(
          h('p', { class: 'subtle' }, `Период: ${date(result.from)} — ${date(result.to)} · строк: ${list(result.rows).length}`
            + (result.truncated ? ' · выборка ограничена' : '')),
          data.length ? table(`Отчёт «${item.name}»`, list(result.columns), data, 'Нет данных для отчёта.',
            { stacked: true, sortable: false }) : h('p', { class: 'empty' }, 'За выбранный период данных нет.'));
      } catch (error) { preview.replaceChildren(errorMessage(error)); }
    } });
    const send = item.integrationId && item.recipients ? button('Отправить', { symbol: 'upload', onclick: async () => {
      preview.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Отправляем отчёт…'));
      try {
        const result = await api(`/reports/definitions/${id(item.id)}/send`, { method: 'POST' });
        preview.replaceChildren(h('p', { class: `notice ${result.status === 'ok' ? 'success' : 'error'}` }, result.message));
      } catch (error) { preview.replaceChildren(errorMessage(error)); }
    } }) : null;
    const edit = button('Изменить', { tone: 'quiet', onclick: () => loadEntry(item) });
    const remove = button('Удалить', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Удалить отчёт?', `Сохранённый отчёт «${item.name}» и его расписание будут удалены.`, 'Удалить отчёт')) return;
      try { await api(`/reports/definitions/${id(item.id)}`, { method: 'DELETE' }); await refresh(); }
      catch (error) { preview.replaceChildren(errorMessage(error)); }
    } });
    return [h('div', { class: 'cell-stack' }, h('strong', {}, item.name),
      item.description && h('small', {}, item.description)),
      kindNames[item.kind] || val(item.kind),
      `${item.periodDays} дн.${item.kind === 'events' ? '' : ' · ' + (groupNames[item.groupBy] || '—')}`,
      scheduleText(item),
      h('div', { class: 'cell-stack' }, pill(statusLabel, statusTone),
        item.lastRunAt && h('small', {}, date(item.lastRunAt)),
        item.lastMessage && h('small', {}, item.lastMessage)),
      disclosure('Открыть', [
        link('CSV', apiPath(`/reports/definitions/${id(item.id)}/run?format=csv`), { download: true }),
        link('HTML', apiPath(`/reports/definitions/${id(item.id)}/run?format=html`)),
        h('div', { class: 'actions' }, show, send, edit, remove), preview])];
  });
  main.replaceChildren(title('Конструктор отчётов',
    'Сохранённые отчёты по событиям, активности, рабочему времени и инцидентам. Выгрузка CSV/HTML и отправка по расписанию через SMTP.',
    button('Обновить', { symbol: 'refresh', onclick: refresh })),
    formDisclosure,
    panel('Сохранённые отчёты', table('Сохранённые отчёты',
      ['Название', 'Тип', 'Период', 'Расписание', 'Последний запуск', 'Управление'], rows,
      'Отчёты ещё не настроены. Создайте первый отчёт из шаблона или вручную.')));
}
