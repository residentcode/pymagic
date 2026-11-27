// An HTML project in the built PyMagic.exe: New Project's HTML kind writes index.html, css/style.css and js/script.js with nothing downloaded;
// the project tree offers Run, Debug and Open in browser for the page; the built-in web server shows it (its stylesheet and script too) with the
// reload script at its end, and tells the page to reload when a file is saved in the editor; Debug of index.html stops at a breakpoint of
// js/script.js in Edge (or Chrome) under the JavaScript debugger. (Run itself opens the system's browser: not done here.)
// Run: node desktop/e2e/htmlproject.check.mjs   (Debug needs Node.js and Edge or Chrome)
import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, existsSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { launch, project, sleep } from './app.mjs';

const $ = (id) => `document.getElementById(${JSON.stringify(id)})`;
const parent = mkdtempSync(join(tmpdir(), 'pymagic-html-'));
const site = join(parent, 'My Site');

// ---- New Project: the HTML kind, made by the engine of a window
{
    const app = await launch(project({ 'readme.md': '# scratch\n' }));
    try {
        const made = await app.page.evaluate(`fetch('/api/newproject', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ location: ${JSON.stringify(site)}, kind: 'html', git: false, welcome: false, environment: 'none' }) }).then(async (r) => ({ ok: r.ok, body: await r.json() }))`);
        console.log('New Project:', JSON.stringify(made.body));
        assert.ok(made.ok, JSON.stringify(made.body));
        assert.deepEqual(made.body.files, ['css/', 'index.html', 'js/']);
        assert.match(readFileSync(join(site, 'index.html'), 'utf8'), /<title>My Site<\/title>/);
        assert.ok(existsSync(join(site, 'css', 'style.css')) && existsSync(join(site, 'js', 'script.js')));
        assert.ok(!existsSync(join(site, 'node_modules')) && !existsSync(join(site, '.venv')), 'nothing downloaded, no environment');
    } finally {
        await app.close();
    }
}

// ---- the project opened: its menu, the built-in web server, the reload, Debug
const app = await launch(site);
const { page } = app;
try {
    await page.waitFor(`document.querySelector('#files li[data-path="index.html"]')`, 30000, 'index.html in the tree');
    await page.evaluate(`(() => { const li = document.querySelector('#files li[data-path="index.html"]'); const r = li.getBoundingClientRect(); li.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, clientX: r.left + 20, clientY: r.top + 5 })); })()`);
    await page.waitFor(`document.querySelector('.ctx-menu')`, 5000, 'the menu');
    const labels = await page.evaluate(`[...document.querySelector('.ctx-menu').querySelectorAll('.ctx-item .ctx-label')].map((x) => x.textContent)`);
    console.log('menu:', labels.slice(0, 6).join(' | '));
    for (const want of ["Run 'index.html'", "Debug 'index.html'", 'Open in browser']) assert.ok(labels.includes(want), want + ' in ' + labels.join(' | '));
    await page.key(27, 'Escape');

    // the built-in web server: the page with the reload script after its last line, its stylesheet and script with their types
    const url = await page.evaluate(`fetch('/api/site/url?file=index.html&reload=true').then((r) => r.json()).then((j) => j.url)`);
    console.log('built-in server:', url);
    assert.match(url, /^http:\/\/127\.0\.0\.1:\d+\/index\.html$/);
    const html = await (await fetch(url)).text();
    assert.ok(html.startsWith(readFileSync(join(site, 'index.html'), 'utf8')), 'the file as it is');
    assert.ok(html.endsWith('<script src="/__pymagic/reload.js"></script>\n'), html.slice(-80));
    const css = await fetch(new URL('css/style.css', url));
    assert.equal(css.headers.get('content-type'), 'text/css; charset=utf-8');
    assert.equal((await fetch(new URL('js/script.js', url))).headers.get('content-type'), 'text/javascript; charset=utf-8');
    assert.equal((await fetch(new URL('/api/settings', url))).status, 404, "the engine's /api is not on this server");

    // a page waiting for its reload is told when a file is saved in the editor
    const events = await fetch(new URL('/__pymagic/events', url));
    const reader = events.body.getReader();
    const decoder = new TextDecoder();
    let seen = '';
    const until = async (text, ms) => {
        const end = Date.now() + ms;
        while (!seen.includes(text) && Date.now() < end) {
            const r = await Promise.race([reader.read(), sleep(Math.max(0, end - Date.now())).then(() => null)]);
            if (!r || r.done) break;
            seen += decoder.decode(r.value);
        }
        return seen.includes(text);
    };
    assert.ok(await until(': PyMagic', 5000), 'the stream opens');
    await page.evaluate(`window.pymagic.openFile('css/style.css')`);
    await page.waitFor(`window.pymagic.editor.getModel()?.uri.path.endsWith('style.css')`, 20000, 'style.css');
    await page.evaluate(`(() => { const m = window.pymagic.editor.getModel(); m.applyEdits([{ range: m.getFullModelRange(), text: m.getValue().replace('margin: 2rem', 'margin: 3rem') }]); window.pymagic.runCommand('pymagic.file.save'); })()`);
    assert.ok(await until('data: reload', 8000), 'a reload after the save: ' + JSON.stringify(seen));
    console.log('reload after a save: OK');
    await reader.cancel();

    // Debug of index.html: Edge or Chrome opens it under the debugger and stops at the breakpoint of js/script.js
    await page.evaluate(`window.pymagic.openFile('js/script.js')`);
    await page.waitFor(`window.pymagic.editor.getModel()?.uri.path.endsWith('script.js')`, 20000, 'script.js');
    await page.evaluate(`(() => { const ed = window.pymagic.editor; ed.setPosition({ lineNumber: 2, column: 1 }); window.pymagic.runCommand('pymagic.run.toggleBreakpoint'); })()`);
    await page.evaluate(`window.pymagic.openFile('index.html')`);
    await page.waitFor(`window.pymagic.editor.getModel()?.uri.path.endsWith('index.html')`, 20000, 'index.html');
    await page.evaluate(`${$('b-debug')}.click()`);
    const stop = await page.waitFor(`!${$('b-over')}.disabled && document.querySelector('#frames div.sel')?.textContent`, 90000, 'the stop in the browser');
    console.log('stopped:', stop);
    assert.match(stop, /js\/script\.js:2$/);
    await page.evaluate(`${$('b-stop')}.click()`);
    await page.waitFor(`/exit code/.test(${$('output')}.textContent)`, 30000, 'the end');
    console.log('OK');
} finally {
    await app.close();
    try { rmSync(parent, { recursive: true, force: true }); } catch { /* still in use */ }
}
