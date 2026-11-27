// What the built-in web server shows (site.js): pure helpers, for the menus and the tests.

/** A web page of the project: an .html or .htm file (Run opens it in the browser, Debug under the JavaScript debugger). */
export const isPage = (rel) => /\.html?$/i.test(String(rel ?? ''));

/** A run configuration's URL that names a page of the project (index.html, docs/a.html) rather than an address: the built-in server shows it. */
export const isProjectPage = (url) => !!url && !/^[a-z][a-z0-9+.-]*:/i.test(String(url).trim()) && isPage(String(url).trim().replace(/[?#].*$/, ''));
