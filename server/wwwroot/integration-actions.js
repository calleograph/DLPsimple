import { api, confirmAction, disclosure, field, form, h, id } from './ui.js';

const incidentChannels = {
  smtp: ['Уведомить по SMTP', 'Сервер отправит только идентификатор инцидента на адрес из настроек интеграции.'],
  syslog: ['Передать в SIEM', 'Сервер отправит идентификаторы инцидента и события, критичность и статус по Syslog/TLS.'],
};

function choices(items, kind) {
  return Object.fromEntries(items.filter(item => item.kind === kind).map(item => [item.id, item.name]));
}

export function incidentDelivery(incident, items) {
  return Object.entries(incidentChannels).map(([kind, [label, description]]) => {
    const options = choices(items, kind);
    if (!Object.keys(options).length) return null;
    return disclosure(label, form([field('Интеграция', 'integrationId', { choices: options })], label,
      async (values, message) => {
        if (!await confirmAction(label, description, 'Отправить')) return;
        await api(`/incidents/${id(incident.id)}/delivery`, {
          method: 'POST', body: { integrationId: values.get('integrationId'), kind },
        });
        message.textContent = kind === 'smtp' ? 'Письмо принято SMTP-сервером.' : 'Запись отправлена по Syslog/TLS.';
      }, { compact: true }));
  });
}

export function materialActions(endpoint, material, items, refresh) {
  const url = `${endpoint}/materials/${id(material.id)}`;
  const s3 = choices(items, 's3');
  const ollama = choices(items, 'ollama');
  const copy = Object.keys(s3).length > 0 && disclosure('Хранение в S3', [
    material.s3Copy && h('a', { href: `/api/v1${url}/s3-copy`, download: true }, 'Скачать проверенную копию'),
    form([field('Хранилище', 'integrationId', { choices: s3, value: material.s3Copy })], 'Сохранить зашифрованную копию',
      async (values) => {
        await api(`${url}/s3-copy`, { method: 'POST', body: Object.fromEntries(values) });
        await refresh();
      }, { compact: true }),
  ]);
  const analyze = Object.keys(ollama).length > 0 && material.ocrText && disclosure('Локальный анализ',
    form([field('Интеграция Ollama', 'integrationId', { choices: ollama })], 'Получить черновик',
      async (values, message) => {
        if (!await confirmAction('Передать извлечённый текст локальной модели?',
          'Сначала проверьте извлечённый текст. Модель получит до 12 000 знаков этого материала.', 'Передать текст')) return;
        const answer = await api(`${url}/analysis`, { method: 'POST', body: Object.fromEntries(values) });
        message.replaceChildren(h('strong', {}, `Черновик · ${answer.model}`),
          answer.truncated && h('p', { class: 'subtle' }, 'Текст материала был сокращён.'),
          h('p', { class: 'text-block' }, answer.draft));
      }, { compact: true }));
  return [copy, analyze];
}
