(() => {
    const operations = new Set(['file_created', 'file_changed', 'file_deleted', 'file_restored']);
    const normalize = value => value.replace(/\s+/gu, ' ').trim();
    const validId = value => /^[1-9][0-9]{0,15}$/.test(value) && Number.isSafeInteger(Number(value));

    async function locate(native, object, folder) {
        const query = new URLSearchParams({ object_type: 'files', object_id: object, format: 'json', limit: '50' });
        const r = await fetch('/ocs/v2.php/apps/activity/api/v2/activity/filter?' + query, {
            headers: { 'OCS-APIRequest': 'true', 'Accept': 'application/json' },
            redirect: 'error', cache: 'no-store', signal: AbortSignal.timeout(10_000)
        });
        if (!r.ok || r.status === 204)
            throw new Error('Доступная запись не найдена в журнале приложения.');
        const payload = (await r.json()).ocs;
        const activity = payload?.meta?.status === 'ok' && Array.isArray(payload.data) &&
            payload.data.find(entry => String(entry.activity_id) === native && String(entry.object_id) === object);
        const path = activity && activity.object_name;
        const rich = activity && activity.subject_rich?.[1];
        const files = Object.values(rich || {}).filter(item => item?.type === 'file');
        if (!activity || activity.app !== 'files' || activity.object_type !== 'files' ||
            !operations.has(activity.type) || !/^[a-zA-Z0-9._@-]{1,64}$/.test(activity.user) ||
            typeof path !== 'string' || !path.startsWith(folder + '/') ||
            path.slice(1).split('/').some(part => !part || part === '.' || part === '..') ||
            files.length !== 1 || String(files[0].id) !== object ||
            ![path, path.slice(1)].includes(files[0].path) || files[0].name !== path.split('/').at(-1) ||
            typeof activity.subject !== 'string' ||
            Object.keys(activity.objects || {}).some(key => key !== object))
            throw new Error('Запись должна описывать один объект в разрешённой папке.');

        const stripPath = activity.subject.replace(files[0].path, files[0].name);
        const stamp = Date.parse(activity.datetime);
        const matches = () => [...document.querySelectorAll('.activity-app li.activity-entry')]
            .filter(row => Number(row.querySelector('.activity-entry__date[data-timestamp]')?.dataset.timestamp) === stamp)
            .map(row => row.querySelector('.activity-entry__content__subject'))
            .filter(subject => {
                if (!subject || !subject.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) ||
                    ![normalize(activity.subject), normalize(stripPath)].includes(normalize(subject.textContent)) ||
                    subject.querySelector('img,svg,video,iframe,canvas,form,input,textarea,button,object,embed,[contenteditable]'))
                    return false;
                const rect = subject.getBoundingClientRect();
                if (!rect.width || !rect.height || rect.left < 0 || rect.top < 0 ||
                    rect.right > innerWidth || rect.bottom > innerHeight)
                    return false;
                const linked = subject.querySelectorAll('.rich-text-file[id]');
                return linked.length === 1 && linked[0].id === object;
            });
        const selected = matches();
        if (selected.length !== 1)
            throw new Error('Откройте видимую строку операции в журнале Nextcloud. Для снимка требуется однозначное совпадение.');
        return { target: selected[0], verify: () => {
            const current = matches();
            return current.length === 1 && current[0] === selected[0];
        } };
    }

    async function eventId(source, native) {
        const digest = new Uint8Array(await crypto.subtle.digest('SHA-256',
            new TextEncoder().encode(`nextcloud-activity:${source}:${native}`))).slice(0, 16);
        digest[6] = (digest[6] & 15) | 128;
        digest[8] = (digest[8] & 63) | 128;
        const hex = [...digest].map(value => value.toString(16).padStart(2, '0')).join('');
        return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
    }

    async function snapshot(selection, active) {
        if (!active() || !selection.verify())
            throw new Error('Строка изменилась. Подтвердите выбранную операцию заново.');
        const selected = selection.target;
        const isolation = selected.style.isolation;
        const background = selected.style.backgroundColor;
        selected.style.isolation = 'isolate';
        selected.style.backgroundColor = 'var(--color-main-background, #fff)';
        const video = document.createElement('video');
        let captured;
        let timer;
        const bounded = async callback => {
            try {
                return await Promise.race([callback, new Promise((_, reject) => {
                    timer = setTimeout(() => reject(new Error('Браузер не вернул кадр выбранной строки.')), 8000);
                })]);
            } finally {
                clearTimeout(timer);
            }
        };
        try {
            captured = await navigator.mediaDevices.getDisplayMedia({
                video: { displaySurface: 'browser' }, audio: false, preferCurrentTab: true,
                selfBrowserSurface: 'include', monitorTypeSurfaces: 'exclude', surfaceSwitching: 'exclude'
            });
            const track = captured.getVideoTracks()[0];
            if (!active() || !selection.verify() || track?.getSettings().displaySurface !== 'browser' || !track.restrictTo)
                throw new Error('Разрешите снимок только текущей вкладки Nextcloud.');
            await bounded(track.restrictTo(await RestrictionTarget.fromElement(selected)));
            // Until the native restriction resolves, no element receives the media stream.
            video.srcObject = captured;
            await bounded(video.play());
            await bounded(new Promise(resolve => video.requestVideoFrameCallback(resolve)));
            if (!active() || !selection.verify() || track.readyState !== 'live' ||
                video.videoWidth < 1 || video.videoHeight < 1 || video.videoWidth > 4096 || video.videoHeight > 512)
                throw new Error('Изменилась строка или область снимка. Повторите подтверждение.');
            const image = document.createElement('canvas');
            image.width = video.videoWidth;
            image.height = video.videoHeight;
            image.getContext('2d').drawImage(video, 0, 0);
            return image.toDataURL('image/png');
        } finally {
            video.srcObject = null;
            captured?.getTracks().forEach(track => track.stop());
            selected.style.isolation = isolation;
            selected.style.backgroundColor = background;
        }
    }

    function show(config) {
        const element = (tag, text) => {
            const item = document.createElement(tag);
            if (text) item.textContent = text;
            return item;
        };
        const open = element('button', 'Снимок записи Nextcloud для дела');
        open.type = 'button';
        open.style.cssText = 'position:fixed;inset:auto 16px 16px auto;z-index:10000;padding:8px 14px;';
        const dialog = element('dialog');
        dialog.style.cssText = 'position:fixed;inset:0;margin:auto;max-width:min(420px,calc(100vw - 32px));padding:20px;';
        dialog.setAttribute('aria-label', 'Разрешение на снимок записи Nextcloud');
        const form = element('form');
        const field = (title, type, max) => {
            const label = element('label', title);
            label.style.cssText = 'display:block;margin:8px 0;';
            const input = element('input');
            input.type = type;
            input.required = true;
            input.maxLength = max;
            input.autocomplete = 'off';
            input.style.display = 'block';
            label.append(input);
            form.append(label);
            return input;
        };
        form.append(element('p', 'После проверки снимок только этой строки будет отправлен в расследование. Содержимое файла и соседние строки в снимок не входят.'));
        const native = field('Номер операции Nextcloud', 'text', 16);
        const object = field('Номер объекта Nextcloud', 'text', 16);
        native.inputMode = object.inputMode = 'numeric';
        const lookup = element('button', 'Проверить операцию');
        const code = element('button', 'Ввести разовый код');
        code.type = 'button';
        code.hidden = true;
        const confirm = element('button', 'Разрешаю снимок этой строки');
        confirm.type = 'button';
        confirm.hidden = true;
        const close = element('button', 'Закрыть');
        close.type = 'button';
        const status = element('p');
        status.setAttribute('role', 'status');
        form.append(lookup, code, confirm, close, status);
        dialog.append(form);
        const host = element('div');
        host.setAttribute('data-dlpsimple-nextcloud-capture', '');
        const controls = host.attachShadow({ mode: 'closed' });
        for (const kind of ['input', 'change', 'keydown', 'keyup', 'click', 'submit'])
            controls.addEventListener(kind, event => event.stopPropagation());
        controls.append(open, dialog);
        document.body.append(host);

        let selected = null;
        open.onclick = () => dialog.showModal();
        close.onclick = () => dialog.close();
        const reset = () => {
            selected = null;
            code.hidden = true;
            confirm.hidden = true;
        };
        dialog.addEventListener('close', () => {
            reset();
            form.reset();
            status.textContent = '';
        });
        form.addEventListener('input', reset);
        form.addEventListener('submit', async e => {
            e.preventDefault();
            reset();
            const n = native.value, o = object.value;
            if (!validId(n) || !validId(o)) {
                status.textContent = 'Проверьте номера операции и объекта.';
                return;
            }
            lookup.disabled = true;
            try {
                const candidate = await locate(n, o, config.folder);
                const id = await eventId(config.sourceId, n);
                if (!dialog.open || native.value !== n || object.value !== o)
                    return;
                selected = { ...candidate, id, ticket: null };
                status.textContent = `Выбрана строка «${normalize(selected.target.textContent)}».`;
                code.hidden = false;
                code.focus();
            } catch (error) {
                status.textContent = error.message;
            } finally {
                lookup.disabled = false;
            }
        });
        code.onclick = event => {
            if (!event.isTrusted || !selected)
                return;
            selected.ticket = null;
            confirm.hidden = true;
            // The browser prompt keeps the code and its keyboard or paste events out of the application DOM.
            const value = window.prompt('Введите разовый код DLPsimple для выбранной строки.');
            if (!/^[0-9a-f]{64}$/i.test(value || '')) {
                status.textContent = value === null ? 'Ввод кода отменён.' : 'Проверьте 64-значный разовый код.';
                return;
            }
            selected.ticket = value;
            status.textContent = `Код получен для строки «${normalize(selected.target.textContent)}».`;
            confirm.hidden = false;
            confirm.focus();
        };
        confirm.onclick = async event => {
            const approved = selected;
            if (!event.isTrusted || !approved?.ticket)
                return;
            confirm.disabled = lookup.disabled = code.disabled = true;
            try {
                const image = await snapshot(approved, () => dialog.open && selected === approved);
                if (!dialog.open || selected !== approved)
                    return;
                const result = await chrome.runtime.sendMessage({
                    type: 'nextcloud-upload-capture', ticket: approved.ticket, eventId: approved.id, image
                });
                if (!result?.id)
                    throw new Error(result?.error || 'DLPsimple не подтвердил приём изображения.');
                status.textContent = `Снимок сохранён в расследовании. Материал ${result.id}.`;
                reset();
            } catch (error) {
                status.textContent = error.name === 'NotAllowedError' ? 'Разрешение не предоставлено. Снимок не отправлен.' : error.message;
            } finally {
                confirm.disabled = lookup.disabled = code.disabled = false;
            }
        };
    }

    if (navigator.mediaDevices?.getDisplayMedia && globalThis.RestrictionTarget?.fromElement) {
        chrome.runtime.sendMessage({ type: 'nextcloud-capture-config' }).then(config => {
            if (config?.sourceId && config.folder)
                show(config);
        }).catch(() => {});
    }
})();
