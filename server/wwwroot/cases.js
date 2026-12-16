import { api, apiPath, button, confirmAction, copy, date, disclosure, errorMessage, field, form, h, id, inputTime, isoTime, link, list,
  listDetails, mono, panel, pill, roleNames, severityNames, statusNames, table, title, val } from './ui.js';
import { eventsTable } from './pages.js';
import { timelineHref } from './subject-search.js';
import { caseReport } from './case-report.js';
import { caseGallery } from './case-gallery.js';
import { materialActions } from './integration-actions.js';
import { caseFileMove } from './file-stores.js';

const statusTone = { open: 'info', review: 'warn', closed: 'good' };
const severityTone = { low: 'neutral', medium: 'info', high: 'warn', critical: 'bad' };
const commentKinds = { fact: 'Факт', analysis: 'Анализ', hypothesis: 'Гипотеза' };
const reportTypes = { html: 'HTML', csv: 'CSV', xlsx: 'XLSX', pdf: 'PDF', zip: 'ZIP' };

function caseStatus(value) {
  return pill(statusNames[value] || val(value), statusTone[value]);
}

function caseSeverity(value) {
  return pill(severityNames[value] || val(value), severityTone[value]);
}

function goToCase(caseId) { location.hash = `cases/${id(caseId)}`; }

export async function cases(main, { key, refresh, session }) {
  if (key) {
    await caseDetail(main, key, refresh, session);
    return;
  }
  const items = list(await api('/cases'));
  const edit = form([
    field('Название', 'title', { required: true, maxlength: 180 }),
    field('Описание', 'description', { type: 'textarea', rows: 4 }),
    field('Основание расследования', 'basis', { required: true, type: 'textarea', rows: 3 }),
    field('Критичность', 'severity', { choices: severityNames, value: 'medium' }),
    h('div', { class: 'field-row' }, field('Начало периода', 'from', { type: 'datetime-local', value: inputTime(Date.now() - 86400000) }),
      field('Конец периода', 'to', { type: 'datetime-local', value: inputTime(Date.now()) })),
  ], 'Открыть расследование', async (data) => {
    const values = Object.fromEntries(data);
    if (values.from && values.to && values.from > values.to) throw new Error('Дата начала должна быть раньше даты окончания.');
    const result = await api('/cases', { method: 'POST', body: { ...values, from: isoTime(values.from), to: isoTime(values.to) } });
    if (result?.id) goToCase(result.id);
    else await refresh();
  });
  const create = disclosure('Новое расследование', edit);
  const counts = Object.entries(statusNames).map(([value, label]) =>
    `${label}: ${items.filter(item => item.status === value).length}`).join(' · ');
  main.classList.add('cases-page');
  main.replaceChildren(title('Расследования', 'Хронологии, подтверждающие материалы и отчёты по делам.',
    button('Новое расследование', { tone: 'primary', symbol: 'plus', onclick: () => {
      create.open = true;
      create.querySelector('input').focus();
    } })), create,
  panel('Дела', table('Расследования', ['Название', 'Статус', 'Критичность', 'Период', 'Создано'], items.map((item) => [
    h('a', { class: 'table-link', href: `#cases/${id(item.id)}` }, item.title), caseStatus(item.status), caseSeverity(item.severity),
    h('span', { class: 'cases-period' }, `${date(item.from)} — ${date(item.to)}`), date(item.createdAt),
  ]), 'Расследований ещё нет. Откройте дело, чтобы собрать его хронологию и материалы.'),
  h('span', { class: 'count', title: 'Распределение по статусам' }, `${items.length} · ${counts}`)));
}

async function caseDetail(main, key, refresh, session) {
  const endpoint = `/cases/${id(key)}`;
  const [item, integrations] = await Promise.all([api(endpoint), api('/integration-actions').then(list)]);
  const caseEvents = list(item.events);
  const corporateEvents = caseEvents.filter(event => event.category === 'corporate' && event.origin === 'corporate');
  const reports = h('div', { class: 'report-links' }, Object.entries(reportTypes).map(([format, label]) =>
    link(label, apiPath(`${endpoint}/report?format=${format}`), { symbol: 'releases', download: true })));
  const reportBuilder = panel('Конструктор отчёта', h('div', { class: 'panel-body' }, caseReport(endpoint, item.id)));
  const reportHeading = reportBuilder.querySelector('h2');
  reportHeading.tabIndex = -1;
  const summary = listDetails([['Статус', caseStatus(item.status)], ['Критичность', caseSeverity(item.severity)],
    ['Создано', date(item.createdAt)], ['Период с', date(item.from)], ['Период по', date(item.to)], ['Идентификатор', mono(item.id)]]);
  const notes = h('div', { class: 'text-sections' }, [['Описание', item.description], ['Основание', item.basis],
    ['Выводы', item.findings], ['Ограничения источников', item.limitations]]
    .map(([label, text]) => h('section', {}, h('h3', {}, label), h('p', { class: 'text-block' }, val(text)))));
  let revision = item.revision;
  const statusForm = form([field('Статус', 'status', { choices: statusNames, value: item.status }),
    field('Выводы', 'findings', { type: 'textarea', rows: 4, value: item.findings || '' }),
    field('Ограничения источников и пробелы', 'limitations', { type: 'textarea', rows: 3, value: item.limitations || '' })],
  'Сохранить', async (data, message) => {
    try {
      await api(endpoint, { method: 'PATCH', body: { ...Object.fromEntries(data), revision } });
    } catch (error) {
      if (error.status !== 409) throw error;
      const latest = await api(endpoint);
      message.replaceChildren(errorMessage(error), h('p', {}, 'Ваш текст сохранён в форме. На сервере сейчас действуют следующие значения.'),
        listDetails([['Статус', statusNames[latest.status]], ['Выводы', latest.findings], ['Ограничения', latest.limitations]]),
        button('Сравнение завершено', { onclick: () => {
          revision = latest.revision;
          message.replaceChildren(h('p', {}, 'Проверьте все три поля. При сохранении они заменят показанную версию.'));
        } }));
      return;
    }
    await refresh();
  });
  const eventForm = form([field('Идентификатор события', 'eventId', { required: true,
    hint: 'Откройте «Подробнее» в хронологии и скопируйте идентификатор события.' })], 'Добавить событие', async (data) => {
    await api(`${endpoint}/events`, { method: 'POST', body: { eventId: data.get('eventId').trim() } });
    await refresh();
  });
  const commentForm = form([field('Тип записи', 'kind', { choices: commentKinds, value: 'fact' }),
    field('Текст записи', 'text', { type: 'textarea', rows: 3, required: true })], 'Добавить запись', async (data) => {
    await api(`${endpoint}/comments`, { method: 'POST', body: Object.fromEntries(data) });
    await refresh();
  });
  const materialForm = form([field('Файл материала', 'file', { type: 'file', required: true, accept: '.png,.pdf,.txt,image/png,application/pdf,text/plain',
    hint: 'Один PNG или PDF до 8 МиБ, либо TXT в кодировке UTF-8 до 128 КиБ.' }),
    field('Связанное событие', 'eventId', { choices: { '': 'Без привязки', ...Object.fromEntries(caseEvents.map((e) => [e.id,
      `${date(e.occurredAt)} · ${e.actionLabel || e.action || e.id}`])) } })], 'Загрузить материал', async (data) => {
    const file = data.get('file');
    if (/\.txt$/i.test(file.name) && file.size > 128 * 1024) throw new Error('Выберите TXT размером до 128 КиБ.');
    if (!file.size || file.size > 8 * 1024 * 1024) throw new Error('Выберите один PNG, PDF или TXT размером до 8 МиБ.');
    if (!data.get('eventId')) data.delete('eventId');
    await api(`${endpoint}/materials`, { method: 'POST', body: data });
    await refresh();
  });
  const appImage = corporateEvents.length > 0 && disclosure('Разрешить снимок из приложения',
    form([field('Запись корпоративного приложения', 'eventId', {
      choices: Object.fromEntries(corporateEvents.map(event => [event.id,
        `${date(event.occurredAt)} · ${event.actionLabel || event.action}`])),
      hint: 'Передайте одноразовый код владельцу настроенного приложения. Убедитесь, что снимок разрешён для этого дела.',
    })], 'Выдать разрешение', async (values, message) => {
      const approval = await api(`${endpoint}/visual-upload-tickets`, {
        method: 'POST', body: Object.fromEntries(values),
      });
      const copied = h('p', { role: 'status' });
      message.replaceChildren(h('p', {}, `Одноразовый код действует до ${date(approval.expiresAt)}.`),
        h('p', { class: 'mfa-value' }, mono(approval.ticket)),
        button('Скопировать одноразовый код', { onclick: () => copy(approval.ticket, copied) }), copied);
    }, { compact: true }));
  const memberForm = form([field('Имя пользователя', 'username', { required: true })], 'Предоставить доступ', async (data) => {
    await api(`${endpoint}/members`, { method: 'POST', body: { username: data.get('username').trim() } });
    await refresh();
  });
  const caseMaterials = list(item.materials);
  const materialList = h('div');
  const matchedCount = h('span', { class: 'count', role: 'status' });
  const materialView = field('Представление', 'materialView', { choices: { list: 'Список', gallery: 'Галерея снимков' } });
  const renderMaterials = (value) => {
    const query = value.trim().toLocaleLowerCase('ru');
    const matches = caseMaterials.filter((material) => [material.name, material.ocrText].some((text) =>
      (text || '').toLocaleLowerCase('ru').includes(query)));
    if (materialView.querySelector('select').value === 'gallery') {
      matchedCount.textContent = `Снимков: ${matches.filter(item => item.contentType === 'image/png').length}`;
      materialList.replaceChildren(caseGallery(endpoint, matches));
      return;
    }
    matchedCount.textContent = query ? `Найдено ${matches.length} из ${caseMaterials.length}` : `Материалов: ${caseMaterials.length}`;
    materialList.replaceChildren(table('Материалы', ['Файл', 'Загружен', 'Целостность', 'Привязка', 'Доступ'], matches.map((material) => [
      h('div', { class: 'cell-stack' }, h('strong', {}, material.name), h('small', {}, val(material.contentType)),
        material.sourceDeviceId && h('small', {}, 'Получено от корпоративного приложения'),
        material.canMove && h('small', {}, material.storageName || 'PostgreSQL'),
        material.previousCopies > 0 && h('small', {}, `Прежних копий: ${material.previousCopies}`)),
      date(material.createdAt), mono(material.sha256), mono(material.eventId), h('div', { class: 'cell-stack' },
        link('Скачать', apiPath(`${endpoint}/materials/${id(material.id)}`), { download: true, symbol: 'releases' }),
        material.contentType === 'image/png' && disclosure('Просмотр изображения', h('img', {
          class: 'material-preview', src: apiPath(`${endpoint}/materials/${id(material.id)}`), loading: 'lazy', alt: material.name,
        })),
          material.ocrText && disclosure(material.contentType === 'image/png' ? 'Распознанный текст' : 'Извлечённый текст',
            h('p', { class: 'text-block' }, material.ocrText)), materialActions(endpoint, material, integrations, refresh)),
    ]), query ? 'В материалах дела совпадений нет. Измените запрос или очистите поиск.' : 'Подтверждающие материалы пока не загружены.', { stacked: true }));
  };
  renderMaterials('');
  const materialSearch = field('Поиск в материалах дела', 'materialSearch',
    { type: 'search', placeholder: 'Имя файла или текст материала' });
  const materialTools = h('div', { class: 'panel-body filter-grid',
    oninput: () => renderMaterials(materialSearch.querySelector('input').value) }, materialSearch, materialView);
  const moveFiles = session.role === 'owner' && caseFileMove(endpoint, caseMaterials, () => {
    renderMaterials(materialSearch.querySelector('input').value);
  });
  const comments = list(item.comments);
  const feedback = h('div', { role: 'status' });
  const revokeMember = (member) => member.username !== session.username && button('Отозвать', { tone: 'danger-text', onclick: async () => {
    if (!await confirmAction('Отозвать доступ к делу?', `${member.username} больше не сможет открыть это расследование.`, 'Отозвать доступ')) return;
    try { await api(`${endpoint}/members/${id(member.username)}`, { method: 'DELETE' }); await refresh(); }
    catch (error) { feedback.replaceChildren(errorMessage(error)); }
  } });
  const members = table('Доступ к делу', ['Пользователь', 'Роль', 'Доступ'], list(item.members).map((member) => [
    member.username, roleNames[member.role] || val(member.role), revokeMember(member),
  ]), 'Дополнительные участники не назначены.');
  main.replaceChildren(link('К расследованиям', '#cases', { tone: 'quiet back-link', symbol: 'back' }),
    title(item.title, null, caseStatus(item.status)),
    h('div', { class: 'dashboard-grid case-top' }, panel('Карточка дела', h('div', { class: 'panel-body stack' }, notes, disclosure('Изменить статус и выводы', statusForm))),
      h('div', { class: 'stack' }, panel('Сведения', h('div', { class: 'panel-body' }, summary)),
        panel('Отчёт по делу', h('div', { class: 'panel-body' }, reports),
          button('Настроить', { tone: 'quiet', onclick: () => reportHeading.focus() })))),
    panel('Хронология дела', [eventsTable(caseEvents), h('div', { class: 'panel-body' }, disclosure('Добавить событие', eventForm))],
      h('div', { class: 'actions' },
        link('Фильтры и снимки', timelineHref({ caseId: item.id, from: item.from, to: item.to }), { tone: 'quiet', symbol: 'arrow' }),
        link('Все события', timelineHref({ from: item.from, to: item.to }), { tone: 'quiet' }))),
    panel('Подтверждающие материалы', [caseMaterials.length > 0 && materialTools, materialList,
      h('div', { class: 'panel-body stack' }, disclosure('Загрузить материал', materialForm), moveFiles, appImage)], matchedCount),
    reportBuilder,
    h('div', { class: 'equal-grid' },
      panel('Записи по делу', [comments.length ? h('ul', { class: 'comments' }, comments.map((comment) => h('li', {},
        h('header', {}, h('strong', {}, val(comment.author)), h('span', {}, commentKinds[comment.kind] || val(comment.kind)),
          h('time', { datetime: comment.createdAt }, date(comment.createdAt))), h('p', { class: 'text-block' }, comment.text))))
        : h('p', { class: 'empty' }, 'Записей пока нет.'), h('div', { class: 'panel-body' }, disclosure('Добавить запись', commentForm))]),
      panel('Доступ к делу', [members, h('div', { class: 'panel-body stack' }, feedback, disclosure('Предоставить доступ', memberForm))])));
}
