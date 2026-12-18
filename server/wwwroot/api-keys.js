import { api, button, confirmAction, copy, date, disclosure, errorMessage, field, form, h, id, link,
  list, listDetails, mono, panel, pill, table, title } from './ui.js';

const scopeNames = { 'events.read': 'Чтение событий', 'incidents.read': 'Чтение инцидентов',
  'reports.read': 'Запуск сохранённых отчётов' };

export async function apiKeys(main, { refresh }) {
  const [items, settings] = await Promise.all([api('/api-keys').then(list), api('/settings')]);
  const feedback = h('div', { role: 'status' });
  const scopes = h('fieldset', { class: 'checkbox-set' }, h('legend', {}, 'Права ключа'),
    Object.entries(scopeNames).map(([key, label]) => h('label', { class: 'checkbox' },
      h('input', { type: 'checkbox', name: 'scope', value: key }), label)));
  const create = form([
    field('Название ключа', 'name', { required: true, maxlength: 120, hint: 'Например: «SIEM-интеграция» или «Отчётность».' }),
    scopes,
  ], 'Создать ключ', async values => {
    const result = await api('/api-keys', { method: 'POST', body: {
      name: values.get('name'), scopes: values.getAll('scope'),
    } });
    const copied = h('small', { role: 'status' });
    create.replaceWith(h('section', { class: 'mfa-key' }, h('h3', {}, 'Ключ публичного API создан'),
      h('p', {}, 'Сохраните ключ в защищённом месте. После закрытия значение больше не отображается.'),
      listDetails([['Название', result.name], ['Префикс', mono(result.prefix)],
        ['Ключ', h('span', { class: 'mfa-value' }, mono(result.token))],
        ['Права', list(result.scopes).map(scope => scopeNames[scope] || scope).join(', ')]]),
      h('div', { class: 'actions' }, button('Скопировать ключ', { onclick: () => copy(result.token, copied) }),
        button('Ключ сохранён', { tone: 'primary', onclick: refresh })), copied));
  });
  const rows = items.map(item => [
    h('div', { class: 'cell-stack' }, h('strong', {}, item.name), h('small', {}, `Создан: ${item.createdBy || '—'}`)),
    mono(item.prefix),
    list(item.scopes).map(scope => scopeNames[scope] || scope).join(', ') || '—',
    pill(item.enabled ? 'Активен' : 'Отозван', item.enabled ? 'good' : 'neutral'),
    item.lastUsedAt ? date(item.lastUsedAt) : '—',
    date(item.createdAt),
    item.enabled && button('Отозвать', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Отозвать ключ API?', `Ключ «${item.name}» (${item.prefix}…) перестанет работать.`, 'Отозвать ключ')) return;
      try { await api(`/api-keys/${id(item.id)}`, { method: 'DELETE' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } }),
  ]);
  const enabled = settings.apiEnabled === true;
  main.replaceChildren(
    title('Публичный API',
      'Ключи с ограниченными правами для чтения событий, инцидентов и запуска сохранённых отчётов. API по умолчанию выключен.',
      link('Настройки системы', '#settings', { tone: 'quiet' })),
    feedback,
    panel('Состояние API', h('div', { class: 'panel-body stack' },
      h('div', { class: 'actions' }, pill(enabled ? 'Публичный API включён' : 'Публичный API выключен', enabled ? 'good' : 'neutral')),
      h('p', { class: 'text-block' }, enabled
        ? 'Запросы с действующим ключом обслуживаются по адресам /api/v1/public/events, /api/v1/public/incidents и /api/v1/public/reports/{id}/run.'
        : 'Включите параметр «Разрешить публичный API» в настройках системы, чтобы ключи начали работать. Даже при включённом API без действующего ключа запросы отклоняются.'))),
    disclosure('Новый ключ', create),
    panel('Ключи API', table('Ключи публичного API',
      ['Название', 'Префикс', 'Права', 'Статус', 'Последнее использование', 'Создан', 'Управление'], rows,
      'Ключи публичного API ещё не созданы.')));
}
