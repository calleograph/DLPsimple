const maxBytes = 8 * 1024 * 1024;
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/;
const capability = /^[0-9a-f]{64}$/i;

function origin(value) {
    const url = new URL(value);
    if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' ||
        url.search || url.hash)
        throw new Error('В управляемой политике указан недопустимый HTTPS-адрес.');
    return url.origin;
}

async function handle(message, sender) {
    if (sender.frameId !== 0 || !sender.tab || sender.tab.incognito || sender.documentLifecycle !== 'active')
        return null;
    const configured = await chrome.storage.managed.get();
    const app = new URL(sender.url);
    if (app.origin !== origin(configured.nextcloudOrigin) ||
        !/^\/(?:index\.php\/)?apps\/activity\//.test(app.pathname))
        return null;
    const destination = origin(configured.dlpOrigin);
    const { sourceId, deviceToken, folder } = configured;
    if (!uuid.test(sourceId) || !capability.test(deviceToken) ||
        typeof folder !== 'string' || !folder.startsWith('/') || folder.length > 200 ||
        folder.slice(1).split('/').some(part => !part || part === '.' || part === '..') ||
        /[\\\u0000-\u001f]/.test(folder))
        throw new Error('Проверьте управляемую регистрацию источника и папку Nextcloud.');
    if (message?.type === 'nextcloud-capture-config')
        return { sourceId, folder };
    if (message?.type !== 'nextcloud-upload-capture' || !capability.test(message.ticket) ||
        !uuid.test(message.eventId) || typeof message.image !== 'string' ||
        !message.image.startsWith('data:image/png;base64,') ||
        message.image.length > Math.ceil(maxBytes / 3) * 4 + 22)
        throw new Error('Снимок или разовый код имеет недопустимый формат.');

    const png = Uint8Array.from(atob(message.image.slice(22)), character => character.charCodeAt(0));
    if (png.length > maxBytes || png.length < 33)
        throw new Error('Размер изображения вне допустимого диапазона.');
    const result = await fetch(destination + '/api/v1/device/visual-material', {
        method: 'POST',
        redirect: 'error',
        credentials: 'omit',
        cache: 'no-store',
        signal: AbortSignal.timeout(35_000),
        headers: {
            'Authorization': `Bearer ${deviceToken}`,
            'Content-Type': 'image/png',
            'X-DLP-Visual-Ticket': message.ticket,
            'X-DLP-Visual-Event': message.eventId
        },
        body: png
    });
    if (result.status !== 201)
        throw new Error(`DLPsimple не принял снимок (HTTP ${result.status}). Проверьте код и запись дела.`);
    const saved = await result.json();
    if (!uuid.test(saved.id) || !capability.test(saved.sha256))
        throw new Error('Сервер не подтвердил сохранение снимка.');
    return { id: saved.id, sha256: saved.sha256 };
}

chrome.runtime.onMessage.addListener((message, sender, respond) => {
    handle(message, sender).then(respond, error => respond({ error: error.message }));
    return true;
});
