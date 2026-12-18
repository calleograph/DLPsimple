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
  document.addEventListener('keydown', event => {
    refreshConfig();
    if (event.key !== 'Enter' || event.shiftKey || event.ctrlKey || event.altKey || event.metaKey || event.isComposing) return;
    if (!config.messenger || !allowedHost(location.hostname)) return;
    const target = event.target;
    if (!(target instanceof Element)) return;
    let text = '';
    if (target.tagName === 'TEXTAREA') text = target.value || '';
    else if (target.isContentEditable) text = target.innerText || target.textContent || '';
    if (!text || !text.trim() || text.length > 4000) return;
    const files = [...document.querySelectorAll('input[type="file"]')].flatMap(input => [...(input.files || [])])
      .filter(file => file && typeof file.name === 'string' && file.name.length > 0).slice(0, 10);
    const payload = { kind: 'messenger-message', text: text.trim() };
    if (files.length > 0) {
      payload.attachmentCount = files.length;
      payload.attachmentNames = files.map(file => file.name).join('; ').slice(0, 1000);
    }
    send(payload);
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
