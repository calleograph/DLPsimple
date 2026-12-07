import { api, apiPath, button, confirmAction, date, disclosure, errorMessage, field, form, h, id, inputTime, isoTime, link, list,
  listDetails, mono, panel, pill, roleNames, severityNames, statusNames, table, title, val } from './ui.js';
import { eventsTable } from './pages.js';
import { timelineHref } from './subject-search.js';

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
    await caseDetail(main, key, refresh, session.username);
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
  main.replaceChildren(title('Расследования', 'Хронологии, подтверждающие материалы и отчёты по делам.',
    button('Новое расследование', { tone: 'primary', symbol: 'plus', onclick: () => {
      create.open = true;
      create.querySelector('input').focus();
    } })), create,
  panel('Дела', table('Расследования', ['Название', 'Статус', 'Критичность', 'Создано'], items.map((item) => [
    h('a', { class: 'table-link', href: `#cases/${id(item.id)}` }, item.title), caseStatus(item.status), caseSeverity(item.severity), date(item.createdAt),
  ]), 'Расследований ещё нет. Откройте дело, чтобы собрать его хронологию и материалы.'), h('span', { class: 'count' }, items.length)));
}

async function caseDetail(main, key, refresh, currentUser) {
  const endpoint = `/cases/${id(key)}`;
  const item = await api(endpoint);
  const caseEvents = list(item.events);
  const reports = h('div', { class: 'report-links' }, Object.entries(reportTypes).map(([format, label]) =>
    link(label, apiPath(`${endpoint}/report?format=${format}`), { symbol: 'releases', download: true })));
  const summary = listDetails([['Статус', caseStatus(item.status)], ['Критичность', caseSeverity(item.severity)],
    ['Создано', date(item.createdAt)], ['Период с', date(item.from)], ['Период по', date(item.to)], ['Идентификатор', mono(item.id)]]);
  const notes = h('div', { class: 'text-sections' }, [['Описание', item.description], ['Основание', item.basis], ['Выводы', item.findings]]
    .map(([label, text]) => h('section', {}, h('h3', {}, label), h('p', { class: 'text-block' }, val(text)))));
  const statusForm = form([field('Статус', 'status', { choices: statusNames, value: item.status }),
    field('Выводы', 'findings', { type: 'textarea', rows: 4, value: item.findings || '' })], 'Сохранить', async (data) => {
    await api(endpoint, { method: 'PATCH', body: Object.fromEntries(data) });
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
      `${date(e.occurredAt)} · ${e.action || e.id}`])) } })], 'Загрузить материал', async (data) => {
    const file = data.get('file');
    if (/\.txt$/i.test(file.name) && file.size > 128 * 1024) throw new Error('Выберите TXT размером до 128 КиБ.');
    if (!file.size || file.size > 8 * 1024 * 1024) throw new Error('Выберите один PNG, PDF или TXT размером до 8 МиБ.');
    if (!data.get('eventId')) data.delete('eventId');
    await api(`${endpoint}/materials`, { method: 'POST', body: data });
    await refresh();
  });
  const memberForm = form([field('Имя пользователя', 'username', { required: true })], 'Предоставить доступ', async (data) => {
    await api(`${endpoint}/members`, { method: 'POST', body: { username: data.get('username').trim() } });
    await refresh();
  });
  const caseMaterials = list(item.materials);
  const materialList = h('div');
  const matchedCount = h('span', { class: 'count', role: 'status' });
  const renderMaterials = (value) => {
    const query = value.trim().toLocaleLowerCase('ru');
    const matches = caseMaterials.filter((material) => [material.name, material.ocrText].some((text) =>
      (text || '').toLocaleLowerCase('ru').includes(query)));
    matchedCount.textContent = query ? `Найдено ${matches.length} из ${caseMaterials.length}` : `Материалов: ${caseMaterials.length}`;
    materialList.replaceChildren(table('Материалы', ['Файл', 'Загружен', 'Целостность', 'Привязка', 'Доступ'], matches.map((material) => [
      h('div', { class: 'cell-stack' }, h('strong', {}, material.name), h('small', {}, val(material.contentType))),
      date(material.createdAt), mono(material.sha256), mono(material.eventId), h('div', { class: 'cell-stack' },
        link('Скачать', apiPath(`${endpoint}/materials/${id(material.id)}`), { download: true, symbol: 'releases' }),
        material.contentType === 'image/png' && disclosure('Просмотр изображения', h('img', {
          class: 'material-preview', src: apiPath(`${endpoint}/materials/${id(material.id)}`), loading: 'lazy', alt: material.name,
        })),
          material.ocrText && disclosure(material.contentType === 'image/png' ? 'Распознанный текст' : 'Извлечённый текст',
            h('p', { class: 'text-block' }, material.ocrText))),
    ]), query ? 'В материалах дела совпадений нет. Измените запрос или очистите поиск.' : 'Подтверждающие материалы пока не загружены.', { stacked: true }));
  };
  renderMaterials('');
  const materialSearch = h('div', { class: 'panel-body limited', oninput: (event) => renderMaterials(event.target.value) },
    field('Поиск в материалах дела', 'materialSearch', { type: 'search', placeholder: 'Имя файла или текст материала' }));
  const comments = list(item.comments);
  const feedback = h('div', { role: 'status' });
  const revokeMember = (member) => member.username !== currentUser && button('Отозвать', { tone: 'danger-text', onclick: async () => {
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
        panel('Отчёт по делу', h('div', { class: 'panel-body' }, reports)))),
    panel('Хронология дела', [eventsTable(caseEvents), h('div', { class: 'panel-body' }, disclosure('Добавить событие', eventForm))],
      h('div', { class: 'actions' },
        link('Фильтры и снимки', timelineHref({ caseId: item.id, from: item.from, to: item.to }), { tone: 'quiet', symbol: 'arrow' }),
        link('Все события', timelineHref({ from: item.from, to: item.to }), { tone: 'quiet' }))),
    panel('Подтверждающие материалы', [caseMaterials.length > 0 && materialSearch, materialList,
      h('div', { class: 'panel-body' }, disclosure('Загрузить материал', materialForm))], matchedCount),
    h('div', { class: 'equal-grid' },
      panel('Записи по делу', [comments.length ? h('ul', { class: 'comments' }, comments.map((comment) => h('li', {},
        h('header', {}, h('strong', {}, val(comment.author)), h('span', {}, commentKinds[comment.kind] || val(comment.kind)),
          h('time', { datetime: comment.createdAt }, date(comment.createdAt))), h('p', { class: 'text-block' }, comment.text))))
        : h('p', { class: 'empty' }, 'Записей пока нет.'), h('div', { class: 'panel-body' }, disclosure('Добавить запись', commentForm))]),
      panel('Доступ к делу', [members, h('div', { class: 'panel-body stack' }, feedback, disclosure('Предоставить доступ', memberForm))])));
}
