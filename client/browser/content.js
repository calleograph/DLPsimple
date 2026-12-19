(() => {
  let config = { browser: false, messenger: false, hosts: [] };
  let lastConfig = 0;
  const formTypes = element => {
    if (element.tagName === 'TEXTAREA') return 'textarea';
    if (element.tagName === 'SELECT') return 'select';
    if (element.tagName === 'INPUT') return (element.type || 'text').toLowerCase();
    return 'other';
  };
  function refreshConfig() {
    if (Date.now() - lastConfig < 3000) return;
    lastConfig = Date.now();
    try {
      chrome.runtime.sendMessage({ type: 'dlp-config' }, response => {
        if (response && typeof response === 'object') config = response;
      });
    } catch { /* Extension context can be unavailable on protected pages. */ }
  }
  function send(payload) {
    try { chrome.runtime.sendMessage({ type: 'dlp-content', payload: Object.assign({ pageUrl: location.href }, payload) }); }
    catch { /* Ignore protected pages and reloaded extension contexts. */ }
  }
  function allowedHost(host) {
    const target = String(host || '').toLowerCase().replace(/\.$/u, '');
    return (Array.isArray(config.hosts) ? config.hosts : []).some(item => {
      const suffix = String(item || '').toLowerCase().replace(/^\*\./u, '').replace(/\.$/u, '');
      return suffix.length > 0 && (target === suffix || target.endsWith('.' + suffix));
    });
  }
  refreshConfig();
  setInterval(refreshConfig, 5000);
  let lastMessage = '';
  let lastMessageAt = 0;
  function elementText(element) {
    if (!(element instanceof Element)) return '';
    if (element.tagName === 'TEXTAREA') return element.value || '';
    if (element.isContentEditable || element.getAttribute?.('contenteditable') === 'true') {
      return element.innerText || element.textContent || '';
    }
    if (element.tagName === 'INPUT' && /^(text|search|)$/i.test(element.type || '')) return element.value || '';
    return '';
  }
  function nearbyEditable(button) {
    const candidates = [];
    if (document.activeElement instanceof Element) candidates.push(document.activeElement);
    const form = button.closest?.('form');
    if (form) candidates.push(...form.querySelectorAll('textarea,[contenteditable="true"],input[type="text"],input:not([type])'));
    let parent = button.parentElement;
    for (let depth = 0; depth < 4 && parent; depth++, parent = parent.parentElement) {
      candidates.push(...parent.querySelectorAll('textarea,[contenteditable="true"],input[type="text"],input:not([type])'));
    }
    const previous = button.previousElementSibling;
    if (previous) candidates.push(previous);
    return candidates.find(element => elementText(element).trim().length > 0) || null;
  }
  function emitMessenger(editable) {
    if (!editable) return;
    const text = elementText(editable);
    if (!text || !text.trim() || text.length > 4000) return;
    const now = Date.now();
    if (text.trim() === lastMessage && now - lastMessageAt < 1500) return;
    lastMessage = text.trim();
    lastMessageAt = now;
    const files = [...document.querySelectorAll('input[type="file"]')].flatMap(input => [...(input.files || [])])
      .filter(file => file && typeof file.name === 'string' && file.name.length > 0).slice(0, 10);
    const payload = { kind: 'messenger-message', text: text.trim() };
    if (files.length > 0) {
      payload.attachmentCount = files.length;
      payload.attachmentNames = files.map(file => file.name).join('; ').slice(0, 1000);
    }
    send(payload);
  }
  document.addEventListener('keydown', event => {
    refreshConfig();
    if (event.key !== 'Enter' || event.shiftKey || event.ctrlKey || event.altKey || event.metaKey || event.isComposing) return;
    if (!config.messenger || !allowedHost(location.hostname)) return;
    emitMessenger(event.target);
  }, true);
  document.addEventListener('click', event => {
    refreshConfig();
    if (!config.messenger || !allowedHost(location.hostname)) return;
    const target = event.target;
    if (!(target instanceof Element)) return;
    const button = target.closest('button,[role="button"],input[type="submit"],input[type="button"]');
    if (!button || button.disabled) return;
    const editable = nearbyEditable(button);
    emitMessenger(editable);
  }, true);
  document.addEventListener('change', event => {
    if (!config.browser) return;
    const target = event.target;
    if (!(target instanceof HTMLInputElement) || target.type !== 'file') return;
    for (const file of [...(target.files || [])].slice(0, 10)) {
      send({ kind: 'file-uploaded', fileName: file.name, fileSize: String(file.size || 0), mediaType: file.type || undefined });
    }
  }, true);
  document.addEventListener('submit', event => {
    if (!config.browser) return;
    const form = event.target;
    if (!(form instanceof HTMLFormElement)) return;
    const controls = [...form.elements].filter(element => {
      if (!['INPUT', 'TEXTAREA', 'SELECT'].includes(element.tagName)) return false;
      return !(element.tagName === 'INPUT' && ['button', 'submit', 'reset', 'image'].includes((element.type || '').toLowerCase()));
    });
    const fields = [...new Set(controls.map(formTypes).filter(type => /^[a-z]{1,32}$/u.test(type)))]
      .sort().slice(0, 20).join(',');
    send({
      kind: 'form-submitted', formAction: form.action || location.href,
      formMethod: (form.method || 'get').toUpperCase() === 'POST' ? 'POST' : 'GET',
      formFieldCount: String(controls.length), formFields: fields
    });
  }, true);
})();
