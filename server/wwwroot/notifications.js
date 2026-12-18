import { api, button, date, h, panel, pill, table, title, val } from './ui.js';

const kindNames = { incident: 'Инцидент', device: 'Устройство', integration: 'Интеграция', system: 'Система' };
const severityNames = { info: 'Информация', warning: 'Предупреждение', critical: 'Критично' };
const severityTone = { info: 'info', warning: 'warn', critical: 'bad' };

export async function notifications(main, { refresh }) {
  const data = await api('/notifications?limit=100');
  const items = Array.isArray(data.items) ? data.items : [];
  const feedback = h('div', { role: 'status' });
  const readAll = button('Отметить все прочитанными', { onclick: async () => {
    try { await api('/notifications/read-all', { method: 'POST' }); await refresh(); }
    catch (error) { feedback.replaceChildren(h('p', { class: 'notice error' }, error.message)); }
  } });
  const rows = items.map(item => {
    const read = item.read ? button('Прочитано', { tone: 'quiet', disabled: true }) : button('Прочитать', {
      tone: 'quiet', onclick: async () => {
        try { await api(`/notifications/${encodeURIComponent(item.id)}/read`, { method: 'POST' }); await refresh(); }
        catch (error) { feedback.replaceChildren(h('p', { class: 'notice error' }, error.message)); }
      } });
    return [date(item.createdAt),
      h('div', { class: 'cell-stack' }, pill(severityNames[item.severity] || val(item.severity),
        severityTone[item.severity] || 'neutral'), h('small', {}, kindNames[item.kind] || val(item.kind))),
      h('div', { class: 'cell-stack' }, h('strong', {}, item.title), item.body && h('small', {}, item.body)),
      pill(item.read ? 'Прочитано' : 'Новое', item.read ? 'neutral' : 'info'),
      read];
  });
  main.replaceChildren(title('Уведомления',
    `Непрочитанных: ${Number(data.unread || 0)}. Оповещения о новых инцидентах, состоянии агентов и ошибках интеграций.`,
    button('Обновить', { symbol: 'refresh', onclick: refresh }), data.unread ? readAll : null),
    feedback,
    panel('Лента уведомлений', table('Уведомления',
      ['Время', 'Тип и важность', 'Содержание', 'Статус', 'Действие'], rows,
      'Уведомлений пока нет.')));
}
