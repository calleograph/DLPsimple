import { api, button, errorMessage, field, form, h, id, link, list, personLabel, severityNames } from './ui.js';

export async function openAddToCaseDialog({ event, onAdded } = {}) {
  if (!event?.id) return;
  const dialog = h('dialog', { class: 'dialog event-detail-dialog', 'aria-labelledby': 'add-to-case-title' });
  const body = h('div', { class: 'dialog-body stack' });
  const close = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  body.append(h('div', { class: 'loading', role: 'status' }, 'Загрузка расследований…'));
  dialog.append(h('div', { class: 'ws-dialog-shell' },
    h('header', { class: 'ws-dialog-head' }, h('div', {},
      h('h2', { id: 'add-to-case-title' }, 'Добавить событие в расследование'),
      h('p', { class: 'ws-dialog-sub' }, `${event.actionLabel || event.action || event.id} · ${event.category || ''}`)), close),
    h('div', { class: 'ws-dialog-body' }, body)));
  document.body.append(dialog);
  dialog.showModal();

  let cases;
  try { cases = list(await api('/cases')); }
  catch (error) { body.replaceChildren(errorMessage(error)); return; }

  const done = (caseId, title, added = true) => {
    body.replaceChildren(
      h('p', { class: 'notice success', role: 'status' }, added ? `Событие добавлено в дело «${title}».` : `Дело «${title}» создано, событие добавлено.`),
      h('div', { class: 'actions' },
        button('Открыть расследование', { tone: 'primary', symbol: 'arrow', onclick: () => {
          dialog.close();
          location.hash = `#cases/${id(caseId)}`;
        } }), close));
    if (onAdded) onAdded(caseId);
  };

  const attach = async (caseId, title) => {
    try {
      await api(`/cases/${id(caseId)}/events`, { method: 'POST', body: { eventId: event.id } });
      done(caseId, title, true);
    } catch (error) { body.append(errorMessage(error)); }
  };

  const existing = cases.length ? form([
    field('Расследование', 'caseId', { required: true,
      choices: Object.fromEntries(cases.map(item => [item.id, `${item.title} · ${severityNames[item.severity] || item.severity}`])),
      hint: 'Событие должно входить в период расследования.' }),
  ], 'Добавить в выбранное дело', async (values) => {
    const selected = cases.find(item => item.id === values.get('caseId'));
    if (selected) await attach(selected.id, selected.title);
  }, { compact: true }) : h('p', { class: 'subtle' }, 'Доступных расследований пока нет. Создайте новое ниже.');

  const occurred = new Date(event.occurredAt);
  const center = Number.isNaN(occurred.valueOf()) ? new Date() : occurred;
  const hours = 86_400_000;
  const from = new Date(center.valueOf() - hours).toISOString();
  const to = new Date(center.valueOf() + hours).toISOString();
  const actionLabel = String(event.actionLabel || event.action || 'Событие').trim();
  const eventHost = event.eventHostname || event.hostname || '';
  const eventAccount = (event.account || event.accountName || event.configuredAccount) ? personLabel(event) : '';
  const defaultTitle = `Проверка: ${actionLabel}${eventHost ? ` · ${eventHost}` : ''}`.slice(0, 180);
  const defaultBasis = [
    `Событие «${actionLabel}»`,
    eventHost ? `на компьютере ${eventHost}` : null,
    eventAccount ? `учётная запись ${eventAccount}` : null,
    `время ${center.toLocaleString('ru-RU')}`,
    `идентификатор ${event.id}`,
  ].filter(Boolean).join(', ').slice(0, 2000);
  const create = form([
    field('Название дела', 'title', { required: true, maxlength: 180, value: defaultTitle, placeholder: 'Например, Проверка действия на рабочей станции' }),
    field('Описание', 'description', { type: 'textarea', rows: 3 }),
    field('Основание расследования', 'basis', { required: true, type: 'textarea', rows: 2, value: defaultBasis,
      hint: 'Уже заполнено по событию — при необходимости уточните.' }),
    field('Критичность', 'severity', { choices: severityNames, value: 'medium' }),
  ], 'Создать дело и добавить событие', async (values) => {
    const created = await api('/cases', { method: 'POST', body: {
      title: values.get('title').trim(), description: values.get('description') || '',
      basis: values.get('basis').trim(), severity: values.get('severity'), from, to,
    } });
    if (!created?.id) throw new Error('Не удалось создать расследование.');
    const title = values.get('title').trim();
    try {
      await api(`/cases/${id(created.id)}/events`, { method: 'POST', body: { eventId: event.id } });
    } catch (error) {
      onAdded?.(created.id);
      throw new Error(`Дело создано, но событие не добавлено: ${error.message}`);
    }
    done(created.id, title, false);
  });

  body.replaceChildren(
    h('p', { class: 'ws-dialog-lead' }, 'Выберите существующее расследование или создайте новое. Период нового дела охватит сутки до и после события.'),
    existing,
    h('hr'),
    h('h3', {}, 'Новое расследование'),
    create);
}
