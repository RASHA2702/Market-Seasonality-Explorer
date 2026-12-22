// What the gateway's own pages share: how elements are made, how times and amounts read, and how a session with the API is held.
const Page = (() => {
  'use strict';
  const zone = document.body.dataset.timeZone || 'UTC';
  const byId = (id) => document.getElementById(id);

  // Builds elements. Text always goes in as text, never as HTML.
  function h(tag, attributes, ...children) {
    const node = document.createElement(tag);
    for (const [name, value] of Object.entries(attributes || {})) {
      if (value === null || value === undefined || value === false) { continue; }
      if (name === 'class') { node.className = value; }
      else if (name === 'text') { node.textContent = value; }
      else if (name.startsWith('on')) { node.addEventListener(name.slice(2), value); }
      else { node.setAttribute(name, value === true ? '' : String(value)); }
    }
    for (const child of children.flat(Infinity)) {
      if (child === null || child === undefined || child === false) { continue; }
      node.append(child instanceof Node ? child : document.createTextNode(String(child)));
    }
    return node;
  }

  const dateTime = (() => {
    const options = { dateStyle: 'medium', timeStyle: 'short' };
    try { return new Intl.DateTimeFormat('en-IN', { ...options, timeZone: zone }); }
    catch { return new Intl.DateTimeFormat('en-IN', { ...options, timeZone: 'UTC' }); }
  })();
  const when = (iso) => (iso ? dateTime.format(new Date(iso)) : '–');
  // Amounts as an Indian reader writes them (₹4,50,000.00); assets without an ISO currency code keep their code.
  const money = (amount, currency) => {
    if (amount === null || amount === undefined) { return '–'; }
    try { return new Intl.NumberFormat('en-IN', { style: 'currency', currency, minimumFractionDigits: 2 }).format(Number(amount)); }
    catch { return amount + ' ' + currency; }
  };
  const pairs = (entries) => h('dl', null, entries.filter((entry) => entry && entry[1] !== null && entry[1] !== undefined && entry[1] !== '')
    .map(([label, value]) => [h('dt', { text: label }), h('dd', null, value)]));

  function table(headings, rows) {
    return h('div', { class: 'table-scroll' }, h('table', null,
      h('thead', null, h('tr', null, headings.map((heading) => h('th', { text: heading })))),
      h('tbody', null, rows.map((row) => h('tr', null, row.map((cell) => h('td', null, cell)))))));
  }

  class ApiError extends Error {
    constructor(status, code, message) { super(message); this.status = status; this.code = code; }
  }

  // What was asked for in a session that is over. Whoever has the page now has been told already.
  class SessionOver extends Error {
    constructor() { super('Your session has ended. Sign in again.'); }
  }

  // Asks the API and returns what it answers.
  async function request(path, method = 'GET', body = undefined, token = null) {
    const headers = { Accept: 'application/json' };
    if (token) { headers.Authorization = 'Bearer ' + token; }
    if (body !== undefined) { headers['Content-Type'] = 'application/json'; }
    let response;
    let text;
    try {
      response = await fetch(path, {
        method, headers, body: body === undefined ? undefined : JSON.stringify(body),
        cache: 'no-store', credentials: 'omit', redirect: 'error',
      });
      text = await response.text();
    } catch {
      throw new ApiError(0, 'NOT_REACHED', 'The gateway could not be reached. Try again.');
    }
    let data = null;
    try { data = text ? JSON.parse(text) : null; }
    catch {
      if (response.ok) { throw new ApiError(response.status, 'NOT_READABLE', 'The answer of the gateway could not be read. Try again.'); }
    }
    if (!response.ok) {
      throw new ApiError(response.status, data?.error?.code ?? 'ERROR', data?.error?.message ?? 'The request failed (' + response.status + ').');
    }
    return data;
  }

  // A session with the API. Its token is in this page's memory only: never stored, and never put in an address. `ended` clears the page
  // of what the session showed; it gets what to tell the person, however the session came to its end.
  class Session {
    #token = null;
    #idleLimitMs = 0;
    #lastActivity = 0;
    #signOutPath;
    #ended;

    constructor(signOutPath, ended) {
      this.#signOutPath = signOutPath;
      this.#ended = ended;
      for (const name of ['click', 'keydown', 'pointermove', 'scroll']) {
        document.addEventListener(name, () => { this.#lastActivity = Date.now(); }, { passive: true });
      }
      setInterval(() => {
        if (this.#token && Date.now() - this.#lastActivity > this.#idleLimitMs) {
          this.end('Signed out after ' + this.#idleLimitMs / 60000 + ' minutes without activity.');
        }
      }, 30000);
    }

    begin(signIn) {
      this.#token = signIn.token;
      this.#idleLimitMs = signIn.idleMinutes * 60 * 1000;
      this.#lastActivity = Date.now();
    }

    end(message) {
      if (this.#token) {
        // Ends the session on the server too; the page forgets it either way.
        fetch(this.#signOutPath, {
          method: 'POST', headers: { Authorization: 'Bearer ' + this.#token }, cache: 'no-store', credentials: 'omit', redirect: 'error', keepalive: true,
        }).catch(() => {});
      }
      this.#token = null;
      this.#ended(message);
    }

    // Asks the API in this session. An answer that comes after the session ended is not for whoever has the page now, and is dropped.
    async api(path, method = 'GET', body = undefined) {
      const token = this.#token;
      try {
        const data = await request(path, method, body, token);
        if (token === this.#token) { return data; }
      } catch (error) {
        if (token === this.#token) {
          if (error.status !== 401 && error.status !== 403) { throw error; }
          this.end('Your session has ended. Sign in again.');
        }
      }
      throw new SessionOver();
    }
  }

  // Says beside what the person did what went wrong with it.
  function show(target, error) {
    if (error instanceof SessionOver) { return; }
    target.textContent = error.message || String(error);
    target.hidden = false;
  }

  // Runs a form's action when it is submitted, once at a time, and says in the form's own .error what went wrong.
  function onSubmit(form, action) {
    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      const button = form.querySelector('button[type="submit"]');
      const error = form.querySelector('.error');
      error.hidden = true;
      button.disabled = true;
      try { await action(); }
      catch (failure) { show(error, failure); }
      finally { button.disabled = false; }
    });
  }

  return { byId, h, when, money, pairs, table, ApiError, request, Session, show, onSubmit };
})();
