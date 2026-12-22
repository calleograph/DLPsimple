import { accountDisplay, button, eventThumb, h, val } from './ui.js';

const pad = (value) => String(value).padStart(2, '0');
const localDay = (value) => `${value.getFullYear()}-${pad(value.getMonth() + 1)}-${pad(value.getDate())}`;
const parseDay = (key) => {
  const [year, month, day] = key.split('-').map(Number);
  return new Date(year, month - 1, day);
};
const startOfDay = (key) => parseDay(key);
const endOfDay = (key) => {
  const value = parseDay(key);
  return new Date(value.getFullYear(), value.getMonth(), value.getDate(), 23, 59, 59, 999);
};
const zone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
const monthLabel = new Intl.DateTimeFormat('ru-RU', { month: 'long', year: 'numeric' });
const calendarLabel = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'long' });
const weekdays = ['Понедельник', 'Вторник', 'Среда', 'Четверг', 'Пятница', 'Суббота', 'Воскресенье'];
const weekdayAbbreviations = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс'];
const localDayLabel = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'long' });
const localTime = new Intl.DateTimeFormat('ru-RU', { timeStyle: 'medium' });
const number = (value) => value.toLocaleString('ru-RU');
const stepSize = () => (matchMedia('(max-width: 760px)').matches ? 25 : 50);

export const utcDay = localDay;

export function monthStart(value, offset = 0) {
  const date = value instanceof Date ? value : new Date(value);
  return new Date(date.getFullYear(), date.getMonth() + offset, 1);
}

export function dayBounds(day, range) {
  const dayStart = startOfDay(day);
  const dayEnd = endOfDay(day);
  const start = new Date(Math.max(dayStart.valueOf(), range.start instanceof Date ? range.start.valueOf() : Date.parse(range.start)));
  const end = new Date(Math.min(dayEnd.valueOf(), range.end instanceof Date ? range.end.valueOf() : Date.parse(range.end)));
  return { start: start.toISOString(), end: end.toISOString() };
}

export function calendarView({ month, range, events, limited, activeDay, chooseDay, changeMonth, collapsible = false,
    collapsed = false, onToggle = null }) {
  const firstDay = localDay(range.start instanceof Date ? range.start : new Date(range.start));
  const lastDay = localDay(range.end instanceof Date ? range.end : new Date(range.end));
  const previous = monthStart(month, -1);
  const following = monthStart(month, 1);
  const totals = new Map();
  for (const event of events) {
    const eventTime = new Date(event.occurredAt);
    if (Number.isNaN(eventTime.valueOf())) continue;
    const day = localDay(eventTime);
    totals.set(day, (totals.get(day) || 0) + 1);
  }
  const rows = [];
  const year = month.getFullYear();
  const monthIndex = month.getMonth();
  const offset = (new Date(year, monthIndex, 1).getDay() + 6) % 7;
  const daysInMonth = new Date(year, monthIndex + 1, 0).getDate();
  for (let week = 0; week < Math.ceil((offset + daysInMonth) / 7); week++) {
    const cells = [];
    for (let weekday = 0; weekday < 7; weekday++) {
      const number = week * 7 + weekday - offset + 1;
      if (number < 1 || number > daysInMonth) {
        cells.push(h('td', { 'aria-hidden': 'true' }));
        continue;
      }
      const dateValue = new Date(year, monthIndex, number);
      const day = localDay(dateValue);
      const enabled = day >= firstDay && day <= lastDay;
      const count = totals.get(day);
      const countLabel = count ? `В выборке: ${count}` : limited ? 'В выборке строк нет' : 'Подходящих записей: 0';
      const cell = h('button', { type: 'button', class: 'calendar-day', disabled: !enabled,
        'aria-label': `${calendarLabel.format(dateValue)}. ${enabled ? countLabel : 'Вне выбранного периода'}`,
        'aria-pressed': String(day === activeDay), onclick: () => chooseDay(day) }, h('strong', {}, number),
      enabled && h('small', { 'aria-hidden': 'true' }, count ?? (limited ? '—' : '0')));
      cells.push(h('td', {}, cell));
    }
    rows.push(h('tr', {}, cells));
  }
  const previousButton = button('', { tone: 'quiet', symbol: 'back', title: 'Предыдущий месяц', onclick: () => changeMonth(previous) });
  const nextButton = button('', { tone: 'quiet', symbol: 'arrow', title: 'Следующий месяц', onclick: () => changeMonth(following) });
  previousButton.setAttribute('aria-label', 'Предыдущий месяц');
  nextButton.setAttribute('aria-label', 'Следующий месяц');
  previousButton.disabled = month.valueOf() <= monthStart(range.start).valueOf();
  nextButton.disabled = following.valueOf() > monthStart(range.end).valueOf();
  const toggle = collapsible && onToggle ? button(collapsed ? 'Показать' : 'Свернуть',
    { tone: 'quiet', symbol: 'calendar', onclick: onToggle }) : null;
  if (toggle) toggle.setAttribute('aria-expanded', String(!collapsed));
  const header = h('header', { class: 'calendar-toolbar' },
    previousButton, h('h3', { class: 'calendar-month', tabindex: '-1' }, monthLabel.format(month)), nextButton, toggle);
  if (collapsed) return h('section', { class: 'calendar-view is-collapsed' }, header);
  return h('section', { class: 'calendar-view' }, header,
  h('p', { class: 'calendar-note' }, `Дни отмечены по местному времени (${zone}). Числа относятся к исходной выборке по фильтрам. Выберите день, чтобы запросить его события отдельно.`,
    limited && ' Прочерк означает, что день не представлен в ограниченной выборке.'),
  h('table', { class: 'calendar-table' }, h('caption', { class: 'sr-only' }, `События по дням за ${monthLabel.format(month)} (${zone})`),
    h('thead', {}, h('tr', {}, weekdays.map((name, index) => h('th', { scope: 'col', 'aria-label': name }, weekdayAbbreviations[index])))), h('tbody', {}, rows)));
}

export function timelineView(events, categoryName, description, options = {}) {
  if (!events.length) return h('p', { class: 'empty' }, 'За выбранный период события не найдены. Проверьте фильтры и доступность источников.');
  const root = h('div', { class: 'timeline-view event-cards-view' });
  let visible = stepSize();

  function renderGroup(day, items) {
    const cards = items.map((item) => {
      const timestamp = new Date(item.occurredAt);
      const thumb = eventThumb(item, { canReadScreenshots: options.canReadScreenshots === true,
        userName: accountDisplay(item) || item.eventHostname || '', compact: false });
      const meta = [categoryName(item.category), item.eventHostname, accountDisplay(item),
        item.resultLabel || item.result].filter(Boolean);
      return h('article', { class: 'event-card', 'data-category': item.category },
        thumb && h('div', { class: 'event-card-thumb' }, thumb),
        h('div', { class: 'event-card-body' },
          h('header', { class: 'event-card-head' },
            h('time', { datetime: item.occurredAt }, Number.isNaN(timestamp.valueOf()) ? '—' : localTime.format(timestamp)),
            h('strong', { class: 'event-card-title' }, val(item.actionLabel || item.action))),
          meta.length > 0 && h('p', { class: 'event-card-meta' }, meta.join(' · ')),
          description(item)));
    });
    return h('section', { class: 'timeline-day' },
      h('h3', { class: 'timeline-day-title' }, day, h('span', { class: 'count' }, `${items.length} событ.`)),
      h('div', { class: 'event-card-grid' }, cards));
  }

  function draw(focusMore = false) {
    const shown = events.slice(0, visible);
    const groups = new Map();
    for (const event of shown) {
      const timestamp = new Date(event.occurredAt);
      const day = Number.isNaN(timestamp.valueOf()) ? 'Время события не указано' : localDayLabel.format(timestamp);
      if (!groups.has(day)) groups.set(day, []);
      groups.get(day).push(event);
    }
    const nodes = [...groups].map(([day, items]) => renderGroup(day, items));
    if (events.length > visible) {
      const remaining = events.length - visible;
      nodes.push(h('div', { class: 'events-more' },
        h('span', { class: 'subtle' }, `Показано ${number(shown.length)} из ${number(events.length)} · осталось ${number(remaining)}`),
        button(`Показать ещё ${number(Math.min(stepSize(), remaining))}`, { symbol: 'arrow', onclick: () => {
          visible += stepSize();
          draw(true);
        } })));
    } else if (events.length > stepSize()) {
      nodes.push(h('div', { class: 'events-more' },
        h('span', { class: 'subtle' }, `Показано ${number(shown.length)} из ${number(events.length)}`)));
    }
    root.replaceChildren(...nodes);
    if (focusMore) root.querySelector('.events-more button')?.focus();
  }
  draw();
  return root;
}
