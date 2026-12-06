chrome.storage.session.get(['status', 'server']).then(({status, server}) => {
  document.getElementById('status').textContent = status ?? 'Статус пока не получен.';
  document.getElementById('server').textContent = server ?? '';
});
