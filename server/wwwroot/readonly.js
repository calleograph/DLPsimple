(async () => {
  const out = document.getElementById('out');
  try {
    const response = await fetch('/api/v1/session', { credentials: 'same-origin' });
    const session = await response.json();
    if (!session.authenticated) {
      out.textContent = 'Требуется вход в консоль.';
      return;
    }
    const overviewResponse = await fetch('/api/v1/overview', { credentials: 'same-origin' });
    const overview = overviewResponse.ok ? await overviewResponse.json() : null;
    out.textContent = JSON.stringify({
      user: session.username,
      role: session.role,
      organization: session.organization,
      version: overview && overview.version,
      devices: overview && overview.devices,
      online: overview && overview.online,
      events: overview && overview.events,
      incidents: overview && overview.incidents
    }, null, 2);
  } catch (error) {
    out.textContent = 'Не удалось загрузить сводку: ' + error;
  }
})();
