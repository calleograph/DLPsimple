import { accountDisplay, button, eventThumb, h, val } from './ui.js';

const DAY = 86_400_000;
const monthLabel = new Intl.DateTimeFormat('ru-RU', { month: 'long', year: 'numeric', timeZone: 'UTC' });
const calendarLabel = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'long', timeZone: 'UTC' });
const weekdays = ['Понедельник', 'Вторник', 'Среда', 'Четверг', 'Пятница', 'Суббота', 'Воскресенье'];
const weekdayAbbreviations = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс'];
const localDayLabel = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'long' });
const localTime = new Intl.DateTimeFormat('ru-RU', { timeStyle: 'medium' });

export const utcDay = (value) => value.toISOString().split('T')[0];

export function monthStart(value, offset = 0) {
  const month = new Date(`${utcDay(value)}T00:00:00Z`);
  month.setUTCDate(1);
  month.setUTCMonth(month.getUTCMonth() + offset);
  return month;
}

export function dayBounds(day, range) {
  const dayStart = new Date(`${day}T00:00:00Z`);
  const start = new Date(Math.max(dayStart, range.start));
  const end = range.end.valueOf() < dayStart.valueOf() + DAY
    ? range.end.toISOString()
    : `${day}T23:59:59.999999Z`;
  return { start: start.toISOString(), end };
}

export function calendarView({ month, range, events, limited, activeDay, chooseDay, changeMonth, collapsible = false,
    collapsed = false, onToggle = null }) {
  const firstDay = utcDay(range.start);
  const lastDay = utcDay(range.end);
  const previous = monthStart(month, -1);
  const following = monthStart(month, 1);
  const totals = new Map();
  for (const event of events) {
    const eventTime = new Date(event.occurredAt);
    if (Number.isNaN(eventTime.valueOf())) continue;
    const day = utcDay(eventTime);
    totals.set(day, (totals.get(day) || 0) + 1);
  }
  const rows = [];
  const offset = (month.getUTCDay() + 6) % 7;
  const daysInMonth = (following - month) / DAY;
  for (let week = 0; week < Math.ceil((offset + daysInMonth) / 7); week++) {
    const cells = [];
    for (let weekday = 0; weekday < 7; weekday++) {
      const number = week * 7 + weekday - offset + 1;
      if (number < 1 || number > daysInMonth) {
        cells.push(h('td', { 'aria-hidden': 'true' }));
        continue;
      }
      const dateValue = new Date(month.valueOf() + (number - 1) * DAY);
      const day = utcDay(dateValue);
      const enabled = day >= firstDay && day <= lastDay;
      const count = totals.get(day);
      const countLabel = count ? `В выборке: ${count}` : limited ? 'В выборке строк нет' : 'Подходящих записей: 0';
      const cell = h('button', { type: 'button', class: 'calendar-day', disabled: !enabled,
        'aria-label': `${calendarLabel.format(dateValue)}, UTC. ${enabled ? countLabel : 'Вне выбранного периода'}`,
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
  h('p', { class: 'calendar-note' }, 'Дни отмечены по UTC. Числа относятся к исходной выборке по фильтрам. Выберите день, чтобы запросить его события отдельно.',
    limited && ' Прочерк означает, что день не представлен в ограниченной выборке.'),
  h('table', { class: 'calendar-table' }, h('caption', { class: 'sr-only' }, `События по дням за ${monthLabel.format(month)} (UTC)`),
    h('thead', {}, h('tr', {}, weekdays.map((name, index) => h('th', { scope: 'col', 'aria-label': name }, weekdayAbbreviations[index])))), h('tbody', {}, rows)));
}

export function timelineView(events, categoryName, description, options = {}) {
  if (!events.length) return h('p', { class: 'empty' }, 'За выбранный период события не найдены. Проверьте фильтры и доступность источников.');
  const groups = new Map();
  for (const event of events) {
    const timestamp = new Date(event.occurredAt);
    const day = Number.isNaN(timestamp.valueOf()) ? 'Время события не указано' : localDayLabel.format(timestamp);
    if (!groups.has(day)) groups.set(day, []);
    groups.get(day).push(event);
  }
  return h('div', { class: 'timeline-view event-cards-view' }, [...groups].map(([day, items]) =>
    h('section', { class: 'timeline-day' }, h('h3', { class: 'timeline-day-title' }, day,
      h('span', { class: 'count' }, `${items.length} событ.`)),
    h('div', { class: 'event-card-grid' }, items.map((item) => {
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
    })))));
}
