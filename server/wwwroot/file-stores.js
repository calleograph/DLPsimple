import { api, button, confirmAction, date, disclosure, errorMessage, field, form, h, id, list, link, mono,
  panel, pill, table, title } from './ui.js';

const kinds = { local: 'Локальный каталог', mounted: 'Смонтированный том', smb: 'Сетевая папка SMB' };
const formats = { png: 'Изображения PNG', pdf: 'Документы PDF', txt: 'Текстовые файлы TXT' };
const defaultStore = 'PostgreSQL';

function choices(profiles) {
  return { '': defaultStore, ...Object.fromEntries(profiles.map(profile => [profile.id, profile.name])) };
}

function profileSummary(profile) {
  const { originalCount, originalBytes, previousCount, pendingCleanup } = profile;
  const name = h('strong', {}, profile.name);
  if (!Number.isFinite(originalCount) || !Number.isFinite(originalBytes)) return name;
  const unit = ['Б', 'КиБ', 'МиБ', 'ГиБ', 'ТиБ'];
  let size = originalBytes, index = 0;
  while (size >= 1024 && index < unit.length - 1) { size /= 1024; index++; }
  return h('div', { class: 'cell-stack' }, name,
    h('small', { title: `${originalBytes.toLocaleString('ru-RU')} байт` },
      `Оригиналов: ${originalCount.toLocaleString('ru-RU')} · ${size.toLocaleString('ru-RU', { maximumFractionDigits: 2 })}\u00a0${unit[index]}`),
    previousCount > 0 && h('small', {}, `Прежних копий:\u00a0${previousCount}`),
    pendingCleanup > 0 && h('small', {}, `В очереди очистки:\u00a0${pendingCleanup}`));
}

function credentials(profile) {
  return [
    field('Учётная запись SMB', 'username', { required: true, maxlength: 256, value: profile?.username, autocomplete: 'off' }),
    field('Пароль SMB', 'password', { type: 'password', required: !profile, maxlength: 512, autocomplete: 'new-password',
      hint: profile && 'Оставьте поле пустым, чтобы сохранить действующий пароль.' }),
    field('Домен SMB', 'domain', { maxlength: 128, value: profile?.domain }),
  ];
}

export async function fileStores(main, { refresh }) {
  const catalog = await api('/file-stores');
  const profiles = list(catalog.profiles);
  const kind = field('Тип хранилища', 'kind', { choices: kinds, value: 'local' });
  const address = h('div');
  const login = h('div', { class: 'stack' });

  function connectionFields() {
    const type = kind.querySelector('select').value;
    const smb = type === 'smb';
    address.replaceChildren(smb
      ? field('Адрес сетевой папки', 'address', { required: true, maxlength: 2048,
        placeholder: 'smb://nas.example.org/share/dlpsimple', hint: 'Укажите полный UNC-путь или адрес smb://.' })
      : field('Относительный путь', 'address', { required: true, maxlength: 2048, placeholder: 'investigations',
        hint: type === 'mounted' ? 'Путь внутри подготовленного на сервере тома.' : 'Путь внутри каталога хранилищ сервера.' }));
    login.replaceChildren(...(smb ? credentials() : []));
  }
  kind.querySelector('select').addEventListener('change', connectionFields);
  connectionFields();
  const create = disclosure('Добавить хранилище', form([
    field('Название', 'name', { required: true, maxlength: 120 }), kind, address, login,
  ], 'Создать хранилище', async (values) => {
    await api('/file-stores', { method: 'POST', body: Object.fromEntries(values) });
    await refresh();
  }));
  const rows = profiles.map(profile => {
    const endpoint = `/file-stores/${id(profile.id)}`;
    const feedback = h('div', { role: 'status' });
    const checkState = h('div', { class: 'cell-stack', role: 'status' });
    function showCheck(status, checkedAt, message) {
      const state = status === 'ok' ? pill('Доступно', 'good') : status === 'error'
        ? pill('Ошибка проверки', 'bad') : pill('Не проверено');
      checkState.replaceChildren(state, ...(checkedAt ? [h('small', {}, date(checkedAt))] : []),
        ...(message ? [h('small', { class: 'text-block' }, message)] : []));
    }
    showCheck(profile.lastCheckStatus, profile.lastCheckedAt, profile.lastCheckMessage);
    const check = button('Проверить', { onclick: async (event) => {
      const control = event.currentTarget;
      control.disabled = true;
      checkState.replaceChildren(pill('Выполняется проверка', 'info'));
      try {
        const result = await api(`${endpoint}/check`, { method: 'POST' });
        showCheck(result.status, result.checkedAt || new Date(), result.message);
      } catch (error) {
        checkState.replaceChildren(errorMessage(error));
      } finally {
        control.disabled = false;
      }
    } });
    const edit = disclosure('Настроить', form([
      field('Название', 'name', { required: true, maxlength: 120, value: profile.name }),
      ...(profile.kind === 'smb' ? credentials(profile) : []),
    ], 'Сохранить', async (values) => {
      const body = Object.fromEntries(values);
      if (!body.password) delete body.password;
      await api(endpoint, { method: 'PATCH', body });
      await refresh();
    }, { compact: true }));
    const remove = button('Удалить', { tone: 'danger-text', onclick: async (event) => {
      const control = event.currentTarget;
      if (!await confirmAction('Удалить профиль хранилища?', profile.name, 'Удалить профиль')) return;
      control.disabled = true;
      try {
        await api(endpoint, { method: 'DELETE' });
        await refresh();
      } catch (error) {
        feedback.replaceChildren(errorMessage(error));
      } finally {
        control.disabled = false;
      }
    } });
    return [profileSummary(profile), kinds[profile.kind] || profile.kind, mono(profile.address), checkState,
      h('div', { class: 'cell-stack' }, h('div', { class: 'actions' }, check, remove), feedback, edit)];
  });
  const assignments = new Map(list(catalog.assignments).map(entry => [entry.format, entry.storageId]));
  const assignmentForms = Object.entries(formats).map(([format, label]) => {
    const destination = field(label, 'storageId', { choices: choices(profiles), value: assignments.get(format) });
    const select = destination.querySelector('select');
    const editor = form([destination], `Сохранить ${format.toUpperCase()}`, async (values, message) => {
      select.disabled = true;
      try {
        await api('/file-store-assignments', { method: 'PUT', body: { format, storageId: values.get('storageId') || null } });
        message.replaceChildren(h('p', { class: 'notice success' }, 'Назначение сохранено.'));
      } finally {
        select.disabled = false;
      }
    }, { compact: true });
    select.addEventListener('change', () => editor.querySelector('.form-message').replaceChildren());
    return editor;
  });
  main.replaceChildren(title('Файловые хранилища', 'Подключения и назначения для материалов, загружаемых в дела.'),
    panel('Подключения', [h('div', { class: 'panel-body stack' }, create),
      table('Файловые хранилища', ['Название', 'Тип', 'Адрес', 'Состояние', 'Действия'], rows,
        'Хранилища пока не подключены.', { stacked: true, report: 'stores', columns: [0,1,2,3] })]),
    panel('Хранение новых файлов', h('div', { class: 'panel-body stack' },
      h('p', {}, 'Назначение действует для новых файлов. Уже загруженные материалы можно перенести из дела.'),
      h('div', { class: 'filter-grid' }, assignmentForms))));
}

export function caseFileMove(endpoint, files, onChanged) {
  const body = h('div');
  const toggle = disclosure('Перенести материалы', body);
  const eligible = files.filter(file => file.canMove);
  if (!eligible.length) return null;
  toggle.addEventListener('toggle', async () => {
    if (!toggle.open || body.hasChildNodes()) return;
    body.replaceChildren(h('p', { role: 'status' }, 'Загружаем хранилища…'));
    try {
      const catalog = await api('/file-stores');
      const destinations = choices(list(catalog.profiles));
      const source = field('Откуда перенести', 'source', { choices: { all: 'Все хранилища', ...destinations }, value: 'all' });
      const sourceSelect = source.querySelector('select');
      const materialFields = h('fieldset', { class: 'checkbox-set' },
        h('legend', {}, 'Материалы для переноса'),
        eligible.map(file => h('label', { class: 'checkbox' },
          h('input', { type: 'checkbox', name: 'materialIds', value: file.id }),
          h('span', { class: 'cell-stack text-block' }, h('span', {}, file.name), h('small', { class: 'subtle' })))));
      const inputs = [...materialFields.querySelectorAll('input')];
      const estimate = h('p', { class: 'subtle', role: 'status' });
      const cleanupResult = h('div', { role: 'status' });
      let running = false;
      const selectedForCleanup = () => eligible.filter((file, index) =>
        file.previousCopies > 0 && inputs[index].checked && !inputs[index].disabled);
      const cleanup = button('Очистить исходные копии', { tone: 'danger-text', onclick: async () => {
        if (running) return;
        const files = selectedForCleanup();
        if (files.length > 40) {
          cleanupResult.replaceChildren(errorMessage(new Error('Выберите до 40 файлов.')));
          return;
        }
        if (!files.length || !await confirmAction('Удалить исходные копии?',
          `Будут удалены прежние копии выбранных материалов (${files.length}).`, 'Удалить исходные копии')) return;
        running = true;
        filterMaterials();
        cleanupResult.replaceChildren(h('p', {}, 'Удаляем исходные копии…'));
        try {
          const result = await api(`${endpoint}/materials/clean-sources`, { method: 'POST',
            body: { materialIds: files.map(file => file.id) } });
          const items = list(result.items);
          updateFiles(items);
          const cleaned = items.filter(file => file.status === 'cleaned').length;
          const unchanged = items.filter(file => file.status === 'unchanged').length;
          showResults(cleanupResult, items, `Передано на очистку: ${cleaned}. Без изменений: ${unchanged}.`);
        } catch (error) {
          cleanupResult.replaceChildren(errorMessage(error));
        } finally {
          running = false;
          filterMaterials();
        }
      } });
      function filterMaterials() {
        eligible.forEach((file, index) => {
          const visible = sourceSelect.value === 'all' || sourceSelect.value === (file.storageId || '');
          const label = inputs[index].closest('label');
          label.hidden = !visible;
          const copies = label.querySelector('small');
          copies.hidden = !file.previousCopies;
          copies.textContent = file.previousCopies ? `Прежних копий: ${file.previousCopies}` : '';
          inputs[index].disabled = !visible;
          if (!visible) inputs[index].checked = false;
        });
        const selected = eligible.filter((_, index) => inputs[index].checked && !inputs[index].disabled);
        const size = selected.reduce((sum, file) => sum + (file.size ?? 0), 0);
        estimate.textContent = `Выбрано файлов: ${selected.length}. Общий размер: ${size.toLocaleString('ru-RU')} байт.`;
        cleanup.disabled = running || !selectedForCleanup().length;
      }
      function updateFiles(items, storageId) {
        for (const result of items) {
          const file = eligible.find(candidate => candidate.id === result.id);
          if (!file) continue;
          if (result.status === 'moved') Object.assign(file, {
            storageId, storageName: destinations[storageId || ''], previousCopies: (file.previousCopies || 0) + 1,
          });
          if (result.status === 'cleaned') file.previousCopies = 0;
        }
        const completed = new Set(items.filter(file => file.status !== 'failed').map(file => file.id));
        inputs.forEach(input => { if (completed.has(input.value)) input.checked = false; });
        onChanged();
      }
      function showResults(target, items, summary) {
        const failed = items.filter(file => file.status === 'failed');
        target.replaceChildren(h('p', { class: `notice ${failed.length ? 'error' : 'success'}` }, `${summary} Ошибок: ${failed.length}.`));
        if (failed.length) target.append(h('ul', {}, failed.map(file => h('li', {},
            eligible.find(item => item.id === file.id)?.name || file.id, ' — ', file.error || 'Операция не выполнена.'))));
      }
      sourceSelect.addEventListener('change', filterMaterials);
      materialFields.addEventListener('change', filterMaterials);
      body.replaceChildren(form([
        h('div', { class: 'field-row' }, source, field('Куда перенести', 'storageId', { choices: destinations })),
        materialFields, estimate, h('div', { class: 'actions' }, cleanup), cleanupResult,
      ], 'Перенести выбранные', async (values, message) => {
        if (running) throw new Error('Дождитесь окончания операции с хранилищем.');
        const materialIds = values.getAll('materialIds');
        if (!materialIds.length || materialIds.length > 40) throw new Error('Выберите от 1 до 40 файлов.');
        const storageId = values.get('storageId') || null;
        running = true;
        cleanupResult.replaceChildren();
        filterMaterials();
        message.replaceChildren(h('p', {}, `Переносим материалы. Файлов: ${materialIds.length}.`));
        try {
          const result = await api(`${endpoint}/materials/move`, { method: 'POST', body: { materialIds, storageId } });
          const items = list(result.items);
          updateFiles(items, storageId);
          const moved = items.filter(file => file.status === 'moved').length;
          const unchanged = items.filter(file => file.status === 'unchanged').length;
          showResults(message, items, `Перенесено: ${moved}. Уже на месте: ${unchanged}.`);
        } catch (error) {
          message.replaceChildren(errorMessage(error));
        } finally {
          running = false;
          filterMaterials();
        }
      }, { compact: true }));
      filterMaterials();
    } catch (error) {
      body.replaceChildren(errorMessage(error), link('Открыть настройки хранилищ', '#file-stores', { tone: 'quiet' }));
    }
  });
  return toggle;
}
