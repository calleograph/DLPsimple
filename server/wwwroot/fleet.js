import { api, button, confirmAction, copy, date, disclosure, errorMessage, field, form, h, id,
  link, list, listDetails, metadata, mono, panel, pill, safeDownload, table, title, val } from './ui.js';
import { deviceGroupForm } from './pages.js';
import { timelineHref } from './subject-search.js';
import { openUpdateDialog, workstation } from './workstation.js';

const deviceStates = { online: ['На связи', 'good'], offline: ['Вне сети', 'warn'],
  pending: ['Ожидает первого сигнала', 'neutral'], revoked: ['Отозвано', 'bad'] };
const number = (value) => value.toLocaleString('ru-RU');

export async function devices(main, options) {
  if (options.key) return workstation(main, { deviceId: options.key, refresh: options.refresh, canInvestigate: options.canInvestigate, canViewScreenshots: options.session?.role === 'owner' });
  const { refresh, canInvestigate } = options;
  const query = new URLSearchParams(location.hash.split('?')[1] || '');
  const [data, hierarchy] = await Promise.all([api(`/fleet/devices?${query}`), api('/fleet/groups')]);
  const parents = new Map(hierarchy.map(item => [item.name, item.parent]));
  const groupPath = name => {
    const path = [name];
    for (let parent = parents.get(name); parent && !path.includes(parent); parent = parents.get(parent))
      path.unshift(parent);
    return path.join(' › ');
  };
  const items = data.items;
  const groups = data.groups.filter(Boolean);
  const selectedGroup = query.has('group') ? `group:${query.get('group')}` : '';
  const selected = new Set();
  const feedback = h('div', { role: 'status' });
  const count = h('span', { class: 'count', role: 'status' });
  const filter = form([h('div', { class: 'filter-grid' },
    field('Имя устройства', 'q', { type: 'search', maxlength: 128, value: query.get('q') }),
    field('Группа', 'group', { choices: { '': 'Все группы', 'group:': 'Без группы',
      ...Object.fromEntries(groups.map(name => [`group:${name}`, groupPath(name)])) }, value: selectedGroup }),
    field('Вложенные группы', 'includeDescendants', { choices: { '': 'Только выбранная группа', true: 'Включить дочерние' },
      value: query.get('includeDescendants') }),
    field('Состояние', 'status', { choices: { '': 'Все состояния',
      ...Object.fromEntries(Object.entries(deviceStates).map(([key, value]) => [key, value[0]])) }, value: query.get('status') }),
    field('Версия агента', 'version', { choices: { '': 'Все версии', ...Object.fromEntries(data.versions.map(v => [v, v])) },
      value: query.get('version') }))], 'Применить фильтры', async values => {
    const next = new URLSearchParams();
    for (const key of ['sort', 'direction', 'size']) if (query.has(key)) next.set(key, query.get(key));
    for (const key of ['q', 'status', 'version']) if (values.get(key)?.trim()) next.set(key, values.get(key).trim());
    if (values.get('group')) {
      next.set('group', values.get('group').slice('group:'.length));
      if (next.get('group') && values.get('includeDescendants')) next.set('includeDescendants', 'true');
    }
    changePage(next);
  }, { compact: true });
  filter.querySelector('.form-actions').append(link('Сбросить', '#devices', { tone: 'quiet' }));
  const groupsEditor = form([
    field('Имя группы', 'name', { required: true, maxlength: 80, list: 'fleet-group-names' }),
    field('Родитель', 'parent', { choices: { '': 'Верхний уровень',
      ...Object.fromEntries(hierarchy.map(item => [`group:${item.name}`, groupPath(item.name)])) } }),
  ], 'Сохранить группу', async (values) => {
    await api('/fleet/groups', { method: 'PUT', body: { name: values.get('name').trim(),
      parent: values.get('parent').slice('group:'.length) } });
    await refresh();
  }, { compact: true });

  const tokenForm = form([field('Срок действия, минут', 'minutes', { type: 'number', required: true, min: 1, max: 120, value: 30 }),
    field('Группа нового устройства', 'group', { maxlength: 80, list: 'fleet-group-names',
      hint: 'Устройство без группы получает общую политику.' })], 'Выпустить ключ', async (values, message) => {
    const token = await api('/enrollment-tokens', { method: 'POST', body: { minutes: Number(values.get('minutes')), group: values.get('group').trim() } });
    const copied = h('small', { role: 'status' });
    message.replaceChildren(h('div', { class: 'notice success' }, h('p', {}, `Действует до ${date(token.expiresAt)}.`),
      h('p', { class: 'mfa-value' }, mono(token.token)), button('Скопировать ключ', { onclick: () => copy(token.token, copied) }), copied));
  });
  const changeGroup = form([field('Назначить группу', 'group', { maxlength: 80, list: 'fleet-group-names',
    hint: 'Пустое поле снимает назначение и возвращает общую политику.' })], 'Изменить группу', async (values, message) => {
    if (!selected.size) return;
    const group = values.get('group').trim();
    const confirmed = await confirmAction('Изменить группу устройств?',
      `Рабочих станций: ${number(selected.size)}. ${group ? `Группа «${group}».` : 'Будет применена общая политика.'}`, 'Изменить группу');
    if (!confirmed) return;
    const result = await api('/fleet/devices/group', { method: 'PATCH', body: { ids: [...selected], group } });
    await refresh();
    main.ownerDocument.getElementById('fleet-feedback')?.append(`Группа изменена у ${number(result.updated)} устройств.`);
  }, { compact: true });
  feedback.id = 'fleet-feedback';
  const bulkUpdate = button('Обновить клиенты', { tone: 'quiet', symbol: 'releases', onclick: () => {
    const chosen = items.filter(item => selected.has(item.id));
    void openUpdateDialog({ devices: chosen, refresh });
  } });
  const bulk = h('div', { class: 'fleet-bulk', hidden: true }, h('div', { class: 'fleet-bulk-actions' }, changeGroup, bulkUpdate));
  const assignable = items.filter(item => !item.revoked);
  const selectPage = h('input', { type: 'checkbox', 'aria-label': 'Выбрать все действующие устройства на странице',
    disabled: !assignable.length, onchange: () => {
      selected.clear();
      if (selectPage.checked) for (const item of assignable) selected.add(item.id);
      for (const input of directory.querySelectorAll('input[data-station]')) input.checked = selectPage.checked;
      updateSelection();
    } });
  const rows = items.map(item => {
    const revoke = !item.revoked && button('Отозвать', { tone: 'danger-text', onclick: async () => {
      if (!await confirmAction('Отозвать устройство?', `${item.hostname || item.id} потеряет доступ к серверу.`, 'Отозвать устройство')) return;
      try { await api(`/devices/${id(item.id)}/revoke`, { method: 'POST' }); await refresh(); }
      catch (error) { feedback.replaceChildren(errorMessage(error)); }
    } });
    const checkbox = !item.revoked && h('input', { type: 'checkbox', 'data-station': item.id,
      'aria-label': `Выбрать ${item.hostname}`, onchange: event => {
        if (event.currentTarget.checked) selected.add(item.id);
        else selected.delete(item.id);
        updateSelection();
      } });
    return [checkbox, h('div', { class: 'cell-stack' }, canInvestigate
      ? h('a', { class: 'table-link', href: `#devices/${id(item.id)}` }, val(item.hostname))
      : h('strong', {}, val(item.hostname)), h('small', {}, val(item.os))),
      item.group ? groupPath(item.group) : 'Без группы', pill(...(deviceStates[item.status] || [val(item.status), 'neutral'])), mono(item.version),
      date(item.lastSeen), val(item.policyVersion), val(item.queueDepth),
      disclosure('Сведения', [listDetails([['Идентификатор', mono(item.id)], ['Зарегистрировано', date(item.registeredAt)],
        ['Источник', item.sourceStatus && metadata(item.sourceStatus)], ['Ошибка', item.error]]),
      !item.revoked && hardwareDetails(item.id),
      !item.revoked && deviceGroupForm(item, refresh), !item.revoked && item.group && deploymentKey(item), revoke])];
  });
  const sortFields = [null, 'hostname', 'group', 'status', 'version', 'lastSeen', 'policyVersion', 'queueDepth'];
  const serverSort = {
    index: sortFields.indexOf(query.get('sort') ?? 'hostname'),
    descending: query.get('direction') === 'desc',
    change(index, descending) {
      const next = new URLSearchParams(query);
      next.set('sort', sortFields[index]);
      next.set('direction', descending ? 'desc' : 'asc');
      next.delete('page');
      changePage(next);
    },
  };
  const directory = table('Рабочие станции', [selectPage, 'Устройство', 'Группа', 'Статус', 'Версия', 'Последний сигнал',
    'Политика', 'В очереди', 'Управление'], rows, query.size ? 'Подходящих рабочих станций нет.' :
    'Устройства ещё не зарегистрированы. Для подключения установите пакет Windows и выпустите ключ регистрации.',
    { report: 'stations', columns: [1,2,3,4,5,6,7], serverSort });
  const pageCount = Math.max(1, Math.ceil(data.total / data.size));
  const pages = h('div', { class: 'fleet-pages' },
    button('Назад', { symbol: 'back', disabled: data.page === 1, onclick: () => goTo(data.page - 1) }),
    h('span', {}, `Страница ${number(data.page)} из ${number(pageCount)}`),
    button('Далее', { symbol: 'arrow', disabled: data.page >= pageCount, onclick: () => goTo(data.page + 1) }));
  updateSelection();
  main.replaceChildren(title('Устройства', 'Найдите рабочую станцию, проверьте связь и назначьте группу политики.',
    button('Обновить клиенты', { tone: 'quiet', symbol: 'releases', onclick: () => {
      const chosen = items.filter(item => !selected.size || selected.has(item.id));
      void openUpdateDialog({ devices: chosen, refresh });
    } }),
    link('Пакеты Windows', '#releases', { tone: 'quiet', symbol: 'releases' }),
    button('Обновить', { symbol: 'refresh', onclick: refresh })), feedback,
    h('datalist', { id: 'fleet-group-names' }, groups.map(value => h('option', { value }))),
    disclosure('Структура групп', [groupsEditor, table('Иерархия', ['Группа', 'Путь'],
      hierarchy.map(item => [item.name, groupPath(item.name)]), 'Именованных групп пока нет.')]),
    disclosure('Регистрация устройства', [h('p', {}, 'Для быстрой установки скачайте «Комплект установки» в разделе «Пакеты Windows»: установщик, адрес сервера и ключ регистрации применяются автоматически. Для ручной установки передайте временный ключ администратору рабочей станции через защищённый канал.'), tokenForm]),
    panel('Рабочие станции', [h('div', { class: 'panel-body' }, filter), bulk, directory, (pageCount > 1 || data.page > 1) && pages], count));

  function updateSelection() {
    count.textContent = `Найдено ${number(data.total)}${selected.size ? ` · выбрано ${number(selected.size)} на странице` : ''}`;
    bulk.hidden = !selected.size;
    selectPage.checked = selected.size > 0 && selected.size === assignable.length;
    selectPage.indeterminate = selected.size > 0 && selected.size < assignable.length;
  }
  function goTo(page) {
    const next = new URLSearchParams(query);
    if (page === 1) next.delete('page');
    else next.set('page', page);
    changePage(next);
  }
  function changePage(next) {
    location.hash = next.size ? `devices?${next}` : 'devices';
  }
  function hardwareDetails(deviceId) {
    const body = h('div', { role: 'status' });
    const details = disclosure('Оборудование', body);
    let loading = false;
    details.addEventListener('toggle', async () => {
      if (!details.open || loading) return;
      loading = true;
      body.textContent = 'Загрузка снимка';
      try {
        const { snapshot } = await api(`/fleet/devices/${id(deviceId)}/hardware`);
        body.replaceChildren(snapshot ? listDetails([
          ['Архитектура', snapshot.architecture],
          ['Логические процессоры', number(snapshot.logicalCpuCount)],
          ['Установленная память', `${(snapshot.memoryBytes / 1024 ** 3).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} ГиБ`],
          ['Время сбора', date(snapshot.collectedAt)],
        ]) : h('p', {}, 'Актуального снимка оборудования нет.'));
      } catch (error) {
        body.replaceChildren(errorMessage(error));
      } finally {
        loading = false;
      }
    });
    return details;
  }
  function deploymentKey(item) {
    let issued = item.updateKeyIssued;
    return form([], 'Выдать ключ обновления', async (_, message) => {
      if (issued && !await confirmAction('Перевыпустить ключ станции?', `${item.hostname} потребует новый ключ для получения заданий обновления.`, 'Перевыпустить')) return;
      const result = await api('/fleet/windows-rollouts/key', { method: 'POST', body: { deviceId: item.id } });
      issued = true;
      const copied = h('small', { role: 'status' });
      message.append(h('div', { class: 'notice success' }, h('p', {}, `Ключ обновления ${item.hostname}. Сохраните его для защищённой доставки на эту станцию.`),
        h('p', { class: 'mfa-value' }, mono(result.token)), button('Скопировать ключ', { onclick: () => copy(result.token, copied) }), copied));
    }, { compact: true });
  }
}

export async function releases(main) {
  const [packages, versions, initial] = await Promise.all([
    api('/client-releases'), api('/fleet/versions'), api('/fleet/windows-rollouts'),
  ]);
  const groupNames = [...new Set(versions.map(item => item.group).filter(Boolean))].sort((a, b) => a.localeCompare(b, 'ru'));
  const groups = Object.fromEntries(groupNames.map(name => [name, name]));
  const rolloutStates = { scheduled: ['Запланировано', 'info'], active: ['Доступно группе', 'info'],
    expired: ['Срок истёк', 'neutral'], stopped: ['Остановлено', 'neutral'] };
  const history = h('div');
  const feedback = h('div', { role: 'status' });
  let deployments = initial;
  let loading = false;

  async function downloadKit(item, trigger) {
    trigger.disabled = true;
    try {
      const blob = await api('/client-releases/kit', { method: 'POST', body: { package: item.name }, binary: true });
      const url = URL.createObjectURL(blob);
      h('a', { href: url, download: `DLPsimple-Setup-kit-v${item.version}-win-x64.zip` }).click();
      setTimeout(() => URL.revokeObjectURL(url), 10_000);
      feedback.replaceChildren(h('div', { class: 'notice success', role: 'status' },
        `Комплект установки v${item.version} скачан. Ключ регистрации действует 60 минут.`));
    } catch (error) {
      feedback.replaceChildren(errorMessage(error));
    } finally {
      trigger.disabled = false;
    }
  }

  const available = h('div', { class: 'stack', 'aria-live': 'polite' });
  const catalogMessage = h('div', { role: 'status' });
  const refreshCatalog = button('Обновить список', { symbol: 'refresh', onclick: () => loadCatalog() });
  const targets = Object.fromEntries(packages.map(item => [item.name, `DLPsimple ${item.version}`]));
  const rolloutForm = form([field('Группа Windows', 'group', { choices: groups, required: true }),
    field('Подготовленный пакет', 'packageName', { choices: targets, required: true }),
    field('Начало развёртывания', 'startsAt', { type: 'datetime-local', hint: 'Время браузера. Пустое поле делает пакет доступным сразу.' })],
  'Назначить группе', async (values, message) => {
    const group = values.get('group');
    const packageName = values.get('packageName');
    const starts = values.get('startsAt');
    if (!deployments.configuredGroups.includes(group)) throw new Error('Сначала выдайте ключ обновления хотя бы одной станции через раздел «Устройства».');
    if (starts && !Number.isFinite(new Date(starts).valueOf())) throw new Error('Укажите корректные дату и время.');
    if (!await confirmAction('Назначить пакет группе?', `${targets[packageName]} · ${group}. Задание будет доступно семь дней.`, 'Назначить группе')) return;
    await api('/fleet/windows-rollouts', { method: 'POST', body: { group, packageName, startsAt: starts ? new Date(starts).toISOString() : undefined } });
    message.append(h('p', { class: 'notice success' }, 'Задание назначено. Прогресс появится по сигналам агентов группы.'));
    await reload();
  });
  const pilotForm = form([
    field('Пилотная группа', 'pilotGroup', { choices: groups, required: true }),
    field('Основная группа', 'mainGroup', { choices: groups, required: true }),
    field('Подготовленный пакет', 'packageName', { choices: targets, required: true }),
    field('Начало пилота', 'startsAt', { type: 'datetime-local', hint: 'Время браузера. Пустое поле запускает пилот сразу.' }),
  ], 'Назначить пилот', async (values, message) => {
    const pilotGroup = values.get('pilotGroup');
    const mainGroup = values.get('mainGroup');
    if (pilotGroup === mainGroup) throw new Error('Выберите две разные группы.');
    if (![pilotGroup, mainGroup].every(group => deployments.configuredGroups.includes(group)))
      throw new Error('Подготовьте ключи обновления Windows для обеих групп.');
    const choice = values.get('startsAt');
    await api('/fleet/windows-rollouts/pilot', { method: 'POST', body: { pilotGroup, mainGroup,
      packageName: values.get('packageName'), startsAt: choice ? new Date(choice).toISOString() : undefined } });
    message.append(h('p', { class: 'notice success' }, 'Пилот назначен. Основная группа ждёт подтверждения.'));
    await reload();
  });

  main.replaceChildren(title('Пакеты Windows', 'Версии агентов, подготовленные пакеты и развёртывание DLPsimple по группам.',
    link('Устройства', '#devices', { tone: 'quiet', symbol: 'devices' }), button('Обновить задания', { symbol: 'refresh', onclick: reload })), feedback,
    panel('Развёртывание DLPsimple', h('div', { class: 'panel-body stack' },
      h('p', { class: 'text-block' }, 'Компьютеры забирают задания через задачу Windows, установленную ИТ. Итоговая версия в таблице подтверждается сигналом агента.'),
      !groupNames.length ? h('p', { class: 'notice' }, 'Назначьте действующим устройствам именованную группу.') : [
        disclosure('Подключить задачу Windows', h('p', { class: 'text-block' }, 'Откройте сведения о станции в разделе «Устройства», выдайте индивидуальный ключ обновления и передайте его через корпоративное средство управления.')),
        packages.length ? disclosure('Назначить пакет группе', rolloutForm) : h('p', { class: 'notice' }, 'Импортируйте готовый пакет DLPsimple в доверенный каталог сервера.'),
        packages.length && groupNames.length > 1 && disclosure('Пилотное развёртывание', pilotForm)],
      history)),
    panel('Версии в группах', table('Распределение версий агентов', ['Группа', 'Версия', 'Устройств', 'На связи', 'Без первого сигнала'],
      versions.map(item => [item.group || 'Без группы', mono(item.version), number(item.total), number(item.online), number(item.pending)]),
      'Пока нет действующих устройств Windows.')),
    panel('Получить из GitHub', h('div', { class: 'panel-body stack' }, available, catalogMessage), refreshCatalog),
    panel('Подготовленные пакеты', [h('div', { class: 'panel-body' }, h('p', { class: 'text-block' },
      '«Комплект установки» содержит установщик, настройку подключения к этому серверу и одноразовый ключ регистрации. Распакуйте архив на рабочей станции и запустите установщик — агент зарегистрируется автоматически.')),
    table('Пакеты Windows', ['Пакет', 'Версия', 'Совместимый сервер', 'Подготовлен', 'Размер', 'SHA-256', 'Скачать'],
      packages.map(item => [h('div', { class: 'cell-stack' }, h('strong', {}, val(item.name)), item.notes && disclosure('Примечания', metadata(item.notes))),
        mono(item.version), mono(item.compatibleServer), date(item.releasedAt), `${(item.size / 1048576).toLocaleString('ru-RU', { maximumFractionDigits: 2 })} МБ`,
        mono(item.sha256), safeDownload(item.downloadUrl) ? h('div', { class: 'cell-stack' },
          link('Скачать', safeDownload(item.downloadUrl), { symbol: 'releases', download: true }),
          button('Комплект установки', { symbol: 'releases', onclick: event => downloadKit(item, event.currentTarget) })) : 'Файл недоступен']),
      'На сервере нет опубликованных установочных пакетов Windows.')]));
  draw();
  loadCatalog();
  if (main.isConnected) setTimeout(tick, 10_000);

  function draw() {
    history.replaceChildren(table('Задания развёртывания', ['Группа', 'Версия', 'Состояние', 'Начало', 'Доступно до', 'Выданы ключи', 'Подтверждённая версия', 'Управление'],
      deployments.items.map(item => [h('div', { class: 'cell-stack' }, item.group,
        item.mainGroup && h('small', {}, `Пилот перед «${item.mainGroup}»`)), mono(item.version),
        pill(...(rolloutStates[item.status] || [item.status, 'neutral'])),
        date(item.startsAt), date(item.expiresAt), `${number(item.eligible)} из ${number(item.total)}`, `${number(item.reported)} из ${number(item.total)}`,
        h('div', { class: 'cell-stack' }, item.mainGroup && (item.mainRolloutId ? h('small', {}, 'Основная группа назначена') :
          item.pilotReady ? approveMain(item) : h('small', {}, 'Основная группа ждёт подтверждения')),
        ['scheduled', 'active'].includes(item.status) && button('Остановить', { tone: 'danger-text', onclick: async () => {
          if (!await confirmAction('Остановить развёртывание?', 'Windows-задача перестанет получать этот пакет. Выполненная установка останется в силе.', 'Остановить')) return;
          try { await api(`/fleet/windows-rollouts/${id(item.id)}`, { method: 'DELETE' }); await reload(); }
          catch (error) { feedback.replaceChildren(errorMessage(error)); }
        } }))]), 'Задания ещё не назначены.'));
  }
  function approveMain(item) {
    return disclosure('Подтвердить основную группу', form([
      field('Начало основной фазы', 'startsAt', { type: 'datetime-local', hint: 'Пустое поле запускает установку сразу.' }),
    ], 'Подтвердить', async values => {
      if (!await confirmAction('Подтвердить основную группу?', `Версия ${item.version} будет назначена группе «${item.mainGroup}».`,
        'Подтвердить')) return;
      const choice = values.get('startsAt');
      await api(`/fleet/windows-rollouts/${id(item.id)}/approve-main`, { method: 'POST',
        body: { startsAt: choice ? new Date(choice).toISOString() : undefined } });
      await reload();
    }, { compact: true }));
  }
  async function loadCatalog() {
    refreshCatalog.disabled = true;
    catalogMessage.replaceChildren();
    available.replaceChildren(h('p', { class: 'subtle' }, 'Загружаем выпуски с GitHub…'));
    try {
      const catalog = await api('/server-releases');
      if (!main.isConnected) return;
      const rows = list(catalog.releases).slice(0, 10).map(item => {
        const current = item.version === catalog.installed;
        const action = item.hasWindowsPackage
          ? h('div', { class: 'cell-stack' },
              current ? h('small', {}, 'Текущая версия') : null,
              button('Сформировать пакет', { onclick: event => importPackage(item, event.currentTarget) }))
          : current ? h('small', {}, 'Текущая версия') : '—';
        return [mono(item.version), item.prerelease ? pill('предрелиз', 'warn') : 'Основной',
          date(item.publishedAt), action];
      });
      available.replaceChildren(listDetails([['Установлено', mono(catalog.installed)], ['Проверено', date(catalog.checkedAt)]]),
        table('Выпуски на GitHub', ['Версия', 'Канал', 'Выпущен', 'Действие'], rows, 'Выпуски на GitHub не найдены.'));
    } catch (error) {
      if (main.isConnected) available.replaceChildren(errorMessage(error));
    } finally {
      refreshCatalog.disabled = false;
    }
  }
  async function importPackage(item, control) {
    control.disabled = true;
    catalogMessage.replaceChildren();
    try {
      await api('/operations', { method: 'POST', body: { operation: 'import_client_package', releaseId: item.tag } });
      if (!main.isConnected) return;
      catalogMessage.replaceChildren(h('p', { class: 'notice success' }, 'Пакет формируется заданием обслуживания — раздел „Обслуживание“'));
    } catch (error) {
      if (main.isConnected) catalogMessage.replaceChildren(errorMessage(error));
    } finally {
      control.disabled = false;
    }
  }
  async function reload() {
    if (loading) return;
    loading = true;
    try {
      const latest = await api('/fleet/windows-rollouts');
      if (!main.isConnected) return;
      const changed = JSON.stringify(latest.items) !== JSON.stringify(deployments.items);
      deployments = latest;
      if (changed) draw();
      feedback.replaceChildren();
    } catch (error) { if (main.isConnected) feedback.replaceChildren(errorMessage(error)); }
    finally { loading = false; }
  }
  async function tick() {
    if (!main.isConnected) return;
    if (!document.hidden && deployments.items.some(item => ['scheduled', 'active'].includes(item.status))) await reload();
    if (main.isConnected) setTimeout(tick, 10_000);
  }
}

export async function software(main, { refresh }) {
  const query = new URLSearchParams(location.hash.split('?')[1] || '');
  const data = await api(`/fleet/software?${query}`);
  const sortFields = ['name', 'publisher', 'version', 'devices', 'lastReportedAt'];
  const serverSort = {
    index: sortFields.indexOf(query.get('sort') || 'name'),
    descending: query.get('direction') === 'desc',
    change(index, descending) {
      query.set('sort', sortFields[index]);
      query.set('direction', descending ? 'desc' : 'asc');
      goTo(1);
    },
  };
  const groups = Object.fromEntries(data.groups.filter(Boolean).map(name => [`group:${name}`, name]));
  const filter = form([h('div', { class: 'field-row' }, field('Название приложения', 'q', { type: 'search', maxlength: 180, value: query.get('q') }),
    field('Группа', 'group', { choices: { '': 'Все группы', 'group:': 'Без группы', ...groups },
      value: query.has('group') ? `group:${query.get('group')}` : '' }))], 'Найти приложения', async values => {
    const next = new URLSearchParams(query);
    for (const key of ['page', 'group', 'q']) next.delete(key);
    if (values.get('q').trim()) next.set('q', values.get('q').trim());
    if (values.get('group')) next.set('group', values.get('group').slice('group:'.length));
    change(next);
  }, { compact: true });
  filter.querySelector('.form-actions').append(link('Сбросить', '#software', { tone: 'quiet' }));
  const pageCount = Math.max(1, Math.ceil(data.total / data.size));
  const pages = h('div', { class: 'fleet-pages' },
    button('Назад', { symbol: 'back', disabled: data.page === 1, onclick: () => goTo(data.page - 1) }),
    h('span', {}, `Страница ${number(data.page)} из ${number(pageCount)}`),
    button('Далее', { symbol: 'arrow', disabled: data.page >= pageCount, onclick: () => goTo(data.page + 1) }));
  main.replaceChildren(title('Приложения Windows', 'Названия, издатели и версии из последних разрешённых снимков Windows.',
    link('Управлять политиками', '#policies', { tone: 'quiet', symbol: 'policies' }), button('Обновить', { symbol: 'refresh', onclick: refresh })),
    panel('Инвентарь приложений', [h('div', { class: 'panel-body stack' }, filter,
      h('p', { class: 'subtle' }, 'Один компьютер может иметь несколько зарегистрированных профилей. Для новых данных включите «Установленные приложения Windows» в политике группы.')),
      table('Установленные приложения', ['Приложение', 'Издатель', 'Версия', 'Профилей Windows', 'Последний снимок'], data.items.map(item => [
        h('strong', {}, item.name), val(item.publisher), mono(item.version), number(item.devices), date(item.lastReportedAt),
      ]), 'Подходящих снимков инвентаризации нет.', { report: 'inventory', columns: [0,1,2,3,4], serverSort, stacked: true }),
      (pageCount > 1 || data.page > 1) && pages], h('span', { class: 'count' }, `Найдено ${number(data.total)}`)));

  function goTo(page) {
    if (page === 1) query.delete('page');
    else query.set('page', page);
    change(query);
  }
  function change(params) {
    location.hash = params.size ? `software?${params}` : 'software';
  }
}

export async function remoteInstalls(main, { session, refresh }) {
  const [packages, initial] = await Promise.all([api('/client-releases'), api('/operations')]);
  const states = { scheduled: ['Запланировано', 'info'], queued: ['В очереди', 'neutral'], running: ['Выполняется', 'info'],
    succeeded: ['Готово', 'good'], completed: ['Готово', 'good'], failed: ['Ошибка', 'bad'], cancelled: ['Отменено', 'warn'],
    cancellationRequested: ['Запрошена отмена', 'warn'] };
  const stages = { validation: 'Проверка задания', importing: 'Загрузка и проверка пакета',
    installing: 'Распространение пакета', completed: 'Завершено', cancelled: 'Отменено' };
  const history = h('div');
  let snapshot = initial;
  let loading = false;
  const packageChoices = packages.length
    ? Object.fromEntries(packages.map(item => [item.name, `${item.version} · ${item.name}`]))
    : { '': 'Нет подготовленных пакетов' };
  const installForm = form([
    field('Пакет', 'releaseId', { choices: packageChoices, required: true }),
    field('Компьютеры', 'targets', { type: 'textarea', rows: 4, required: true,
      hint: 'По одному имени в строке, до 50 имён или адресов.' }),
    field('Учётная запись', 'username', { required: true, maxlength: 120, placeholder: 'DOMAIN\\admin', autocomplete: 'off' }),
    field('Пароль', 'password', { type: 'password', required: true, maxlength: 256, autocomplete: 'off' }),
    field('Группа устройств', 'group', { maxlength: 80, hint: 'Необязательно. Пустое поле оставляет устройство без группы.' }),
    field('Срок кодов регистрации, минут', 'tokenMinutes', { type: 'number', required: true, min: 15, max: 120, value: 90 }),
  ], 'Установить на компьютеры', async (values, message) => {
    const targets = values.get('targets').split(/\r?\n/).map(name => name.trim()).filter(Boolean);
    await api('/operations', { method: 'POST', body: {
      operation: 'install_windows',
      releaseId: values.get('releaseId'),
      targets,
      username: values.get('username').trim(),
      password: values.get('password'),
      group: values.get('group').trim(),
      tokenMinutes: Number(values.get('tokenMinutes')),
    } });
    installForm.elements.namedItem('password').value = '';
    message.replaceChildren(h('p', { class: 'notice success' }, 'Задание поставлено в очередь.'));
    await reload();
  });
  const refreshHistory = button('Обновить', { symbol: 'refresh', onclick: () => reload() });
  main.replaceChildren(
    title('Удалённая установка', 'Установка агента DLPsimple на компьютеры домена через задание обслуживания.',
      link('Пакеты Windows', '#releases', { tone: 'quiet', symbol: 'releases' })),
    panel('Параметры установки', h('div', { class: 'panel-body stack' },
      !packages.length && h('p', { class: 'notice' }, 'На сервере нет подготовленных пакетов. Сформируйте пакет в разделе «Пакеты Windows».'),
      installForm)),
    panel('Задания установки', history, refreshHistory),
    h('p', { class: 'subtle' }, 'Агент запускается после следующего входа пользователя Windows на компьютере.'));
  draw();

  function draw() {
    const jobs = list(snapshot.items).filter(item => item.operation === 'install_windows')
      .sort((a, b) => new Date(b.createdAt) - new Date(a.createdAt)).slice(0, 10);
    const rows = jobs.map(item => {
      const log = list(item.log);
      return [mono(item.releaseId),
        h('div', { class: 'cell-stack' }, pill(...(states[item.status] || [val(item.status), 'neutral'])),
          item.stage && h('small', {}, stages[item.stage] || val(item.stage))),
        h('div', { class: 'cell-stack' }, h('span', {}, date(item.createdAt)),
          item.startedAt && h('small', {}, `Начало: ${date(item.startedAt)}`),
          item.finishedAt && h('small', {}, `Окончание: ${date(item.finishedAt)}`)),
        log.length ? h('ul', { class: 'operation-log' }, log.map(entry => h('li', {}, entry.message))) : '—',
        item.error ? h('p', { class: 'notice error' }, item.error) : '—'];
    });
    history.replaceChildren(table('Задания удалённой установки',
      ['Пакет', 'Статус и этап', 'Время', 'Журнал', 'Ошибка'], rows, 'Задания удалённой установки ещё не создавались.'));
  }
  async function reload() {
    if (loading) return;
    loading = true;
    try {
      const next = await api('/operations');
      if (!main.isConnected) return;
      snapshot = next;
      draw();
    } catch (error) {
      if (main.isConnected) history.replaceChildren(errorMessage(error));
    } finally { loading = false; }
  }
}
