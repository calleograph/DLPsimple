import { api, field, form, h, date, icon, list } from './ui.js';

export function timelineHref(values) {
  const query = new URLSearchParams(Object.entries(values).filter(([, value]) => value));
  return query.size ? `#events?${query}` : '#events';
}

export function subjectSearch({ period = () => ({}), destination = timelineHref, onSelect, includeCases = false } = {}) {
  const search = form([field(includeCases ? 'Компьютер, пользователь или дело' : 'Компьютер или пользователь', 'subject', {
    type: 'search', placeholder: includeCases ? 'Имя ПК, логин или название дела' : 'Имя ПК или логин', required: true,
    minlength: 2, maxlength: 160, autocomplete: 'off', spellcheck: 'false',
  })], 'Найти', async (values, message) => {
    const term = values.get('subject').trim();
    if (term.length < 2) throw new Error('Введите хотя бы два символа имени или логина.');
    message.append(h('p', { class: 'subtle' }, 'Ищем регистрации и принятые события…'));
    try {
      const filter = period();
      const lookup = new URLSearchParams({ q: term, ...filter });
      const [data, cases] = await Promise.all([api(`/events/subjects?${lookup}`),
        includeCases ? api(`/cases?${new URLSearchParams({ q: term })}`).then(list) : []]);
      if (values.get('subject') !== message.closest('form').elements.subject.value) { message.replaceChildren(); return; }
      const groups = [
        ['Компьютеры и источники', 'devices', list(data.devices).map(item => ({
          label: item.hostname, stamp: item.lastSeenAt,
          value: item.sourceKind === 'windows' ? { subjectDeviceId: item.deviceId } : { deviceId: item.deviceId },
          hint: item.sourceKind === 'wef' ? 'Коллектор WEF' : item.sourceKind === 'windows' ? 'Рабочая станция' : 'Источник событий',
        }))],
        ['Пользователи', 'users', list(data.accounts).map(item => {
          const name = item.accountName || item.directoryName || item.account;
          const selectedName = item.accountName || item.directoryName || (/^S-1-/i.test(item.account || '') ? '' : item.account);
          return { label: name, stamp: item.lastSeenAt, value: { accountName: selectedName || item.account },
            hint: item.devices ? `Учётная запись Windows · компьютеров: ${item.devices}` : 'Учётная запись Windows' };
        })],
        ['Назначенные учётные записи', 'users', list(data.configuredAccounts).map(item => ({
          label: item.configuredAccount, stamp: item.lastSeenAt, value: { configuredAccount: item.configuredAccount },
          hint: 'Назначена в настройке браузера',
        }))],
        ['Расследования', 'cases', cases.map(item => ({
          label: item.title, href: `#cases/${encodeURIComponent(item.id)}`, hint: `Создано ${date(item.createdAt)}`,
        }))],
      ];
      if (!groups.some(([, , items]) => items.length)) {
        message.replaceChildren(h('p', { class: 'subtle' }, includeCases
          ? 'Совпадений нет. Проверьте имя, логин или название дела.'
          : 'Совпадений нет. Проверьте имя или логин и расширьте период событий.'));
        return;
      }
      message.replaceChildren(h('div', { class: 'subject-results' }, groups.filter(([, , items]) => items.length)
        .map(([group, symbol, items]) => h('section', {}, h('h3', {}, group), h('ul', {}, items.map(item =>
          h('li', {}, h('a', { href: item.href || destination({ ...filter, ...item.value }), onclick: onSelect }, icon(symbol, 18),
            h('span', {}, h('strong', {}, item.label), h('small', {}, item.stamp
              ? `${item.hint} · последнее событие ${date(item.stamp)}` : item.hint)), icon('arrow', 16)))))))));
    } catch (error) {
      message.replaceChildren();
      throw error;
    }
  }, { compact: true });
  search.classList.add('subject-form');
  return search;
}
