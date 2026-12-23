import { summary } from './summary.js';
import { api, button, errorMessage, field, form, h, icon, mfaKey, roleNames, root } from './ui.js';
import { overview, events, policies, diagnostics, audits, users, settings, operations, externalMedia, eventShards, skud } from './pages.js';
import { cases } from './cases.js';
import { devices, releases, remoteInstalls, software } from './fleet.js';
import { assetGroups } from './asset-groups.js';
import { subjectSearch } from './subject-search.js';
import { incidents, integrations, retention, rules, sources } from './governance.js';
import { reportsPage } from './reports.js';
import { notifications } from './notifications.js';
import { apiKeys } from './api-keys.js';
import { fileStores } from './file-stores.js';

const routes = [
  ['Основное', [
    ['overview', 'Обзор', overview], ['devices', 'Устройства', devices],
    ['asset-groups', 'Группы активов', assetGroups, 'активы группы парк компьютеры маска серверы'],
    ['events', 'Хронология', events, 'события мониторинг приложения браузеры'],
    ['cases', 'Расследования', cases, 'инциденты материалы отчёты'],
    ['summary', 'Центр отчётов', summary, 'сводка показатели динамика операторы группы'],
    ['reports', 'Конструктор отчётов', reportsPage, 'отчеты шаблоны рассылка csv html активность время инциденты'],
    ['incidents', 'Инциденты', incidents, 'срабатывания правила безопасность приоритет группа архив'],
    ['notifications', 'Уведомления', notifications, 'оповещения алерты события устройства интеграции'],
  ]],
  ['Управление', [
    ['policies', 'Политики', policies, 'настройки сбора исключения'],
    ['external-media', 'Внешние носители', externalMedia, 'vni usb носители серийные номера'],
    ['retention', 'Хранение данных', retention, 'ретеншн очистка сроки категории'],
    ['api', 'Публичный API', apiKeys, 'api ключи интеграции события доступ вебхуки'],
    ['software', 'Приложения Windows', software, 'инвентаризация установленное ПО версии'],
    ['rules', 'Правила анализа', rules, 'события шаблоны контент условия'],
    ['sources', 'Источники аудита', sources, 'интеграции события корпоративные системы'],
    ['skud', 'СКУД', skud, 'скуд проходная турникет пропуск карта csv'],
    ['integrations', 'Интеграции', integrations, 'ldaps почта smtp exchange syslog siem s3 ollama'],
    ['file-stores', 'Файловые хранилища', fileStores, 'smb unc nas материалы перенос'],
    ['users', 'Учётные записи', users, 'пользователи роли администраторы'],
    ['settings', 'Настройки системы', settings, 'организация время хранение адрес импорт экспорт конфигурация'],
    ['releases', 'Пакеты Windows', releases, 'загрузки клиенты версии'],
    ['remote-install', 'Установка агента', remoteInstalls, 'удаленная установка установка агента утилита пакет домен ключ'],
  ]],
  ['Эксплуатация', [
    ['operations', 'Обслуживание', operations, 'обновления резервные копии откат'],
    ['event-shards', 'Шарды событий', eventShards, 'шарды аналитика события месяцы таблицы'],
    ['diagnostics', 'Диагностика', diagnostics, 'состояние работоспособность ресурсы'],
    ['audit', 'Аудит действий', audits, 'журнал администраторов'],
  ]],
];

const adminOnly = ['devices', 'asset-groups', 'policies', 'retention', 'api', 'software', 'settings', 'releases', 'remote-install', 'diagnostics', 'operations', 'event-shards', 'skud', 'rules', 'sources', 'integrations'];
const ownerOnly = ['users', 'audit', 'file-stores'];
const analystOnly = ['events', 'cases', 'incidents', 'reports', 'notifications'];
const canManage = (role) => role === 'admin' || role === 'owner';
const canInvestigate = (role) => role === 'analyst' || role === 'owner';
let session;
let revision = 0;

function available(key) {
  return (!adminOnly.includes(key) || canManage(session.role)) &&
    (!analystOnly.includes(key) || canInvestigate(session.role)) &&
    (!ownerOnly.includes(key) || session.role === 'owner');
}

const nav = () => routes.map(([group, entries]) => [group, entries.filter(([key]) => available(key))]);

const systemTheme = matchMedia('(prefers-color-scheme: dark)');
let theme = 'glass';
try {
  const saved = localStorage.getItem('dlp-theme');
  if (saved === 'dark' || saved === 'system') theme = saved;
} catch { /* Use the default theme if storage is unavailable. */ }
let density = 'compact';
try {
  const saved = localStorage.getItem('dlp-density');
  if (saved === 'standard') density = saved;
} catch { /* Use the compact default if storage is unavailable. */ }
document.documentElement.dataset.density = density;

function renderTheme(control = document.querySelector('.theme-control')) {
  const dark = theme === 'dark' || (theme === 'system' && systemTheme.matches);
  document.documentElement.dataset.theme = dark ? 'dark' : 'glass';
  if (!control) return;
  control.title = dark ? 'Включить светлую тему' : 'Включить тёмную тему';
  control.setAttribute('aria-label', control.title);
  control.replaceChildren(icon(dark ? 'sun' : 'moon', 21));
}
renderTheme();
systemTheme.addEventListener('change', () => renderTheme());

function renderDensity(control) {
  document.documentElement.dataset.density = density;
  if (!control) return;
  const compact = density === 'compact';
  const title = compact ? 'Компактный режим (нажмите для стандартного)' : 'Стандартный режим (нажмите для компактного)';
  control.title = title;
  control.setAttribute('aria-label', title);
  control.setAttribute('aria-pressed', String(compact));
  const label = control.querySelector('.density-label');
  if (label) label.textContent = compact ? 'Плотно' : 'Обычно';
}
function densityControl() {
  const control = h('button', { type: 'button', class: 'button quiet density-control', onclick: () => {
    density = density === 'compact' ? 'standard' : 'compact';
    renderDensity(control);
    try { localStorage.setItem('dlp-density', density); } catch { /* Keep the mode for the current page. */ }
  } }, icon('density', 17), h('span', { class: 'density-label' }, 'Плотно'));
  renderDensity(control);
  return control;
}

function themeControl() {
  const control = h('button', { type: 'button', class: 'theme-control', onclick: () => {
    theme = document.documentElement.dataset.theme === 'dark' ? 'glass' : 'dark';
    renderTheme(control);
    try { localStorage.setItem('dlp-theme', theme); } catch { /* Keep the choice for the current page. */ }
  } });
  renderTheme(control);
  return control;
}

function brand() {
  return h('span', { class: 'brand' }, h('img', { src: '/mark.svg', alt: '', width: 32, height: 32 }), h('span', {}, 'DLPsimple'));
}

function showAuth(startup, username) {
  const setup = startup.setupRequired;
  const workspace = h('main', { id: 'workspace', class: 'auth-layout', tabindex: '-1' },
    h('aside', { class: 'auth-rail' }, brand(), h('div', { class: 'auth-identification' },
      h('p', { class: 'auth-title' }, 'Мониторинг и расследования'),
      h('p', {}, 'Хронология событий и материалы расследований в корпоративном контуре.'))),
    h('div', { class: 'auth-content' }, h('div', { class: 'auth-tools' }, themeControl()),
      h('div', { class: 'auth-form' })));
  root.replaceChildren(workspace);
  const body = workspace.querySelector('.auth-form');
  const signInFields = [field('Имя пользователя', 'username', { required: true, value: username, autocomplete: 'username', maxlength: 120 }),
    field('Пароль', 'password', { type: 'password', required: true, autocomplete: setup ? 'new-password' : 'current-password' })];
  const fields = setup ? [field('Ключ первичной настройки', 'token', { required: true, type: 'password', autocomplete: 'off',
    hint: 'Ключ выдаётся при установке сервера.' }), field('Название организации', 'organization', { required: true, maxlength: 180 }), ...signInFields]
    : [...signInFields, field('Код аутентификатора', 'code', { required: true, inputmode: 'numeric', autocomplete: 'one-time-code', pattern: '[0-9]{6}', maxlength: 6 })];
  body.append(h('h1', {}, setup ? 'Первичная настройка' : 'Вход в систему'), h('p', { class: 'auth-description' }, setup
    ? 'Создайте учётную запись владельца сервера.' : 'Введите данные локальной учётной записи или выданный псевдоним и пароль каталога. Для входа нужен код аутентификатора.'),
  form(fields, setup ? 'Создать учётную запись' : 'Войти', async (data) => {
    const result = await api(setup ? '/setup' : '/login', { method: 'POST', body: Object.fromEntries(data) });
    if (setup) {
      body.replaceChildren(mfaKey(result, () => showAuth({ setupRequired: false, organization: data.get('organization') }, data.get('username'))));
      body.querySelector('button').focus();
    } else await loadSession();
  }));
}

function searchNav() {
  const results = h('div', { class: 'search-results' });
  const input = h('input', { type: 'search', placeholder: 'Найти раздел', 'aria-label': 'Найти раздел' });
  const label = h('label', { class: 'search-field' }, icon('search', 20), input);
  const sections = h('section', { class: 'stack' }, label, results);
  const showObjects = canInvestigate(session.role);
  const objects = showObjects && h('section', {}, subjectSearch({ includeCases: true, onSelect: () => dialog.close() }));
  const dialog = h('dialog', { class: 'dialog search-dialog', 'aria-labelledby': 'search-title' },
    h('div', { class: 'dialog-body' }, h('h2', { id: 'search-title' }, 'Поиск'),
      showObjects && h('div', { class: 'search-switch actions', role: 'group', 'aria-label': 'Область поиска' },
        h('button', { type: 'button', class: 'button quiet', 'aria-pressed': 'true', onclick: () => switchTo(true) }, 'Компьютеры, пользователи и дела'),
        h('button', { type: 'button', class: 'button quiet', 'aria-pressed': 'false', onclick: () => switchTo(false) }, 'Разделы')),
      objects, sections,
      h('div', { class: 'actions' }, button('Закрыть', { onclick: () => dialog.close() }))));
  function switchTo(useObjects) {
    const switches = dialog.querySelectorAll('.search-switch button');
    switches[0].setAttribute('aria-pressed', String(useObjects));
    switches[1].setAttribute('aria-pressed', String(!useObjects));
    objects.hidden = !useObjects;
    sections.hidden = useObjects;
    (useObjects ? objects.querySelector('input') : input).focus();
  }
  const update = () => {
    const query = input.value.toLocaleLowerCase('ru').trim();
    const matches = nav().flatMap(([, entries]) => entries).filter(([, name, , keywords]) =>
      `${name} ${keywords || ''}`.toLocaleLowerCase('ru').includes(query));
    results.replaceChildren(...(matches.length ? matches.map(([key, name]) => h('a', { href: `#${key}`, onclick: () => dialog.close() }, icon(key, 17), name))
      : [h('p', { class: 'empty' }, 'Раздел не найден. Попробуйте другое название.')]));
  };
  input.addEventListener('input', update);
  update();
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dialog);
  dialog.showModal();
  if (showObjects) switchTo(true);
  else input.focus();
}

function shell(active) {
  const notificationBadge = h('span', { class: 'nav-badge', hidden: true });
  const groups = nav().map(([group, entries]) => entries.length && h('div', { class: 'nav-group' }, h('p', {}, group),
    entries.map(([key, name]) => h('a', { href: `#${key}`, class: 'nav-link', 'aria-current': key === active ? 'page' : null },
      icon(key, 19), name, key === 'notifications' ? notificationBadge : null))));
  const sidebar = h('aside', { class: 'sidebar', id: 'sidebar' }, h('a', { href: '#overview', class: 'brand-link', 'aria-label': 'DLPsimple. Обзор' }, brand()),
    h('nav', { 'aria-label': 'Разделы консоли' }, groups),
    h('div', { class: 'sidebar-account' },
      h('span', { class: 'avatar', 'aria-hidden': 'true' }, session.username?.slice(0, 2).toLocaleUpperCase('ru') || 'D'),
      h('div', {}, h('strong', { title: session.username }, session.username), h('small', {}, roleNames[session.role] || session.role)),
      h('button', { type: 'button', class: 'icon-button logout', 'aria-label': 'Выйти', title: 'Выйти', onclick: async () => {
        try { await api('/logout', { method: 'POST' }); await loadSession(); }
        catch (error) { main.prepend(errorMessage(error)); }
      } }, icon('exit', 19))));
  const toggle = h('button', { type: 'button', class: 'icon-button nav-toggle', 'aria-label': 'Меню разделов',
    'aria-controls': 'sidebar', 'aria-expanded': 'false', onclick: () => {
      const open = sidebar.classList.toggle('is-open');
      toggle.setAttribute('aria-expanded', String(open));
      if (open) (sidebar.querySelector('[aria-current]') || sidebar.querySelector('.nav-link')).focus();
    } }, icon('menu'));
  sidebar.addEventListener('keydown', event => {
    if (event.key !== 'Escape' || !sidebar.classList.contains('is-open')) return;
    sidebar.classList.remove('is-open');
    toggle.setAttribute('aria-expanded', 'false');
    toggle.focus();
  });
  const main = h('main', { class: 'workspace', id: 'workspace', tabindex: '-1', 'aria-busy': 'true' },
    h('div', { class: 'loading', role: 'status' }, h('span', {}, 'Загрузка раздела…')));
  const sectionName = routes.flatMap(([, entries]) => entries).find(([key]) => key === active)?.[1];
  const toolbar = h('header', { class: 'toolbar' }, toggle,
    h('span', { class: 'toolbar-organization', title: session.organization }, session.organization || 'DLPsimple'),
    h('span', { class: 'toolbar-divider', 'aria-hidden': 'true' }), h('span', { class: 'toolbar-section' }, sectionName),
    h('div', { class: 'toolbar-tools' }, button('Поиск', { tone: 'quiet', symbol: 'search', onclick: searchNav }), densityControl(), themeControl()));
  root.replaceChildren(h('div', { class: 'layout' }, sidebar, h('div', { class: 'main-frame' }, toolbar, main)));
  if (available('notifications')) void api('/notifications?limit=1').then(data => {
    if (data?.unread > 0) { notificationBadge.textContent = String(data.unread); notificationBadge.hidden = false; }
  }).catch(() => { /* Badge refresh must not block the open section. */ });
  return main;
}

async function display({ focus = false } = {}) {
  if (!session?.authenticated) return;
  const [route, encoded] = location.hash.slice(1).split('?')[0].split('/');
  const entries = routes.flatMap(([, elements]) => elements);
  const matching = route ? entries.find(([key]) => key === route) : entries[0];
  if (!matching || !available(matching[0])) {
    ++revision;
    const main = shell();
    main.removeAttribute('aria-busy');
    main.replaceChildren(h('h1', { tabindex: '-1' }, matching ? 'Нет доступа к разделу' : 'Раздел не найден'),
      h('p', {}, matching ? `Раздел «${matching[1]}» недоступен для текущей роли.` : 'Проверьте ссылку или выберите раздел в меню.'),
      h('p', {}, h('a', { href: '#overview' }, 'Открыть обзор')));
    if (focus) main.querySelector('h1').focus();
    return;
  }
  const [key, , render] = matching;
  const main = shell(key);
  const localRevision = ++revision;
  try {
    let target;
    try { target = encoded && decodeURIComponent(encoded); } catch { /* Ignore malformed deep links. */ }
    await render(main, { session, key: target, refresh: () => display(), canManage: canManage(session.role), canInvestigate: canInvestigate(session.role) });
    if (localRevision !== revision) return;
    if (focus) main.querySelector('h1')?.focus();
  } catch (error) {
    if (localRevision !== revision) return;
    if (error.status === 401) { await loadSession(); return; }
    main.replaceChildren(errorMessage(error), button('Повторить попытку', { symbol: 'refresh', onclick: () => display() }));
  } finally {
    main.removeAttribute('aria-busy');
  }
}

async function loadSession() {
  try {
    session = await api('/session');
    if (session?.authenticated) await display();
    else showAuth(session || {});
  } catch (error) {
    const main = h('main', { class: 'startup', id: 'workspace', tabindex: '-1' }, brand(), errorMessage(error),
      button('Повторить попытку', { symbol: 'refresh', onclick: loadSession }));
    root.replaceChildren(main);
  }
}

window.addEventListener('hashchange', () => display({ focus: true }));
document.querySelector('.skip-link').addEventListener('click', (event) => {
  event.preventDefault();
  document.querySelector('#workspace')?.focus();
});
loadSession();
