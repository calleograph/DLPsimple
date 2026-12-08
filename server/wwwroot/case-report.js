import { api, field, form, h, isoTime } from './ui.js';

const presets = {
  full: ['Полный отчёт', ['summary', 'security', 'timeline', 'notes', 'materials']],
  management: ['Сводка для руководства', ['summary', 'security', 'materials']],
  operations: ['Административные операции', ['security', 'timeline', 'materials']],
};
const sections = {
  summary: 'Сводка событий', security: 'События безопасности и администрирования',
  timeline: 'Хронология', notes: 'Заметки аналитика', materials: 'Подтверждающие материалы',
};

export function caseReport(endpoint, caseId) {
  const choice = field('Шаблон', 'preset', { choices: Object.fromEntries(
    Object.entries(presets).map(([key, [label]]) => [key, label])) });
  const options = Object.entries(sections).map(([value, label]) => h('label', { class: 'checkbox' },
    h('input', { type: 'checkbox', name: 'sections', value, checked: true }), label));
  const range = h('div', { class: 'filter-grid' },
    field('Начало', 'from', { type: 'datetime-local' }), field('Окончание', 'to', { type: 'datetime-local' }));
  choice.addEventListener('change', (event) => {
    for (const option of options) {
      const input = option.querySelector('input');
      input.checked = presets[event.target.value][1].includes(input.value);
    }
  });
  return form([h('div', { class: 'filter-grid' }, choice,
    field('Формат', 'format', { choices: { pdf: 'PDF', html: 'HTML' } }),
    field('Материалы', 'materials', { choices: { all: 'Все материалы', images: 'Только PNG',
      documents: 'Только PDF и TXT', none: 'Без приложений' } })),
  h('fieldset', { class: 'event-period' }, h('legend', {}, `Период · ${Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'}`),
    range, h('p', { class: 'subtle' }, 'Оставьте поля пустыми, чтобы взять весь период дела.')),
  h('fieldset', { class: 'checkbox-set' }, h('legend', {}, 'Разделы'), options)],
  'Сформировать отчёт', async (values, message) => {
    const selected = values.getAll('sections');
    if (!selected.length) throw new Error('Выберите хотя бы один раздел отчёта.');
    const query = new URLSearchParams({ format: values.get('format'), preset: values.get('preset'),
      materials: values.get('materials'), sections: selected.join(',') });
    for (const name of ['from', 'to']) {
      const time = isoTime(values.get(name));
      if (time) query.set(name, time);
    }
    const report = await api(`${endpoint}/report?${query}`, { binary: true });
    const href = URL.createObjectURL(report);
    h('a', { href, download: `DLPsimple-${caseId}.${values.get('format')}` }).click();
    setTimeout(() => URL.revokeObjectURL(href), 1000);
    message.textContent = 'Отчёт сформирован.';
  }, { compact: true });
}
