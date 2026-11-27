// The built-in web server of the project (the engine's SiteServer): an .html file of the project shown in a web browser at
// http://127.0.0.1:PORT/<its path>, as PyCharm's Open in Browser does, and reloaded there when a file of the project is saved
// (Settings > Web browsers). Run of an .html file opens it so; Debug opens it under the JavaScript debugger (run.js).

import { settings } from './settings';
import { isPage } from './site-model.js';

export { isPage };

/** The address of a file of the project on the built-in server (started the first time). Throws with the engine's reason. */
export async function siteUrl(rel) {
    const query = new URLSearchParams({ file: rel, reload: String(settings().browserReload !== 'off') });
    const r = await fetch('/api/site/url?' + query);
    const answer = await r.json().catch(() => ({}));
    if (!r.ok || !answer.url) throw new Error(answer.error ?? 'The built-in web server did not answer.');
    return answer.url;
}

let found = null;
/** The browsers of this computer (Edge, Chrome, Firefox, …): [{ id, name, path }], asked once. */
export function browsers() {
    found ??= fetch('/api/site/browsers').then((r) => (r.ok ? r.json() : [])).catch(() => []);
    return found;
}

/**
 * Opens an address in a browser: the one asked for (an id of browsers(), or a path to its program), else the one of Settings > Web browsers,
 * else the system's default browser (the desktop app gives window.open to it).
 */
export async function openUrl(url, browser = '') {
    const chosen = browser || settings().browserPath || '';
    if (chosen) {
        const r = await fetch('/api/site/open', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ url, browser: chosen }) });
        if (r.ok) return;
        const answer = await r.json().catch(() => ({}));
        throw new Error(answer.error ?? 'The browser did not start.');
    }
    window.open(url, '_blank');
}

/** Open in browser of a file of the project: its address on the built-in server, in the browser given (or the default one). */
export async function openInBrowser(rel, browser = '') {
    await openUrl(await siteUrl(rel), browser);
}
