import { api, button, date, field, form, h, panel, roleNames, table, title } from './ui.js';

const day = 86400000;
const iso = ms => new Date(ms).toISOString().slice(0, 10);
const sum = (rows, key) => rows.reduce((total, row) => total + row[key], 0);
const format = value => value.toLocaleString('ru-RU');
const span = (a, b) => [a, b].map(x => x.split('-').reverse().join('.')).join(' – ') + ' UTC';
const difference = (now, before) => (now > before ? '+' : '') + format(now - before);

function totals({ workload, fleet, operators }) {
  const values = [];
  if (workload) {
    values.push(['Новые дела с моим участием', sum(workload.daily, 'cases'), workload.previousCases],
      ['Новые инциденты', sum(workload.daily, 'incidents'), workload.previousIncidents],
      ['Открытые дела', workload.open], ['На проверке', workload.review],
      ['Незакрытые критические', workload.critical], ['Не закрыты более 7 суток', workload.older]);
  }
  if (fleet) {
    const total = sum(fleet, 'total'), online = sum(fleet, 'online');
    values.push(['Станции на связи', online], ['Вне сети', sum(fleet, 'offline')],
      ['Без первого сигнала', sum(fleet, 'pending')], ['Доля на связи', total ? (100 * online / total).toFixed(1).replace('.', ',') + '%' : '—']);
  }
  if (operators) values.push(['Успешные входы', sum(operators, 'logins'), null],
    ['Экспорты дел', sum(operators, 'exports'), null], ['Запросы отчётов', sum(operators, 'reports'), null]);
  return values.map(([label, count, previous]) => [label, format(count), previous === undefined ? 'Сейчас' : 'За период',
    previous == null ? '—' : format(previous), previous == null ? '—' : difference(count, previous)]);
}

function kpis(result, canManage) {
  const values = [];
  const { workload, fleet } = result;
  if (workload) {
    values.push(['Новые дела', sum(workload.daily, 'cases'), workload.previousCases, 'за период', '#cases'],
      ['Новые инциденты', sum(workload.daily, 'incidents'), workload.previousIncidents, 'за период', '#incidents'],
      ['Открытые дела', workload.open, null, 'сейчас', '#cases'],
      ['На проверке', workload.review, null, 'сейчас', '#cases'],
      ['Критические', workload.critical, null, 'не закрыты', '#incidents'],
      ['Старше 7 суток', workload.older, null, 'не закрыты', '#cases']);
  }
  if (fleet) {
    const total = sum(fleet, 'total'), online = sum(fleet, 'online');
    values.push(['Станции на связи', online, null, total ? `${format(total)} всего` : 'нет данных', canManage ? '#devices' : null]);
  }
  if (values.length < 6 && result.operators) {
    values.push(['Входы операторов', sum(result.operators, 'logins'), null, 'за период', '#audit']);
  }
  return values.slice(0, 8);
}

export async function summary(main, { session, refresh }) {
  const query = new URLSearchParams(location.hash.split('?')[1]);
  const key = 'dlp-summary-days-' + session.username;
  const presets = [7, 30, 90];
  let preferred = 30;
  try {
    const value = Number(localStorage.getItem(key));
    if (presets.includes(value)) preferred = value;
  } catch { /* Storage is optional. */ }
  const today = Date.now();
  const from = query.get('from') || iso(today - day * (preferred - 1));
  const to = query.get('to') || iso(today);
  const params = new URLSearchParams({ from, to });
  const result = await api('/management-summary?' + params);
  const exportUrl = '/management-summary/export?' + params;
  const period = span(result.from, result.to);
  const previous = span(result.previousFrom, result.previousTo);
  const activeDays = from === iso(today - day * (preferred - 1)) && to === iso(today) ? preferred : null;
  let active = query.get('view') || 'totals';
  const navigate = (a, b) => {
    const hash = '#summary?' + new URLSearchParams({ from: a, to: b, view: active });
    if (location.hash === hash) refresh();
    else location.hash = hash;
  };
  const filter = form([
    h('div', { class: 'filter-grid summary-dates' },
      field('С даты (UTC)', 'from', { type: 'date', value: from, required: true }),
      field('По дату включительно', 'to', { type: 'date', value: to, required: true })),
  ], 'Сформировать', async values => {
    const a = values.get('from'), b = values.get('to');
    if (a > b || Date.parse(b) - Date.parse(a) >= 366 * day) throw new Error('Выберите от 1 до 366 дней.');
    navigate(a, b);
  }, { compact: true });
  const shortcuts = presets.map(days => {
    const buttonEl = button(days + ' дней', { tone: activeDays === days ? '' : 'quiet', onclick: () => {
      try { localStorage.setItem(key, String(days)); } catch { /* Current window only. */ }
      const now = Date.now();
      navigate(iso(now - (days - 1) * day), iso(now));
    } });
    buttonEl.setAttribute('aria-pressed', String(activeDays === days));
    return buttonEl;
  });
  filter.querySelector('.form-actions').append(h('div', { class: 'summary-presets', role: 'group', 'aria-label': 'Быстрый выбор периода' }, ...shortcuts));

  const sections = new Map();
  function add(id, name, heads, read, note, fixed = false) {
    sections.set(id, { name, render: () => {
      const rows = read(result);
      if (id === 'daily') {
        const max = Math.max(1, ...rows.flatMap(row => row.slice(1)));
        for (const row of rows) {
          for (const i of [1, 2]) {
            const count = row[i];
            row[i] = h('div', { class: 'daily-count' }, count,
              h('progress', { max, value: count, 'aria-hidden': 'true' }));
          }
        }
      }
      const report = table(name + ' · ' + (fixed ? 'Состояние на момент выгрузки' : period), heads, rows,
        'Нет данных для отчёта.', { report: 'summary', columns: heads.map((_, i) => i), stacked: true,
          exportUrl, exportRows: read, reportNote: note });
      if (id === 'totals') {
        for (const row of report.querySelectorAll('tbody tr')) {
          const cells = [...row.children];
          if (cells.length !== 5) continue;
          const basis = cells[2].querySelector('.table-cell-value')?.textContent.trim();
          if (basis !== 'Сейчас') continue;
          const merged = cells[3];
          merged.colSpan = 2;
          merged.replaceChildren(
            h('span', { class: 'table-cell-label', 'aria-hidden': 'true' }, 'Сравнение'),
            h('div', { class: 'table-cell-value subtle' }, 'Текущее состояние'));
          cells[4].remove();
        }
      }
      return panel(name, [
        h('div', { class: 'panel-body summary-note' },
          h('p', { class: 'subtle' }, note, ' · ', fixed ? 'Состояние на момент выгрузки' : period)),
        report]);
    } });
  }
  add('totals', 'Сводные показатели', ['Показатель', 'Значение', 'Основа', 'Ранее', 'Разница'], totals,
    'Предыдущий период — ' + previous + '. Срез «Сейчас» отражает текущее состояние независимо от дат.');
  if (result.workload) add('daily', 'Динамика по дням', ['Дата UTC', 'Новые дела', 'Новые инциденты'],
    data => data.workload.daily.map(row => [row.day, row.cases, row.incidents]),
    'Дела учитываются по текущему членству. Инциденты включают все доступные записи по дате создания.');
  if (result.fleet) add('groups', 'Связь по группам', ['Группа', 'Всего', 'На связи', 'Вне сети', 'Без сигнала'],
    data => data.fleet.map(row => [row.group || 'Без группы', row.total, row.online, row.offline, row.pending]),
    'Прямое членство, без отозванных устройств. Станция на связи, если сигнал получен за последние три минуты.', true);
  if (result.operators) add('operators', 'Работа операторов', ['Учётная запись', 'Текущая роль', 'Доступ', 'Входы', 'Новые дела', 'Заметки', 'Экспорты дел', 'Запросы отчётов'],
    data => data.operators.map(row => [row.name, roleNames[row.role], row.active ? 'Активна' : 'Отключена',
      row.logins, row.created, row.notes, row.exports, row.reports]),
    'Действия по журналу за период. Роль и доступ показаны на текущий момент. Запрос выгрузки не подтверждает сохранение файла.');
  if (!sections.has(active)) active = 'totals';
  const content = h('div', { class: 'summary-content' });
  const switcher = h('div', { class: 'summary-tabs', role: 'tablist', 'aria-label': 'Выбор отчёта' });
  function show(id) {
    active = id;
    for (const tab of switcher.children) {
      tab.setAttribute('aria-selected', String(tab.value === id));
    }
    content.replaceChildren(sections.get(id).render());
  }
  for (const [id, section] of sections) {
    const tab = button(section.name, { onclick: () => {
      show(id);
      history.replaceState(null, '', '#summary?' + new URLSearchParams({ from, to, view: id }));
    } });
    tab.value = id;
    tab.setAttribute('role', 'tab');
    tab.classList.add('summary-tab');
    switcher.append(tab);
  }
  show(active);
  const canManage = session.role === 'admin' || session.role === 'owner';
  const cards = kpis(result, canManage).map(([label, value, previousValue, basis, href]) => {
    const content = [h('span', { class: 'summary-kpi-label' }, label),
      h('strong', { class: 'summary-kpi-value' }, format(value)),
      h('small', {}, previousValue == null ? basis
        : `${basis} · ранее ${format(previousValue)} · ${difference(value, previousValue)}`)];
    return href ? h('a', { class: 'summary-kpi', href, title: 'Открыть раздел' }, ...content) : h('article', { class: 'summary-kpi' }, ...content);
  });
  main.replaceChildren(
    title('Центр отчётов', 'Срез на ' + date(result.generatedAt) + ' · ' + period,
      button('Обновить', { symbol: 'refresh', onclick: refresh })),
    h('section', { class: 'summary-controls' },
      filter,
      h('small', { class: 'subtle' }, 'Быстрый выбор запоминается для вашей учётной записи в этом браузере.'),
      h('span', { class: 'summary-period-label' }, period)),
    cards.length > 0 && h('div', { class: 'summary-kpis' }, cards),
    h('div', { class: 'summary-report' },
      h('div', { class: 'summary-tabs-bar' }, switcher),
      content));
}
