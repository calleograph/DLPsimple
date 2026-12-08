import { api, button, confirmAction, date, disclosure, errorMessage, field, form, h, id, list, mono, table } from './ui.js';

export function directoryCaField({ required = false } = {}) {
  return field('Сертификаты УЦ в формате PEM', 'caPem', {
    type: 'textarea', rows: 4, maxlength: 65536, required,
    hint: 'Используйте открытые сертификаты корпоративных УЦ. Данные доверия применяются только к этому профилю.',
  });
}

export function directoryProfile(item, refresh, manageMappings) {
  const route = `/integrations/${id(item.id)}/directory`;
  const body = h('div', { class: 'stack' });
  const details = disclosure(item.name, body);
  details.addEventListener('toggle', async () => {
    if (!details.open || body.hasChildNodes()) return;
    body.append(h('p', { role: 'status' }, 'Загружаем настройки доверия…'));
    try { render(await api(`${route}/trust`)); }
    catch (error) {
      body.replaceChildren(errorMessage(error));
      details.addEventListener('toggle', () => { if (!details.open) body.replaceChildren(); }, { once: true });
    }
  });
  return details;

  function render(trust) {
    const certificates = list(trust.certificates);
    const mode = field('Источник доверия', 'mode', {
      choices: { system: 'Системные УЦ сервера', custom: 'УЦ этого профиля' }, value: trust.mode,
    });
    const caField = directoryCaField({ required: true });
    const upload = caField.querySelector('textarea');
    const updateVisibility = () => {
      upload.disabled = mode.querySelector('select').value !== 'custom';
      caField.hidden = upload.disabled;
    };
    mode.addEventListener('change', updateVisibility);
    updateVisibility();
    const replaceTrust = form([mode, caField], 'Сохранить доверие', async values => {
      const useSystem = values.get('mode') === 'system';
      if (!await confirmAction('Изменить доверие LDAPS?', useSystem
        ? 'Для этого подключения будут применяться системные УЦ сервера.'
        : 'Новые сертификаты заменят список УЦ этого профиля. Подключение потребуется проверить снова.',
      'Сохранить доверие')) return;
      await api(`${route}/trust`, { method: 'PATCH', body: { caPem: useSystem ? '' : values.get('caPem') } });
      await refresh();
    });
    const found = h('div', { 'aria-live': 'polite' });
    const search = form([h('div', { class: 'field-row' },
      field('Тип записей', 'kind', { choices: { users: 'Пользователи', groups: 'Группы' } }),
      field('Начало имени или логина', 'q', { type: 'search', required: true, minlength: 2, maxlength: 100, autocomplete: 'off' }))],
    'Найти в каталоге', async values => {
      found.replaceChildren(h('p', {}, 'Выполняем запрос каталога…'));
      try {
        const query = new URLSearchParams({ kind: values.get('kind'), q: values.get('q').trim() });
        const result = await api(`${route}?${query}`);
        found.replaceChildren(...[table('Результаты поиска в каталоге', ['Имя', 'Логин', 'DN'], list(result.items).map(entry => [
          entry.name, entry.login || '—', entry.dn,
        ]), 'В настроенном Base DN совпадений нет.', { stacked: true }), result.truncated &&
          h('p', { class: 'subtle' }, 'Показано до 25 записей. Уточните начало имени или логина.')].filter(Boolean));
      } catch (error) {
        found.replaceChildren();
        throw error;
      }
    }, { compact: true });
    body.replaceChildren(...[h('p', {}, trust.mode === 'custom' ? 'Используются УЦ этого профиля.' : 'Используются системные УЦ сервера.'),
      certificates.length > 0 && table('Доверенные УЦ', ['Сертификат', 'SHA-256', 'Действителен до'],
        certificates.map(certificate => [certificate.subject, mono(certificate.sha256), date(certificate.notAfter)]),
        'В профиле ещё нет сертификатов.', { stacked: true }),
      disclosure('Изменить доверие', replaceTrust),
      h('div', { class: 'stack' }, h('h3', {}, 'Пользователи и группы'),
        h('p', { class: 'subtle' }, 'Поиск использует служебную учётную запись в настроенном Base DN.'), search, found),
      manageMappings && snapshotPanel(route)].filter(Boolean));
  }
}

function snapshotPanel(route) {
  const content = h('div', { class: 'stack' });
  const details = disclosure('Синхронизация и роли групп', content);
  details.addEventListener('toggle', async () => {
    if (!details.open || content.hasChildNodes()) return;
    content.append(h('p', { role: 'status' }, 'Загружаем последний снимок…'));
    try { render(await api(`${route}/snapshot`)); }
    catch (error) { content.replaceChildren(errorMessage(error)); }
  });
  return details;

  function render(snapshot) {
    const groups = list(snapshot.groups);
    const users = list(snapshot.users);
    const status = h('div', { role: 'status' });
    const sync = button('Синхронизировать каталог', { tone: 'quiet', symbol: 'refresh', onclick: async event => {
      const control = event.currentTarget;
      if (!await confirmAction('Обновить снимок каталога?',
        'Будет прочитано до 250 пользователей и 250 групп из Base DN. Сопоставления сохраняются только для групп из нового снимка.',
        'Синхронизировать')) return;
      control.disabled = true;
      status.replaceChildren(h('p', {}, 'Читаем записи каталога…'));
      try { render(await api(`${route}/sync`, { method: 'POST' })); }
      catch (error) { status.replaceChildren(errorMessage(error)); }
      finally { control.disabled = false; }
    } });
    const mapping = { '': 'Без роли', analyst: 'Аналитик ИБ', admin: 'Администратор' };
    let map;
    if (groups.length) {
      const group = field('Группа из снимка', 'group', { choices: Object.fromEntries(groups.map(value => [value.id, value.name])) });
      const role = field('Роль группы', 'role', { choices: mapping });
      const roleValue = () => {
        role.querySelector('select').value = groups.find(value => value.id === group.querySelector('select').value)?.role || '';
      };
      group.addEventListener('change', roleValue);
      roleValue();
      map = form([h('div', { class: 'field-row' }, group, role)], 'Сохранить сопоставление', async values => {
        await api(`${route}/groups/${id(values.get('group'))}/role`, { method: 'PATCH', body: { role: values.get('role') } });
        render(await api(`${route}/snapshot`));
      }, { compact: true });
    }
    content.replaceChildren(...[
      h('p', {}, 'Владелец обновляет снимок вручную. Сопоставления определяют роли пользователей каталога при входе. Учитывается прямое членство.'),
      h('p', {}, snapshot.synchronizedAt
        ? `Последний снимок ${date(snapshot.synchronizedAt)} · пользователей ${users.length} · групп ${groups.length}`
        : 'Каталог ещё не синхронизирован.'),
      h('div', { class: 'actions' }, sync), status, map,
      groups.length && table('Группы и сопоставления', ['Имя', 'DN', 'Роль'],
        groups.map(group => [group.name, group.dn, mapping[group.role || '']]), 'Групп нет.', { stacked: true }),
      users.length && disclosure('Пользователи в снимке', table('Пользователи из каталога', ['Имя', 'Логин', 'DN'],
        users.map(user => [user.name, user.login || '—', user.dn]), 'Пользователей нет.', { stacked: true })),
    ].filter(Boolean));
  }
}
