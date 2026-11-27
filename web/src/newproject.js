// File > New project…: where it goes, its kind (pure Python, FastAPI, Flask, Django, Jupyter, or one of the other kinds PyCharm has: HTML5
// Boilerplate, Bootstrap, Vite, React Native, Next.js, Node.js, Express), Git, a welcome script, and for a Python kind its environment (a project
// venv, uv, an existing interpreter such as conda's base, or none). The engine makes it (/api/newproject) and the desktop app opens it; in a
// browser the page says where it is.
import { toast } from './toast';
import { pluginsAtStart } from './settings';
import { kindsOff, pluginOn } from './plugin-model.js';
import { projectDesktop } from './openproject.js';

const KINDS = [
    ['python', 'Pure Python', 'A folder with a welcome script, if you want one.'],
    ['fastapi', 'FastAPI', 'main.py with two endpoints, requests to try them, and requirements.txt.'],
    ['flask', 'Flask', 'app.py, templates and static folders, and requirements.txt.'],
    ['django', 'Django', 'manage.py and the project package (settings, urls, wsgi, asgi), a templates folder, a first app if you name one, and requirements.txt.'],
    ['jupyter', 'Jupyter', 'A first notebook and requirements.txt.'],
    // a plain site: index.html, its stylesheet and script; nothing is downloaded and Node.js is not needed
    ['html', 'HTML', 'index.html with css/style.css and js/script.js; nothing is downloaded. Run of index.html shows it on the built-in web server, and it reloads when you save.', 'other'],
    // the other kinds, made by their own generators with Node.js (npm downloads them)
    ['html5boilerplate', 'HTML5 Boilerplate', 'HTML5 Boilerplate of the chosen version: index.html, its css, js and images, as its makers ship it.', 'other'],
    ['bootstrap', 'Bootstrap', "Bootstrap of the chosen version (its css and js folders) and Bootstrap's starter page as index.html.", 'other'],
    ['vite', 'Vite', 'A Vite project from the template chosen (create-vite), its packages installed with npm.', 'other'],
    ['reactnative', 'React Native', 'A React Native app made by the React Native CLI (a large download).', 'other'],
    ['nextjs', 'Next.js', 'A Next.js app made by create-next-app with the choices below. The folder name must be in lower case.', 'other'],
    ['nodejs', 'Node.js', 'package.json and index.js; nothing is downloaded.', 'other'],
    ['express', 'Express', 'An Express app made by express-generator with the view engine chosen, its packages installed with npm.', 'other'],
    // PHP's, made by Composer
    ['laravel', 'Laravel', 'A Laravel app made by Composer (composer create-project laravel/laravel), with its .env, app key and SQLite database. It needs PHP 8.2 or later and Composer: found by themselves, or named in Settings > PHP. With PHP on a machine reached by SSH, the Composer there makes it and it is copied here.', 'php'],
];
/** Whether a kind is PHP's (made by Composer, no Python environment, no Node options). */
export const isPhpKind = (kind) => KINDS.some(([id, , , group]) => id === kind && group === 'php');

const VITE_TEMPLATES = ['vanilla', 'vanilla-ts', 'vue', 'vue-ts', 'react', 'react-ts', 'react-swc', 'react-swc-ts', 'preact', 'preact-ts', 'lit', 'lit-ts', 'svelte', 'svelte-ts', 'solid', 'solid-ts', 'qwik', 'qwik-ts'];
const EXPRESS_VIEWS = [['dust', 'Dust'], ['ejs', 'EJS'], ['hbs', 'Handlebars'], ['hjs', 'Hogan.js'], ['pug', 'Pug (Jade)'], ['twig', 'Twig'], ['vash', 'Vash'], ['none', 'None']];
const EXPRESS_CSS = [['css', 'Plain CSS'], ['less', 'LESS'], ['stylus', 'Stylus'], ['compass', 'Compass'], ['sass', 'Sass']];
/** The kinds whose own version is chosen among the options (the npm registry lists them), and what that row says. */
const VERSIONED = new Map([['html5boilerplate', 'Version'], ['bootstrap', 'Version'], ['reactnative', 'React Native version']]);
/** Whether a kind is one of the other kinds (no Python environment). */
export const isOtherKind = (kind) => KINDS.some(([id, , , group]) => id === kind && group === 'other');

/** The folder a new project is suggested in: beside the open one. */
export const suggestedLocation = (root, name = 'untitled') => {
    const sep = root.includes('\\') ? '\\' : '/';
    const parent = root.replace(/[\\/]+$/, '').replace(/[\\/][^\\/]*$/, '');
    return `${parent}${sep}${name}`;
};

/**
 * The New project dialog. From the welcome screen (newproject-page.js) `near` is the folder the location is suggested beside (the last
 * project), `onCancel` goes back to the welcome screen, and `openHere` opens the project made in this window without asking.
 */
export async function openNewProject({ near = null, onCancel = null, openHere = false } = {}) {
    const desktop = projectDesktop();
    const info = await fetch('/api/info').then((r) => r.json()).catch(() => ({}));
    const interpreters = await fetch('/api/interpreters').then((r) => r.json()).catch(() => []);
    const local = interpreters.filter((i) => !i.target || i.target === 'local');

    const shade = document.createElement('div');
    shade.className = 'settings-shade';
    const box = document.createElement('div');
    box.className = 'np-box';
    box.innerHTML = `
      <h3>New project</h3>
      <label class="np-row">Location <span class="np-loc"><input id="np-location" spellcheck="false"><button id="np-browse" type="button">Browse…</button></span></label>
      <div class="np-group">Python</div>
      <div class="np-kinds" id="np-kinds"></div>
      <div class="np-group" id="np-other-head">Other</div>
      <div class="np-kinds" id="np-kinds-other"></div>
      <p class="set-note" id="np-kind-note"></p>
      <label class="np-check"><input type="checkbox" id="np-git" checked> Create a Git repository</label>
      <label class="np-check" id="np-welcome-row"><input type="checkbox" id="np-welcome" checked> Create a welcome script (main.py)</label>
      <div id="np-django" class="np-django" style="display:none">
        <label class="np-check">Template language <select id="np-dj-lang"><option value="django">Django</option><option value="jinja2">Jinja2</option></select></label>
        <label class="np-check">Templates folder <input id="np-dj-folder" value="templates" spellcheck="false"></label>
        <label class="np-check">First app <input id="np-dj-app" placeholder="none (an app's name, such as shop)" spellcheck="false"></label>
        <label class="np-check"><input type="checkbox" id="np-dj-admin" checked> The admin (django.contrib.admin and its URL)</label>
      </div>
      <div id="np-js" class="np-django" style="display:none">
        <div class="np-grid">
          <label for="np-js-runtime">Node runtime</label>
          <span class="np-gen"><select id="np-js-runtime"></select></span>
          <label for="np-js-command" id="np-js-gen-label">generator</label>
          <span class="np-gen" id="np-js-gen-row"><input id="np-js-command" spellcheck="false" title="The command that makes the project; change it as you like (it must start with npx)"><select id="np-js-gen-version" title="The generator's version"><option value="">latest</option></select></span>
        </div>
        <p class="set-note" id="np-js-node"></p>
        <div class="np-group" id="np-js-options-head">Options</div>
        <label class="np-check" id="np-js-version-row"><span id="np-js-version-label">Version</span> <select id="np-js-version"><option value="">latest</option></select> <span class="set-note" id="np-js-versions-note"></span></label>
        <label class="np-check" id="np-js-template-row">Template <select id="np-js-template"></select></label>
        <label class="np-check" id="np-js-view-row">View Engine <select id="np-js-view"></select></label>
        <label class="np-check" id="np-js-css-row">Stylesheet Engine <select id="np-js-css"></select></label>
        <div id="np-js-next" class="np-next">
          <label class="np-check"><input type="checkbox" id="np-js-ts" checked> TypeScript</label>
          <label class="np-check"><input type="checkbox" id="np-js-eslint" checked> ESLint</label>
          <label class="np-check"><input type="checkbox" id="np-js-tailwind" checked> Tailwind CSS</label>
          <label class="np-check"><input type="checkbox" id="np-js-app" checked> App Router</label>
          <label class="np-check"><input type="checkbox" id="np-js-src"> A src folder</label>
        </div>
        <label class="np-check" id="np-js-install-row"><input type="checkbox" id="np-js-install" checked> Install its packages (npm install)</label>
      </div>
      <div id="np-python-env">
      <h4>Interpreter</h4>
      <label class="np-check"><input type="radio" name="np-env" value="venv" checked> A project venv (.venv), made by <select id="np-base"></select></label>
      <label class="np-check"><input type="radio" name="np-env" value="uv"> uv: <input id="np-uv" value="uv" spellcheck="false" title="The uv program, or its path"> Python <input id="np-version" placeholder="3.13" spellcheck="false" size="6"></label>
      <label class="np-check"><input type="radio" name="np-env" value="interpreter"> An existing interpreter (base conda, or any other) <select id="np-existing"></select></label>
      <label class="np-check"><input type="radio" name="np-env" value="none"> None for now</label>
      </div>
      <p class="set-note" id="np-status"></p>
      <div class="set-buttons"><button id="np-cancel" type="button">Cancel</button><button id="np-create" class="primary" type="button">Create</button></div>`;
    shade.append(box);
    document.body.append(shade);
    const $ = (id) => box.querySelector('#' + id);
    const location = $('np-location');
    location.value = near ? suggestedLocation(near) : info.root ? suggestedLocation(info.root) : '';
    let kind = 'python';
    // Settings > Plugins: the kinds of the plugins that are off (Django, Jupyter) are not offered, nor Git when its plugin is off
    const offKinds = kindsOff(pluginsAtStart());
    if (!pluginOn(pluginsAtStart(), 'git')) {
        $('np-git').checked = false;
        $('np-git').closest('label').style.display = 'none';
    }
    for (const t of VITE_TEMPLATES)
        $('np-js-template').add(new Option(t, t));
    $('np-js-template').value = 'react-ts';
    for (const [v, label] of EXPRESS_VIEWS)
        $('np-js-view').add(new Option(label, v));
    $('np-js-view').value = 'pug';
    for (const [v, label] of EXPRESS_CSS)
        $('np-js-css').add(new Option(label, v));
    // the versions npm lists, asked once per query (a kind's own: ?kind=, a generator's: ?package=)
    const versionsAsked = new Map();
    const versionsOf = (query) => {
        if (!versionsAsked.has(query))
            versionsAsked.set(query, fetch('/api/newproject/versions?' + query).then((r) => r.json()).catch(() => []));
        return versionsAsked.get(query);
    };
    async function fillVersions(select, query, id, note) {
        select.replaceChildren(new Option('latest', ''));
        if (note) note.textContent = 'asking npm for its versions…';
        const list = await versionsOf(query);
        if (kind !== id)
            return;
        for (const v of list)
            select.add(new Option(v, v));
        if (list.length)
            select.value = list[0];
        if (note) note.textContent = list.length ? '' : 'npm could not be reached: the latest is taken';
    }
    function showVersions(id) {
        $('np-js-versions-note').textContent = '';
        if (VERSIONED.has(id))
            void fillVersions($('np-js-version'), 'kind=' + id, id, $('np-js-versions-note'));
    }
    // the Node runtimes of this computer and each kind's generator with its default command (the engine's), asked once
    const commands = new Map();   // kind -> the command as last written in this dialog
    let nodeInfo = null;
    const nodeAsked = () => (nodeInfo ??= fetch('/api/newproject/node').then((r) => r.json()).catch(() => ({ runtimes: [], generators: {} })).then((n) => {
        for (const r of n.runtimes ?? [])
            $('np-js-runtime').add(new Option(`node   ${r.path}   ${r.version}`, r.path));
        return n;
    }));
    $('np-js-command').oninput = () => commands.set(kind, $('np-js-command').value);
    async function showGenerator(id) {
        const n = await nodeAsked();
        if (kind !== id)
            return;
        $('np-js-node').textContent = (n.runtimes ?? []).length || id === 'nodejs' ? '' : 'Node.js was not found: install it from nodejs.org to make this kind of project.';
        const generator = n.generators?.[id];
        $('np-js-gen-label').style.display = $('np-js-gen-row').style.display = generator ? '' : 'none';
        if (!generator)
            return;
        $('np-js-gen-label').textContent = generator.package + ':';
        $('np-js-command').value = commands.get(id) ?? generator.command;
        void fillVersions($('np-js-gen-version'), 'package=' + encodeURIComponent(generator.package), id, null);
    }
    function pick(id, note, b) {
        kind = id;
        for (const x of [...$('np-kinds').children, ...$('np-kinds-other').children]) x.classList.toggle('active', x === b);
        $('np-kind-note').textContent = note;
        const other = isOtherKind(id);
        $('np-welcome-row').style.display = id === 'python' ? '' : 'none';
        $('np-django').style.display = id === 'django' ? '' : 'none';
        $('np-python-env').style.display = other || isPhpKind(id) ? 'none' : '';
        // (a plain HTML project has no options: no Node.js, nothing to choose)
        $('np-js').style.display = other && id !== 'html' ? '' : 'none';
        if (!other || id === 'html')
            return;
        $('np-js-version-row').style.display = VERSIONED.has(id) ? '' : 'none';
        $('np-js-version-label').textContent = VERSIONED.get(id) ?? 'Version';
        $('np-js-template-row').style.display = id === 'vite' ? '' : 'none';
        $('np-js-view-row').style.display = $('np-js-css-row').style.display = id === 'express' ? '' : 'none';
        $('np-js-next').style.display = id === 'nextjs' ? '' : 'none';
        $('np-js-install-row').style.display = ['vite', 'express', 'nextjs', 'reactnative'].includes(id) ? '' : 'none';
        $('np-js-options-head').style.display = id === 'nodejs' ? 'none' : '';
        showVersions(id);
        void showGenerator(id);
    }
    for (const [id, label, note, group] of KINDS.filter(([k]) => !offKinds.includes(k))) {
        const b = document.createElement('button');
        b.type = 'button';
        b.textContent = label;
        b.dataset.kind = id;
        b.onclick = () => pick(id, note, b);
        $(group === 'other' || group === 'php' ? 'np-kinds-other' : 'np-kinds').append(b);
    }
    // a group with no kind left (Settings > Plugins) is not shown
    $('np-other-head').style.display = $('np-kinds-other').childElementCount ? '' : 'none';
    $('np-kinds').firstElementChild.click();
    for (const select of [$('np-base'), $('np-existing')])
        for (const i of local)
            select.add(new Option(`${i.label ?? i.version}: ${i.path}`, i.path));
    // the base of a venv is better not a venv; conda's base is a good existing one
    const notVenv = local.find((i) => !i.isVenv);
    if (notVenv)
        $('np-base').value = notVenv.path;
    const conda = local.find((i) => i.kind === 'conda');
    if (conda)
        $('np-existing').value = conda.path;
    if (local.length === 0) {
        $('np-base').add(new Option('no Python found', ''));
        box.querySelector('input[value="none"]').checked = true;
    }
    $('np-browse').style.display = desktop?.pickFolder ? '' : 'none';
    $('np-browse').onclick = async () => {
        const chosen = await desktop.pickFolder(location.value);
        if (chosen)
            location.value = chosen;
    };
    let made = false;
    const close = () => { shade.remove(); if (!made) onCancel?.(); };
    $('np-cancel').onclick = close;
    shade.onmousedown = (e) => { if (e.target === shade) close(); };
    box.onkeydown = (e) => { if (e.key === 'Escape') close(); };
    $('np-create').onclick = async () => {
        const other = isOtherKind(kind);
        const php = isPhpKind(kind);
        const environment = other || php ? 'none' : box.querySelector('input[name="np-env"]:checked').value;
        const body = {
            location: location.value.trim(), kind, git: $('np-git').checked, welcome: $('np-welcome').checked, environment,
            python: environment === 'venv' ? $('np-base').value : environment === 'interpreter' ? $('np-existing').value : undefined,
            uvPath: $('np-uv').value, pythonVersion: $('np-version').value,
            installPackages: other ? $('np-js-install').checked : undefined,
            js: other ? {
                version: $('np-js-version').value || undefined, template: $('np-js-template').value, view: $('np-js-view').value, css: $('np-js-css').value,
                node: $('np-js-runtime').value || undefined, command: $('np-js-gen-row').style.display === 'none' ? undefined : $('np-js-command').value.trim() || undefined,
                generatorVersion: $('np-js-gen-version').value || undefined,
                typeScript: $('np-js-ts').checked, eslint: $('np-js-eslint').checked, tailwind: $('np-js-tailwind').checked, appRouter: $('np-js-app').checked, srcDir: $('np-js-src').checked,
            } : undefined,
            django: kind === 'django' ? { templateLanguage: $('np-dj-lang').value, templatesFolder: $('np-dj-folder').value.trim() || 'templates', appName: $('np-dj-app').value.trim() || undefined, admin: $('np-dj-admin').checked } : undefined,
        };
        $('np-create').disabled = true;
        $('np-status').textContent = php ? 'Creating it with Composer (it downloads Laravel: a few minutes)…' : other ? (kind === 'nodejs' || kind === 'html' ? 'Creating…' : 'Creating it with npm (this can take a few minutes)…') : environment === 'none' ? 'Creating…' : 'Creating the project and its environment…';
        let res;
        try {
            res = await fetch('/api/newproject', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) });
        }
        catch (e) {
            res = null;
        }
        const answer = res ? await res.json().catch(() => ({})) : {};
        if (!res?.ok) {
            $('np-status').textContent = answer.error ?? 'The project could not be made.';
            $('np-create').disabled = false;
            return;
        }
        made = true;
        close();
        for (const note of answer.notes ?? [])
            toast(note);
        if (openHere && window.pymagicDesktop?.openProject)
            await window.pymagicDesktop.openProject(answer.folder, 'this');
        else if (desktop?.openProject)
            await desktop.openProject(answer.folder);
        else
            toast(`The project is in ${answer.folder}; start PyMagic there to open it.`);
    };
    location.focus();
    location.select();
}
