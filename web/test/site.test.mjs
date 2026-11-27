// What the built-in web server shows (web/src/site-model.js): which files are pages, and which run configuration URLs are pages of the project.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const load = async (file) => import('data:text/javascript;base64,' + Buffer.from(readFileSync(new URL('../src/' + file, import.meta.url), 'utf8')).toString('base64'));
const { isPage, isProjectPage } = await load('site-model.js');

test('a page is an .html or .htm file', () => {
    for (const rel of ['index.html', 'docs/A.HTM', 'a b/c.html']) assert.ok(isPage(rel), rel);
    for (const rel of ['index.html.bak', 'app.js', 'html', 'style.css', '', null, undefined]) assert.ok(!isPage(rel), String(rel));
});

test('a run configuration URL names a page of the project unless it is an address', () => {
    for (const url of ['index.html', 'docs/a.html', '/index.html', 'index.html?debug=1#top', ' index.html ']) assert.ok(isProjectPage(url), url);
    for (const url of ['http://localhost:5173/', 'https://example.com/a.html', 'file:///C:/a.html', 'C:/site/a.html', 'app.js', '', null]) assert.ok(!isProjectPage(url), String(url));
});
