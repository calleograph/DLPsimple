import { api, field, form, h, date, icon, list } from './ui.js';

export function timelineHref(values) {
  const query = new URLSearchParams(Object.entries(values).filter(([, value]) => value));
  return query.size ? `#events?${query}` : '#events';
}

export function subjectSearch({ period = () => ({}), destination = timelineHref, onSelect } = {}) {
  const search = form([field('Компьютер или учётная запись', 'subject', {
    type: 'search', placeholder: 'Имя ПК или логин', required: true,
    minlength: 2, maxlength: 160, autocomplete: 'off', spellcheck: 'false',
  })], 'Найти', async (values, message) => {
    const term = values.get('subject').trim();
    if (term.length < 2) throw new Error('Введите хотя бы два символа имени или логина.');
    message.append(h('p', { class: 'subtle' }, 'Ищем в принятых событиях…'));
    try {
      const filter = period();
      const lookup = new URLSearchParams({ q: term, ...filter });
      const data = await api(`/events/subjects?${lookup}`);
      if (values.get('subject') !== message.closest('form').elements.subject.value) { message.replaceChildren(); return; }
      const groups = [
        ['Компьютеры и источники', 'devices', list(data.devices).map(item => ({
          label: item.hostname, stamp: item.lastSeenAt, value: { deviceId: item.deviceId },
          hint: item.sourceKind === 'wef' ? 'Коллектор WEF' : item.sourceKind === 'windows' ? 'Рабочая станция' : 'Источник событий',
        }))],
        ['Учётные записи', 'users', list(data.accounts).map(item => ({
          label: item.account, stamp: item.lastSeenAt, value: { account: item.account }, hint: 'Логин из события',
        }))],
      ];
      if (!groups.some(([, , items]) => items.length)) {
        message.replaceChildren(h('p', { class: 'subtle' }, 'В событиях за выбранный период совпадений нет. Проверьте начало имени или расширьте период.'));
        return;
      }
      message.replaceChildren(h('div', { class: 'subject-results' }, groups.filter(([, , items]) => items.length)
        .map(([group, symbol, items]) => h('section', {}, h('h3', {}, group), h('ul', {}, items.map(item =>
          h('li', {}, h('a', { href: destination({ ...filter, ...item.value }), onclick: onSelect }, icon(symbol, 18),
            h('span', {}, h('strong', {}, item.label), h('small', {}, `${item.hint} · последнее событие ${date(item.stamp)}`)), icon('arrow', 16)))))))));
    } catch (error) {
      message.replaceChildren();
      throw error;
    }
  }, { compact: true });
  search.classList.add('subject-form');
  return search;
}
