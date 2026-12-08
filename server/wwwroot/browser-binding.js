import { api, button, confirmAction, date, disclosure, errorMessage, field, form, h, id, listDetails } from './ui.js';

export function browserBindingEditor(source, refresh) {
  const current = source.browserBinding;
  const endpoint = `/sources/${id(source.id)}/browser-binding`;
  const saved = current?.active ? h('option', { value: current.deviceId }, `${current.hostname} · ${current.deviceId.slice(0, 8)}`) : null;
  const fields = form([
    field('Регистрация Windows', 'deviceId', {
      required: true, choices: { '': 'Выберите регистрацию из результатов' },
    }),
    field('Назначенная учётная запись (необязательно)', 'configuredAccount', {
      maxlength: 160, value: current?.configuredAccount, autocomplete: 'off',
      hint: 'Укажите согласованный логин для этой установки. Он будет показан как назначенный.',
    }),
  ], 'Сохранить привязку', async (values) => {
    await api(endpoint, { method: 'PUT', body: Object.fromEntries(values) });
    await refresh();
  }, { compact: true });
  const select = fields.elements.deviceId;
  if (saved) {
    select.append(saved);
    select.value = saved.value;
  }
  const search = form([field('Имя компьютера', 'computer', {
    type: 'search', required: true, maxlength: 128, autocomplete: 'off',
  })], 'Найти регистрацию', async (values, message) => {
    const text = values.get('computer').trim();
    if (!text) throw new Error('Введите имя компьютера или его часть.');
    const query = new URLSearchParams({ q: text, status: 'active', size: '25' });
    const page = await api(`/fleet/devices?${query}`);
    const previous = select.value;
    const placeholder = h('option', { value: '' }, 'Выберите регистрацию из результатов');
    const results = page.items.map(item => h('option', { value: item.id },
      [item.hostname, item.group, item.id.slice(0, 8)].filter(Boolean).join(' · ')));
    if (saved && !page.items.some(item => item.id === saved.value)) results.unshift(saved);
    select.replaceChildren(placeholder, ...results);
    if (results.some(option => option.value === previous)) select.value = previous;
    else if (page.items.length === 1) select.value = page.items[0].id;
    if (!page.items.length) message.append('Действующих регистраций с таким именем нет.');
    else {
      if (page.total > page.items.length) message.append('Показаны первые 25 регистраций. Уточните имя компьютера.');
      select.focus();
    }
  }, { compact: true });
  const feedback = h('div', { role: 'status' });
  const clear = current && button('Снять привязку', { tone: 'danger-text', onclick: async () => {
    if (!await confirmAction('Снять привязку браузера?', 'Последующие события останутся без назначенного компьютера и логина.', 'Снять привязку')) return;
    try { await api(endpoint, { method: 'DELETE' }); await refresh(); }
    catch (error) { feedback.replaceChildren(errorMessage(error)); }
  } });
  return disclosure('Привязка браузера', [current && listDetails([
    ['Текущая регистрация', current.hostname], ['Действует с', date(current.boundAt)],
    ['Состояние', current.active ? 'Действует' : 'Регистрация Windows отозвана'],
  ]), search, fields, clear, feedback]);
}
