export function navigationHost(url, allowed) {
  try {
    const parsed = new URL(url);
    if (parsed.protocol !== 'https:' || parsed.username || parsed.password) return null;
    const host = parsed.hostname.toLowerCase().replace(/\.$/u, '');
    return allowed.some(value => value.toLowerCase() === host) ? host : null;
  } catch {
    return null;
  }
}
