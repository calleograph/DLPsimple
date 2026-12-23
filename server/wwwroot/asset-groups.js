import { api, button, confirmAction, date, errorMessage, field, fill, form, h, id, link, list, mono,
  panel, pill, table, title, val } from './ui.js';

const deviceStates = { online: ['На связи', 'good'], offline: ['Вне сети', 'warn'],
  pending: ['Ожидает первого сигнала', 'neutral'], revoked: ['Отозвано', 'bad'] };
const number = (value) => Number(value || 0).toLocaleString('ru-RU');
const hostPattern = /^[A-Za-z0-9][A-Za-z0-9.-]{0,126}$/;

const autoUpdateStates = {
  current: ['Актуально', 'good'],
  downloaded: ['Пакет скачан', 'info'],
  applying: ['Установка', 'info'],
  'rolled-back': ['Откат выполнен', 'warn'],
  failed: ['Ошибка обновления', 'bad'],
  'not-reported': ['Нет данных', 'neutral'],
};

export function autoUpdateBadge(value) {
  const [label, tone] = autoUpdateStates[String(value || '')] || autoUpdateStates['not-reported'];
  return pill(label, tone);
}

function buildPaths(items) {
  const parents = new Map(list(items).map(item => [item.name, item.parent || null]));
  return name => {
    const path = [];
    const seen = new Set();
    let current = name;
    while (current && !seen.has(current)) {
      seen.add(current);
      path.unshift(current);
      current = parents.get(current);
    }
    return path.join(' › ');
  };
}

function isWindowsAsset(item) {
  if (item?.sourceKind) return item.sourceKind === 'windows';
  return /windows/i.test(String(item?.os || ''));
}

async function patchGroup(ids, group) {
  let updated = 0;
  for (let index = 0; index < ids.length; index += 500) {
    const result = await api('/fleet/devices/group', { method: 'PATCH', body: { ids: ids.slice(index, index + 500), group } });
    updated += Number(result?.updated) || 0;
  }
  return updated;
}

function normalizeGroups(groups) {
  return list(groups).map(item => typeof item === 'string' ? { name: item, parent: null }
    : { name: item?.name, parent: item?.parent || null }).filter(item => item.name);
}

export async function openAssetPicker(options = {}) {
  const {
    title = 'Выбор активов',
    targetGroup = '',
    targetGroupChoices = null,
    groups = [],
    initialSelectedIds = [],
    confirmLabel = targetGroupChoices ? 'Переместить в группу' : targetGroup ? 'Добавить в группу' : 'Выбрать активы',
    onConfirm = async () => {},
  } = options;
  const groupItems = normalizeGroups(groups);
  const groupPath = buildPaths(groupItems);
  const selected = new Map();
  for (const value of list(initialSelectedIds)) {
    if (value === null || value === undefined || value === '') continue;
    selected.set(String(value), { id: String(value) });
  }
  let page = 1;
  let total = 0;
  let pageCount = 1;
  let currentItems = [];
  let loading = false;
  let fetchingAll = false;
  let busy = false;
  let generation = 0;
  let pageCheckbox = null;
  let targetGroupSelect = null;

  const titleId = `ag-picker-title-${Math.random().toString(36).slice(2)}`;
  const dialog = h('dialog', { class: 'dialog ws-modal ag-picker-dialog', 'aria-labelledby': titleId });
  const qField = field('Поиск по имени или маске', 'pickerQ', { type: 'search', maxlength: 128, placeholder: 'WS-* или часть имени' });
  const groupChoices = { all: 'Все группы', none: 'Без группы',
    ...Object.fromEntries(groupItems.map(item => [`group:${item.name}`, groupPath(item.name)])) };
  const groupField = field('Группа', 'pickerGroup', { choices: groupChoices, value: 'all' });
  const statusField = field('Состояние', 'pickerStatus', { choices: {
    active: 'Активные (не отозванные)', online: 'На связи', offline: 'Вне сети', pending: 'Ожидает первого сигнала' }, value: 'active' });
  const filterForm = form([h('div', { class: 'filter-grid' }, qField, groupField, statusField)], 'Найти',
    async () => { page = 1; await load(1); }, { compact: true });
  const qInput = filterForm.querySelector('input[name="pickerQ"]');
  const groupSelect = filterForm.querySelector('select[name="pickerGroup"]');
  const statusSelect = filterForm.querySelector('select[name="pickerStatus"]');
  groupSelect.addEventListener('change', () => { page = 1; void load(1); });
  statusSelect.addEventListener('change', () => { page = 1; void load(1); });

  const resultStatus = h('div', { class: 'ag-picker-status', role: 'status' });
  const selectionCount = h('span', { class: 'count', role: 'status' }, 'Выбрано: 0');
  const selectAllFoundBtn = h('button', { type: 'button', class: 'button quiet', onclick: () => void selectAllFound() }, 'Выбрать все найденные');
  const selectPageBtn = button('Выбрать страницу', { tone: 'quiet', onclick: () => {
    if (busy) return;
    for (const item of currentItems) if (item?.id && !item.revoked) selected.set(String(item.id), item);
    syncSelection();
  } });
  const clearBtn = button('Снять выбор', { tone: 'quiet', onclick: () => {
    if (busy) return;
    selected.clear();
    syncSelection();
  } });
  const listHost = h('div', { class: 'ag-picker-list' });
  const pagesHost = h('div');
  const targetHost = h('div');
  if (targetGroupChoices) {
    const targetField = field('Целевая группа', 'pickerTargetGroup', { choices: targetGroupChoices, value: targetGroup });
    targetHost.append(h('div', { class: 'ag-picker-target' }, targetField,
      h('p', { class: 'subtle' }, 'Выбранные активы будут переведены в указанную группу. Если актив был в другой группе, его группа изменится.')));
    targetGroupSelect = targetHost.querySelector('select');
  } else if (targetGroup) {
    targetHost.append(h('p', { class: 'subtle' }, `Выбранные активы будут переведены в группу «${targetGroup}» (если актив был в другой группе, его группа изменится).`));
  } else {
    targetHost.append(h('p', { class: 'subtle' }, 'Отметьте нужные активы в списке.'));
  }
  const confirmBtn = button(confirmLabel, { tone: 'primary', onclick: () => void confirm() });

  const closeBtn = button('Закрыть', { tone: 'quiet', onclick: () => dialog.close() });
  const cancelBtn = button('Отмена', { tone: 'quiet', onclick: () => dialog.close() });
  dialog.append(h('div', { class: 'ws-dialog-shell' },
    h('header', { class: 'ws-dialog-head' },
      h('div', {}, h('h2', { id: titleId }, title)),
      closeBtn),
    h('div', { class: 'ws-dialog-body' },
      h('p', { class: 'ws-dialog-lead' }, 'Маска: * — любая часть имени, ? — один символ (например WS-BUH-*). Можно выбрать все найденные сразу.'),
      filterForm,
      resultStatus,
      h('div', { class: 'ag-picker-bar' },
        selectionCount,
        h('div', { class: 'actions' }, selectAllFoundBtn, selectPageBtn, clearBtn)),
      listHost,
      pagesHost,
      h('div', { class: 'ag-picker-footer' }, targetHost,
        h('div', { class: 'actions' },
          cancelBtn,
          confirmBtn)))));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  dialog.addEventListener('cancel', event => { if (busy) event.preventDefault(); });
  document.body.append(dialog);
  dialog.showModal();
  qInput.focus();

  function buildParams(pageNumber) {
    const params = new URLSearchParams();
    params.set('page', String(pageNumber));
    params.set('size', '100');
    params.set('status', statusSelect.value || 'active');
    params.set('sort', 'hostname');
    params.set('direction', 'asc');
    const q = qInput.value.trim();
    if (q) params.set('q', q);
    const g = groupSelect.value;
    if (g === 'none') params.set('group', '');
    else if (g.startsWith('group:')) params.set('group', g.slice('group:'.length));
    return params;
  }

  async function load(pageNumber = 1) {
    if (fetchingAll) return;
    const gen = ++generation;
    page = pageNumber;
    loading = true;
    updateBar();
    listHost.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Загрузка списка…'));
    pagesHost.replaceChildren();
    resultStatus.replaceChildren();
    try {
      const data = await api(`/fleet/devices?${buildParams(page)}`);
      if (gen !== generation || !dialog.isConnected) return;
      currentItems = list(data.items);
      total = Number(data.total) || 0;
      pageCount = Math.max(1, Math.ceil(total / (Number(data.size) || 100)));
      if (page > pageCount && total > 0) { void load(pageCount); return; }
      renderList();
    } catch (error) {
      if (gen !== generation || !dialog.isConnected) return;
      currentItems = [];
      listHost.replaceChildren(h('div', { class: 'stack' }, errorMessage(error),
        button('Повторить попытку', { symbol: 'refresh', onclick: () => void load(page) })));
      resultStatus.replaceChildren();
    } finally {
      if (gen === generation) { loading = false; updateBar(); }
    }
  }

  function renderList() {
    if (!currentItems.length) {
      listHost.replaceChildren(h('p', { class: 'empty' }, 'Активы не найдены. Измените маску или фильтр.'));
      pagesHost.replaceChildren();
      pageCheckbox = null;
      syncSelection();
      return;
    }
    const selectable = currentItems.filter(item => item && !item.revoked && item.id);
    pageCheckbox = h('input', { type: 'checkbox', 'aria-label': 'Выбрать все активы на странице', onchange: () => {
      if (busy) return;
      for (const item of selectable) {
        const key = String(item.id);
        if (pageCheckbox.checked) selected.set(key, item);
        else selected.delete(key);
      }
      syncSelection();
    } });
    const rows = currentItems.map(item => {
      const key = String(item.id || '');
      if (item?.id && selected.has(key)) selected.set(key, item);
      const checkbox = h('input', { type: 'checkbox', 'data-picker-id': key,
        'aria-label': `Выбрать ${item.hostname || item.id}`, disabled: Boolean(item.revoked),
        onchange: event => {
          if (event.currentTarget.checked) selected.set(key, item);
          else selected.delete(key);
          updateBar();
          syncPageCheckbox();
        } });
      checkbox.checked = selected.has(key);
      return [checkbox,
        h('div', { class: 'cell-stack' }, h('strong', {}, val(item.hostname || item.id)),
          h('small', {}, [item.os, list(item.ipAddresses).join(', ')].filter(Boolean).join(' · ') || '—')),
        item.group ? groupPath(item.group) : 'Без группы',
        pill(...(deviceStates[item.status] || [val(item.status), 'neutral'])),
        item.version ? mono(item.version) : '—'];
    });
    listHost.replaceChildren(table('Активы', [pageCheckbox, 'Актив', 'Группа', 'Статус', 'Версия агента'],
      rows, 'Активы не найдены.', { sortable: false }));
    if (pageCount > 1) {
      pagesHost.replaceChildren(h('div', { class: 'fleet-pages' },
        button('Назад', { symbol: 'back', disabled: page <= 1, onclick: () => void load(page - 1) }),
        h('span', {}, `Страница ${number(page)} из ${number(pageCount)}`),
        button('Далее', { symbol: 'arrow', disabled: page >= pageCount, onclick: () => void load(page + 1) })));
    } else pagesHost.replaceChildren();
    syncSelection();
  }

  function syncPageCheckbox() {
    if (!pageCheckbox) return;
    const selectable = currentItems.filter(item => item && !item.revoked && item.id);
    const chosen = selectable.filter(item => selected.has(String(item.id))).length;
    pageCheckbox.checked = chosen > 0 && chosen === selectable.length;
    pageCheckbox.indeterminate = chosen > 0 && chosen < selectable.length;
    pageCheckbox.disabled = busy || !selectable.length;
  }

  function syncSelection() {
    const byId = new Map(currentItems.map(item => [String(item.id), item]));
    for (const input of listHost.querySelectorAll('input[data-picker-id]')) {
      const key = input.dataset.pickerId;
      input.checked = selected.has(key);
      input.disabled = busy || Boolean(byId.get(key)?.revoked);
    }
    syncPageCheckbox();
    updateBar();
  }

  function updateBar() {
    selectionCount.textContent = `Выбрано: ${number(selected.size)}`;
    selectAllFoundBtn.textContent = fetchingAll ? 'Загрузка списка…' : `Выбрать все найденные (${number(total)})`;
    selectAllFoundBtn.disabled = loading || fetchingAll || busy || total === 0;
    selectPageBtn.disabled = loading || fetchingAll || busy || !currentItems.length;
    clearBtn.disabled = loading || fetchingAll || busy || selected.size === 0;
    confirmBtn.disabled = busy || fetchingAll || selected.size === 0;
    closeBtn.disabled = busy || fetchingAll;
    cancelBtn.disabled = busy || fetchingAll;
    confirmBtn.replaceChildren(`${confirmLabel} (${number(selected.size)})`);
  }

  async function selectAllFound() {
    if (loading || fetchingAll || busy || total === 0) return;
    fetchingAll = true;
    updateBar();
    resultStatus.replaceChildren(h('p', { class: 'subtle', role: 'status' }, 'Загрузка списка…'));
    const controls = [...filterForm.querySelectorAll('input, select, button')];
    const previousDisabled = controls.map(control => control.disabled);
    for (const control of controls) control.disabled = true;
    const base = buildParams(1);
    base.delete('page');
    const limit = 2000;
    let collected = 0;
    let fetchedTotal = total;
    let fetched = 0;
    try {
      for (let index = 1; index <= 20 && collected < limit; index++) {
        const params = new URLSearchParams(base);
        params.set('page', String(index));
        const data = await api(`/fleet/devices?${params}`);
        if (!dialog.isConnected) return;
        fetchedTotal = Number(data.total) || fetchedTotal;
        const items = list(data.items);
        if (!items.length) break;
        for (const item of items) {
          if (collected >= limit) break;
          if (!item?.id) continue;
          selected.set(String(item.id), item);
          collected += 1;
        }
        fetched += items.length;
        if (fetched >= fetchedTotal) break;
      }
      if (!dialog.isConnected) return;
      if (fetchedTotal > limit) {
        resultStatus.replaceChildren(h('p', { class: 'notice' },
          'Найдено более 2000 активов — сузьте маску, чтобы выбрать все сразу (выбраны первые 2000).'));
      } else {
        resultStatus.replaceChildren(h('p', { class: 'subtle', role: 'status' }, `Выбраны все найденные активы: ${number(collected)}.`));
      }
      syncSelection();
    } catch (error) {
      if (dialog.isConnected) resultStatus.replaceChildren(errorMessage(error));
    } finally {
      fetchingAll = false;
      controls.forEach((control, index) => { control.disabled = previousDisabled[index]; });
      if (dialog.isConnected) updateBar();
    }
  }

  async function confirm() {
    if (busy || selected.size === 0) return;
    const target = targetGroupChoices && targetGroupSelect ? targetGroupSelect.value : targetGroup;
    const items = [...selected.values()].map(item => item?.id ? item : { id: String(item?.id || '') });
    busy = true;
    resultStatus.replaceChildren(h('p', { class: 'subtle', role: 'status' }, 'Сохранение…'));
    updateBar();
    try {
      await onConfirm(items, target);
      busy = false;
      if (dialog.isConnected) dialog.close();
    } catch (error) {
      busy = false;
      if (dialog.isConnected) {
        resultStatus.replaceChildren(errorMessage(error));
        updateBar();
      }
    }
  }

  void load(1);
}

export async function assetGroups(main, { session, key, refresh }) {
  const canInvestigate = session?.role === 'analyst' || session?.role === 'owner';
  void refresh;
  const hashQuery = new URLSearchParams(location.hash.split('?')[1] || '');
  const [hierarchyRaw, releasesRaw, initialDevices] = await Promise.all([
    api('/fleet/groups'),
    api('/client-releases').catch(() => []),
    api('/fleet/devices?status=active&page=1&size=1'),
  ]);
  let hierarchy = list(hierarchyRaw).filter(item => item?.name);
  let latestVersion = '';
  let groupNames = new Set();
  let groupPath = name => name;
  let currentView = null;
  let includeDescendants = false;
  let page = 1;
  let generation = 0;
  let currentItems = [];
  let selectedIds = new Set();
  const filter = { q: '', status: 'active' };
  const pageSize = 50;

  function rebuildGroups() {
    const names = new Set([...hierarchy.map(item => item.name), ...groupNames]);
    groupNames = new Set([...names].filter(Boolean).sort((a, b) => a.localeCompare(b, 'ru')));
    groupPath = buildPaths(hierarchy);
  }
  rebuildGroups();
  for (const name of list(initialDevices?.groups)) if (name) groupNames.add(name);
  rebuildGroups();

  function updateLatest(packages) {
    const sorted = [...list(packages)].sort((a, b) => {
      const byDate = new Date(b.releasedAt || 0) - new Date(a.releasedAt || 0);
      return byDate || String(b.version || '').localeCompare(String(a.version || ''), 'ru', { numeric: true });
    });
    latestVersion = sorted[0]?.version || '';
  }
  updateLatest(releasesRaw);

  const pageFeedback = h('div', { role: 'status' });
  const leftNav = h('div', { class: 'ag-group-list', role: 'group', 'aria-label': 'Группы активов' });
  const createHost = h('div');
  let refreshButton = null;

  function groupChoices() {
    return Object.fromEntries([...groupNames].map(name => [name, groupPath(name)]));
  }
  function pickerGroups() {
    const parents = new Map(hierarchy.map(item => [item.name, item.parent || null]));
    return [...groupNames].map(name => ({ name, parent: parents.get(name) || null }));
  }
  function isConcreteView() {
    return Boolean(currentView) && currentView !== '__all__' && currentView !== '__none__';
  }
  function viewName() {
    if (currentView === '__all__') return 'Все активы';
    if (currentView === '__none__') return 'Без группы';
    return currentView || '';
  }

  function renderLeft() {
    const activeEl = document.activeElement;
    const focusedGroupView = leftNav.contains(activeEl) ? activeEl?.dataset?.agView || '' : '';
    const focusInCreate = createHost.contains(activeEl);
    const focusedFieldName = focusInCreate ? (activeEl?.getAttribute('name') || '') : '';
    const oldDetails = createHost.querySelector('details');
    const createWasOpen = Boolean(oldDetails?.open);
    const savedGroupName = createHost.querySelector('[name="newGroupName"]')?.value ?? '';
    const savedGroupParent = createHost.querySelector('[name="newGroupParent"]')?.value ?? '__root__';
    const entries = [
      h('button', { type: 'button', class: 'ag-group-item', 'data-ag-view': '__all__', 'aria-pressed': String(currentView === '__all__'),
        onclick: () => selectView('__all__') }, h('strong', {}, 'Все активы')),
      h('button', { type: 'button', class: 'ag-group-item', 'data-ag-view': '__none__', 'aria-pressed': String(currentView === '__none__'),
        onclick: () => selectView('__none__') }, h('strong', {}, 'Без группы')),
      ...[...groupNames].map(name => {
        const nested = groupPath(name) !== name;
        return h('button', { type: 'button', class: 'ag-group-item', 'data-ag-view': name, 'aria-pressed': String(currentView === name),
          onclick: () => selectView(name) },
          h('strong', {}, name),
          nested && h('small', {}, groupPath(name)));
      }),
    ];
    leftNav.replaceChildren(...entries);
    const createForm = form([
      field('Имя новой группы', 'newGroupName', { required: true, maxlength: 80 }),
      field('Родительская группа', 'newGroupParent', { choices: { '__root__': 'Без родителя (верхний уровень)', ...groupChoices() } }),
    ], 'Создать группу', async (values, message) => {
      const name = values.get('newGroupName').trim();
      if (!name) throw new Error('Укажите имя новой группы.');
      const parent = values.get('newGroupParent');
      await api('/fleet/groups', { method: 'PUT', body: { name, parent: parent === '__root__' ? '' : parent } });
      const nextHierarchy = await api('/fleet/groups');
      hierarchy = list(nextHierarchy).filter(item => item?.name);
      groupNames.add(name);
      rebuildGroups();
      pageFeedback.replaceChildren(h('p', { class: 'notice success', role: 'status' }, `Группа «${name}» создана.`));
      fill(message);
      const createdNameInput = createHost.querySelector('[name="newGroupName"]');
      if (createdNameInput) createdNameInput.value = '';
      selectView(name);
    }, { compact: true });
    createHost.replaceChildren(h('details', { class: 'disclosure' },
      h('summary', {}, 'Новая группа активов'), h('div', { class: 'disclosure-body' }, createForm)));
    const details = createHost.querySelector('details');
    if (details) details.open = createWasOpen;
    const nameInput = createHost.querySelector('[name="newGroupName"]');
    const parentSelect = createHost.querySelector('[name="newGroupParent"]');
    if (nameInput) nameInput.value = savedGroupName;
    if (parentSelect && [...parentSelect.options].some(option => option.value === savedGroupParent))
      parentSelect.value = savedGroupParent;
    if (focusedGroupView)
      leftNav.querySelector(`[data-ag-view="${CSS.escape(focusedGroupView)}"]`)?.focus();
    else if (focusInCreate) {
      const fieldNode = focusedFieldName ? createHost.querySelector(`[name="${CSS.escape(focusedFieldName)}"]`) : null;
      (fieldNode || details?.querySelector('summary'))?.focus();
    }
  }

  const kpiRow = h('div', { class: 'ag-kpis' });
  const includeHost = h('div');
  const viewActionHost = h('div', { class: 'actions' });
  const countHost = h('p', { class: 'subtle', role: 'status' });
  const selectionBar = h('div', { class: 'ag-selection' });
  const viewFeedback = h('div', { class: 'stack', role: 'status' });
  const tableHost = h('div', { class: 'ag-table-host' });
  const viewTitle = h('span', {}, 'Все активы');
  const viewPanel = panel(viewTitle, h('div', { class: 'panel-body stack ag-view-body' },
    kpiRow, h('div', { class: 'ag-toolbar' }, includeHost, viewActionHost),
    countHost, selectionBar, viewFeedback, tableHost));

  const leftPanel = panel('Группы активов', h('div', { class: 'panel-body stack' }, leftNav, createHost));
  const qField = field('Имя или маска', 'agQ', { type: 'search', maxlength: 128, value: filter.q,
    placeholder: 'Имя или маска: WS-*', hint: 'Подстрока или маска с * и ?' });
  const statusField = field('Состояние', 'agStatus', { choices: {
    active: 'Активные (не отозванные)', online: 'На связи', offline: 'Вне сети',
    pending: 'Ожидает первого сигнала', revoked: 'Отозвано' }, value: filter.status });
  const filterForm = form([h('div', { class: 'filter-grid' }, qField, statusField)], 'Найти', async (values) => {
    filter.q = values.get('agQ').trim();
    filter.status = values.get('agStatus') || 'active';
    page = 1;
    selectedIds.clear();
    pageFeedback.replaceChildren();
    await loadView();
  }, { compact: true });
  const qInput = filterForm.querySelector('input[name="agQ"]');
  const statusSelect = filterForm.querySelector('select[name="agStatus"]');
  filterForm.querySelector('.form-actions')?.append(button('Сбросить', { tone: 'quiet', onclick: () => {
    filter.q = '';
    filter.status = 'active';
    qInput.value = '';
    statusSelect.value = 'active';
    page = 1;
    selectedIds.clear();
    updateSelectionBar();
    void loadView();
  } }));
  viewPanel.querySelector('.ag-view-body')?.insertBefore(filterForm, countHost);

  main.replaceChildren(
    title('Группы активов', 'Группировка рабочих станций и серверов для политик, установки и отслеживания обновлений.',
      link('Устройства', '#devices', { tone: 'quiet', symbol: 'devices' }),
      link('Установка агента', '#remote-install', { tone: 'quiet', symbol: 'releases' }),
      refreshButton = button('Обновить', { symbol: 'refresh', onclick: () => void refreshAll() })),
    pageFeedback,
    h('div', { class: 'ag-layout' }, leftPanel,
      h('div', { class: 'ag-main' }, viewPanel)));

  if (key) currentView = key === 'all' ? '__all__' : key === 'none' || key === '__none__' ? '__none__' : key;
  else if (hashQuery.has('group')) currentView = hashQuery.get('group') || '__none__';
  else currentView = groupNames.size ? [...groupNames][0] : '__all__';
  renderLeft();
  renderViewChrome();
  updateSelectionBar();
  await loadView();

  function selectView(view) {
    currentView = view;
    filter.q = '';
    filter.status = 'active';
    page = 1;
    includeDescendants = false;
    selectedIds.clear();
    qInput.value = '';
    statusSelect.value = 'active';
    viewFeedback.replaceChildren();
    pageFeedback.replaceChildren();
    renderLeft();
    renderViewChrome();
    updateSelectionBar();
    void loadView();
  }

  function renderViewChrome() {
    viewTitle.textContent = viewName();
    if (isConcreteView()) {
      const toggle = field('Вложенные группы', 'agIncludeDescendants', {
        choices: { false: 'Только эта группа', true: 'Вместе с дочерними' }, value: String(includeDescendants) });
      const select = toggle.querySelector('select');
      select.addEventListener('change', () => {
        includeDescendants = select.value === 'true';
        page = 1;
        selectedIds.clear();
        updateSelectionBar();
        void loadView();
      });
      includeHost.replaceChildren(toggle);
      viewActionHost.replaceChildren(button('Добавить активы в группу', { tone: 'primary', symbol: 'plus',
        onclick: () => openPickerForGroup(currentView) }));
    } else {
      includeHost.replaceChildren();
      viewActionHost.replaceChildren(button('Переместить выбранные в группу…', { tone: 'primary', symbol: 'arrow',
        onclick: () => openPickerForMove() }));
    }
  }

  function renderKpis(counts) {
    kpiRow.replaceChildren(
      pill(`Всего активов: ${number(counts.total)}`, 'neutral'),
      pill(`На связи: ${number(counts.online)}`, 'good'),
      pill(`Вне сети: ${number(counts.offline)}`, 'warn'),
      pill(`Ожидает сигнала: ${number(counts.pending)}`, 'neutral'),
      latestVersion ? pill(`Последний пакет Windows: ${latestVersion}`, 'info')
        : pill('Пакет Windows не подготовлен', 'neutral'));
  }

  function countParams(view, desc) {
    const params = new URLSearchParams({ page: '1', size: '1' });
    if (filter.q) params.set('q', filter.q);
    if (view === '__none__') params.set('group', '');
    else if (view !== '__all__') {
      params.set('group', view);
      if (desc) params.set('includeDescendants', 'true');
    }
    return params;
  }

  async function fetchCounts(view, desc) {
    const base = countParams(view, desc);
    const statuses = ['active', 'online', 'offline', 'pending'];
    const results = await Promise.all(statuses.map(status => {
      const params = new URLSearchParams(base);
      params.set('status', status);
      return api(`/fleet/devices?${params}`);
    }));
    return { total: Number(results[0]?.total) || 0, online: Number(results[1]?.total) || 0,
      offline: Number(results[2]?.total) || 0, pending: Number(results[3]?.total) || 0 };
  }

  function deviceParams(view, desc) {
    const params = new URLSearchParams({ status: filter.status || 'active', page: String(page),
      size: String(pageSize), sort: 'hostname', direction: 'asc' });
    if (filter.q) params.set('q', filter.q);
    if (view === '__none__') params.set('group', '');
    else if (view !== '__all__') {
      params.set('group', view);
      if (desc) params.set('includeDescendants', 'true');
    }
    return params;
  }

  async function loadView() {
    const gen = ++generation;
    const view = currentView;
    const desc = includeDescendants;
    viewFeedback.replaceChildren();
    countHost.textContent = '';
    tableHost.replaceChildren(h('p', { class: 'loading', role: 'status' }, 'Загрузка активов…'));
    try {
      const [counts, data] = await Promise.all([fetchCounts(view, desc), api(`/fleet/devices?${deviceParams(view, desc)}`)]);
      if (gen !== generation || !main.isConnected) return;
      currentItems = list(data.items);
      const total = Number(data.total) || 0;
      const pages = Math.max(1, Math.ceil(total / (Number(data.size) || pageSize)));
      if (page > pages && total > 0) { page = pages; void loadView(); return; }
      renderKpis(counts);
      countHost.textContent = `Найдено активов: ${number(total)}`;
      const selectable = new Set(currentItems.filter(item => !item.revoked).map(item => String(item.id)));
      for (const selectedId of [...selectedIds]) if (!selectable.has(selectedId)) selectedIds.delete(selectedId);
      renderTable(currentItems, total);
      updateSelectionBar();
    } catch (error) {
      if (gen !== generation || !main.isConnected) return;
      currentItems = [];
      countHost.textContent = '';
      tableHost.replaceChildren(h('div', { class: 'stack' }, errorMessage(error),
        button('Повторить попытку', { symbol: 'refresh', onclick: () => void loadView() })));
      updateSelectionBar();
    }
  }

  function renderTable(items, total) {
    if (!items.length) {
      const text = filter.q || filter.status !== 'active' ? 'Активы по выбранному фильтру не найдены.'
        : currentView === '__none__' ? 'Активов без группы нет.'
        : currentView === '__all__' ? 'Активов пока нет.' : 'В группе пока нет активов.';
      tableHost.replaceChildren(h('p', { class: 'empty' }, text));
      return;
    }
    const assignable = items.filter(item => !item.revoked);
    const selectPage = h('input', { type: 'checkbox', 'aria-label': 'Выбрать все активы на странице',
      disabled: !assignable.length, onchange: () => {
        for (const item of assignable) {
          const key = String(item.id);
          if (selectPage.checked) selectedIds.add(key);
          else selectedIds.delete(key);
        }
        for (const input of tableHost.querySelectorAll('input[data-ag-id]')) input.checked = selectedIds.has(input.dataset.agId);
        updateSelectionBar();
        syncPageCheckbox();
      } });
    const rows = items.map(item => {
      const key = String(item.id);
      const checkbox = h('input', { type: 'checkbox', 'data-ag-id': key,
        'aria-label': `Выбрать ${item.hostname || item.id}`, disabled: Boolean(item.revoked),
        onchange: event => {
          if (event.currentTarget.checked) selectedIds.add(key);
          else selectedIds.delete(key);
          updateSelectionBar();
          syncPageCheckbox();
        } });
      checkbox.checked = selectedIds.has(key);
      const versionNote = latestVersion && item.version
        ? (item.version === latestVersion ? h('small', {}, 'последняя') : h('small', {}, `новее есть: ${latestVersion}`)) : null;
      return [checkbox,
        h('div', { class: 'cell-stack' },
          h('a', { class: 'table-link', href: `#devices/${id(item.id)}` }, h('strong', {}, val(item.hostname || item.id))),
          h('small', {}, val(item.os))),
        item.group ? groupPath(item.group) : 'Без группы',
        h('div', { class: 'cell-stack' }, pill(...(deviceStates[item.status] || [val(item.status), 'neutral'])),
          item.error && h('small', { class: 'remote-target-fail break-word' }, item.error)),
        h('div', { class: 'cell-stack' }, item.version ? mono(item.version) : '—', versionNote,
          h('small', {}, `Очередь: ${number(item.queueDepth ?? 0)}`)),
        item.lastSeen ? date(item.lastSeen) : '—',
        autoUpdateBadge(item.sourceStatus?.['auto-update']),
        canInvestigate ? link('Хронология', `#events?subjectDeviceId=${encodeURIComponent(item.id)}`, { tone: 'quiet', symbol: 'history' })
          : h('span', { class: 'subtle' }, '—')];
    });
    const tableEl = table('Активы группы', [selectPage, 'Актив', 'Группа', 'Статус', 'Версия агента',
      'Последний сигнал', 'Автообновление', 'Управление'], rows, 'В группе пока нет активов.', { sortable: false });
    const pageCount = Math.max(1, Math.ceil(total / pageSize));
    const pages = pageCount > 1 || page > 1
      ? h('div', { class: 'fleet-pages' },
          button('Назад', { symbol: 'back', disabled: page <= 1, onclick: () => { page = Math.max(1, page - 1); selectedIds.clear(); void loadView(); } }),
          h('span', {}, `Страница ${number(page)} из ${number(pageCount)}`),
          button('Далее', { symbol: 'arrow', disabled: page >= pageCount, onclick: () => { page += 1; selectedIds.clear(); void loadView(); } }))
      : null;
    tableHost.replaceChildren(...[tableEl, pages].filter(Boolean));
    syncPageCheckbox();
  }

  function syncPageCheckbox() {
    const header = tableHost.querySelector('thead input[type="checkbox"]');
    if (!header) return;
    const assignable = currentItems.filter(item => !item.revoked);
    const chosen = assignable.filter(item => selectedIds.has(String(item.id))).length;
    header.checked = chosen > 0 && chosen === assignable.length;
    header.indeterminate = chosen > 0 && chosen < assignable.length;
  }

  function updateSelectionBar() {
    const count = selectedIds.size;
    selectionBar.replaceChildren(
      h('span', { class: 'count', role: 'status' }, `Выбрано активов: ${number(count)}`),
      h('div', { class: 'actions' },
        button('Установить агент на выбранных', { tone: 'quiet', symbol: 'releases', disabled: !count,
          onclick: () => sendSelected('install') }),
        button('Удалить агент на выбранных', { tone: 'danger-text', disabled: !count,
          onclick: () => sendSelected('uninstall') }),
        isConcreteView() && button('Убрать выбранные из группы', { tone: 'quiet', symbol: 'trash', disabled: !count,
          onclick: () => void removeSelectedFromGroup() })));
  }

  function sendSelected(mode) {
    const chosen = currentItems.filter(item => selectedIds.has(String(item.id)) && !item.revoked && isWindowsAsset(item));
    const hostnames = [];
    const seen = new Set();
    for (const item of chosen) {
      const host = String(item.hostname || '').trim();
      if (!host || !hostPattern.test(host) || seen.has(host.toLowerCase())) continue;
      seen.add(host.toLowerCase());
      hostnames.push(host);
    }
    if (!hostnames.length) {
      viewFeedback.replaceChildren(h('p', { class: 'notice' }, 'Среди выбранных активов нет Windows-станций с подходящим именем компьютера.'));
      return;
    }
    const targets = hostnames.slice(0, 50);
    const selectedValid = currentItems.filter(item => selectedIds.has(String(item.id)) && !item.revoked).length;
    const skipped = Math.max(0, selectedValid - hostnames.length);
    try {
      sessionStorage.setItem('dlp-remote-install-prefill', JSON.stringify({ mode, targets, total: hostnames.length, skipped }));
    } catch (error) {
      viewFeedback.replaceChildren(errorMessage(error));
      return;
    }
    location.hash = 'remote-install';
  }

  async function removeSelectedFromGroup() {
    const ids = [...selectedIds];
    if (!ids.length) return;
    if (!await confirmAction('Убрать выбранные активы из группы?',
      'Активы останутся в консоли, но перейдут в группу «Без группы» и будут использовать общую политику. Агенты на компьютерах не удаляются.',
      'Убрать из группы')) return;
    try {
      const updated = await patchGroup(ids, '');
      pageFeedback.replaceChildren(h('p', { class: 'notice success', role: 'status' }, `Убрано из группы: ${number(updated)}.`));
      selectedIds.clear();
      updateSelectionBar();
      await loadView();
    } catch (error) {
      viewFeedback.replaceChildren(errorMessage(error));
    }
  }

  async function openPickerForGroup(groupName) {
    await openAssetPicker({
      title: 'Выбор активов',
      targetGroup: groupName,
      groups: pickerGroups(),
      initialSelectedIds: [...selectedIds],
      onConfirm: async (items) => {
        const ids = items.map(item => item?.id).filter(Boolean);
        if (!ids.length) throw new Error('Не выбраны активы.');
        const updated = await patchGroup(ids, groupName);
        pageFeedback.replaceChildren(h('p', { class: 'notice success', role: 'status' },
          `В группу «${groupName}» добавлено или перемещено: ${number(updated)}.`));
        await loadView();
      },
    });
  }

  async function openPickerForMove() {
    const choices = { '': 'Без группы (снять назначение)', ...groupChoices() };
    const fallback = groupNames.size ? [...groupNames][0] : '';
    await openAssetPicker({
      title: 'Перемещение активов в группу',
      targetGroup: fallback,
      targetGroupChoices: choices,
      groups: pickerGroups(),
      confirmLabel: 'Переместить в группу',
      initialSelectedIds: [...selectedIds],
      onConfirm: async (items, chosenGroup) => {
        const ids = items.map(item => item?.id).filter(Boolean);
        if (!ids.length) throw new Error('Не выбраны активы.');
        const updated = await patchGroup(ids, chosenGroup);
        pageFeedback.replaceChildren(h('p', { class: 'notice success', role: 'status' },
          chosenGroup ? `Перемещено в группу «${chosenGroup}»: ${number(updated)}.`
            : `Убрано из групп (группа «Без группы»): ${number(updated)}.`));
        await loadView();
      },
    });
  }

  async function refreshAll() {
    if (refreshButton?.getAttribute('aria-busy') === 'true') return;
    if (refreshButton) refreshButton.setAttribute('aria-busy', 'true');
    try {
      const [nextHierarchy, releases, devices] = await Promise.all([
        api('/fleet/groups'),
        api('/client-releases').catch(() => []),
        api('/fleet/devices?status=active&page=1&size=1'),
      ]);
      if (!main.isConnected) return;
      hierarchy = list(nextHierarchy).filter(item => item?.name);
      groupNames = new Set([...hierarchy.map(item => item.name), ...list(devices?.groups)].filter(Boolean));
      rebuildGroups();
      updateLatest(releases);
      if (isConcreteView() && !groupNames.has(currentView)) {
        currentView = groupNames.size ? [...groupNames][0] : '__all__';
        includeDescendants = false;
        page = 1;
        selectedIds.clear();
      }
      renderLeft();
      renderViewChrome();
      pageFeedback.replaceChildren(h('p', { class: 'notice success', role: 'status' }, 'Данные обновлены.'));
      await loadView();
    } catch (error) {
      if (main.isConnected) pageFeedback.replaceChildren(errorMessage(error));
    } finally {
      if (refreshButton) refreshButton.removeAttribute('aria-busy');
    }
  }
}
