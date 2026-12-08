import { apiPath, button, date, h, id, link } from './ui.js';

export function caseGallery(endpoint, materials) {
  const entries = materials.filter(item => item.contentType === 'image/png');
  if (!entries.length) return h('p', { class: 'empty' }, 'Снимков по этому запросу нет.');
  return h('ul', { class: 'evidence-gallery' }, entries.map(item => {
    const url = apiPath(`${endpoint}/materials/${id(item.id)}`);
    const open = button('Открыть снимок', { onclick: () => openImage(item, url) });
    open.setAttribute('aria-label', `Открыть снимок ${item.name}`);
    return h('li', {},
      h('img', { src: url, alt: '', loading: 'lazy' }),
      h('strong', {}, item.name), h('time', { datetime: item.createdAt }, date(item.createdAt)), open);
  }));
}

function openImage(item, url) {
  const heading = h('h2', { id: 'case-image-heading' }, item.name);
  const image = h('img', { src: url, alt: item.name, class: 'evidence-image fit' });
  const zoom = h('div', { class: 'evidence-image-scroll', tabindex: '0', role: 'region',
    'aria-label': 'Область просмотра изображения' }, image);
  const notice = h('p', { role: 'status' });
  image.addEventListener('error', () => { notice.textContent = 'Снимок недоступен. Проверьте права на дело.'; });
  const resize = () => {
    image.classList.toggle('fit', scale.value === 'fit');
    image.style.inlineSize = scale.value === 'fit' || !image.naturalWidth
      ? '' : `${image.naturalWidth * Number(scale.value)}px`;
  };
  const scale = h('select', { 'aria-label': 'Масштаб снимка', onchange: resize },
    [['fit', 'По размеру окна'], ['0.5', '50 %'], ['1', '100 %'], ['1.5', '150 %'], ['2', '200 %']]
    .map(([value, name]) => h('option', { value }, name)));
  image.addEventListener('load', resize);
  const dialog = h('dialog', { class: 'dialog evidence-viewer', 'aria-labelledby': heading.id },
    h('div', { class: 'dialog-body' }, heading, h('div', { class: 'actions' },
      scale, link('Скачать оригинал', url, { download: true, symbol: 'releases' }),
      button('Закрыть', { onclick: () => dialog.close() })), notice, zoom));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dialog);
  dialog.showModal();
}
