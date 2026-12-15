'use strict';

const ITER = 600000;
const LOCK_AFTER_MS = 5 * 60 * 1000;
const tg = window.Telegram && window.Telegram.WebApp;
const initData = (tg && tg.initData) || '';

const S = { version: 0, salt: null, key: null, vault: null, timer: null };

const $app = document.getElementById('app');
const enc = new TextEncoder(), dec = new TextDecoder();
const b64 = (buf) => btoa(String.fromCharCode(...new Uint8Array(buf)));
const unb64 = (s) => Uint8Array.from(atob(s), (c) => c.charCodeAt(0));

function el(tag, props, ...children) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (k === 'class') e.className = v;
    else if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
    else if (k === 'text') e.textContent = v;
    else e.setAttribute(k, v);
  }
  for (const c of children) if (c != null) e.append(c);
  return e;
}
function render(...nodes) { $app.replaceChildren(...nodes); window.scrollTo(0, 0); }
function toast(msg) {
  const t = document.getElementById('toast');
  t.textContent = msg; t.hidden = false;
  clearTimeout(toast.h); toast.h = setTimeout(() => { t.hidden = true; }, 2200);
}
function haptic(type) { try { tg && tg.HapticFeedback.notificationOccurred(type); } catch (_) { } }

async function api(method, path, body) {
  const res = await fetch('/api/' + path, {
    method,
    headers: { 'X-Telegram-Init-Data': initData, 'Content-Type': 'application/json' },
    body: body ? JSON.stringify(body) : undefined,
    cache: 'no-store',
  });
  let data = null;
  try { data = await res.json(); } catch (_) { }
  return { status: res.status, data };
}
const errText = (r) => (r.data && r.data.error) || ('error ' + r.status);

async function deriveKey(password, salt, iterations = ITER) {
  const base = await crypto.subtle.importKey('raw', enc.encode(password), 'PBKDF2', false, ['deriveKey']);
  return crypto.subtle.deriveKey({ name: 'PBKDF2', hash: 'SHA-256', salt, iterations },
    base, { name: 'AES-GCM', length: 256 }, false, ['encrypt', 'decrypt']);
}
async function sealVault() {
  const iv = crypto.getRandomValues(new Uint8Array(12));
  const ct = await crypto.subtle.encrypt({ name: 'AES-GCM', iv }, S.key, enc.encode(JSON.stringify(S.vault)));
  return JSON.stringify({ v: 1, kdf: 'pbkdf2-sha256', iter: ITER, salt: b64(S.salt), iv: b64(iv), ct: b64(ct) });
}
async function openVault(blob, password) {
  const o = JSON.parse(blob);
  const salt = unb64(o.salt);
  const key = await deriveKey(password, salt, o.iter);
  const pt = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: unb64(o.iv) }, key, unb64(o.ct));
  return { key, salt, vault: JSON.parse(dec.decode(pt)) };
}
function genPassword(len = 20) {
  const chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_=+?';
  const out = [];
  const max = 256 - (256 % chars.length);
  while (out.length < len) {
    for (const b of crypto.getRandomValues(new Uint8Array(len * 2))) {
      if (b < max && out.length < len) out.push(chars[b % chars.length]);
    }
  }
  return out.join('');
}
function strength(p) {
  let s = 0;
  if (p.length >= 8) s++; if (p.length >= 12) s++; if (p.length >= 16) s++;
  if (/[a-z]/.test(p) && /[A-Z]/.test(p)) s++; if (/\d/.test(p)) s++; if (/[^A-Za-z0-9]/.test(p)) s++;
  return Math.min(s, 5);
}
function meter(input) {
  const bar = el('div'); const m = el('div', { class: 'meter' }, bar);
  input.addEventListener('input', () => {
    const s = strength(input.value);
    bar.style.width = (s * 20) + '%';
    bar.style.background = ['#e5534b', '#e5534b', '#e0a43b', '#e0a43b', '#57ab5a', '#57ab5a'][s];
  });
  return m;
}
async function copy(text) {
  try { await navigator.clipboard.writeText(text); }
  catch (_) {
    const t = el('textarea'); t.value = text; document.body.append(t); t.select();
    document.execCommand('copy'); t.remove();
  }
  haptic('success'); toast('Copied');
}

function lock(reason) {
  S.key = null; S.vault = null; clearTimeout(S.timer);
  if (reason) toast(reason);
  start();
}
function touch() {
  if (!S.key) return;
  clearTimeout(S.timer);
  S.timer = setTimeout(() => lock('Locked (5 minutes idle)'), LOCK_AFTER_MS);
}
['click', 'keydown', 'touchstart'].forEach((e) => document.addEventListener(e, touch, { passive: true }));

async function save() {
  const blob = await sealVault();
  const r = await api('PUT', 'vault', { expectedVersion: S.version, blob });
  if (r.status === 409) {
    toast('Changed elsewhere — open it again');
    lock(); return false;
  }
  if (r.status !== 200) { toast('Could not save: ' + errText(r)); return false; }
  S.version = r.data.version;
  return true;
}

function message(icon, text, retry) {
  render(el('div', { class: 'card center' }, el('div', { class: 'logo', text: icon }), el('p', { text }),
    retry ? el('button', { class: 'wide', text: 'Try again', onclick: start }) : null));
}

async function start() {
  if (tg) { tg.ready(); tg.expand(); }
  const r = await api('GET', 'vault');
  if (r.status === 401) return message('🔐', 'This app opens only inside Telegram.');
  if (r.status === 403) return message('⛔', 'This is a private app. Access denied.');
  if (r.status === 404) return welcome();
  if (r.status !== 200) return message('⚠️', errText(r), true);
  S.version = r.data.version;
  unlockScreen(r.data.blob);
}

function welcome() {
  const p1 = el('input', { type: 'password', autocomplete: 'new-password', placeholder: 'At least 10 characters' });
  const p2 = el('input', { type: 'password', autocomplete: 'new-password', placeholder: 'Once more' });
  const err = el('div', { class: 'err' });
  const label = 'Create password and enter';
  const btn = el('button', { class: 'wide', text: label });
  btn.onclick = async () => {
    err.textContent = '';
    if (p1.value.length < 10) { err.textContent = 'Use at least 10 characters.'; return; }
    if (p1.value !== p2.value) { err.textContent = 'Passwords do not match.'; return; }
    btn.disabled = true; btn.textContent = 'Encrypting…';
    S.salt = crypto.getRandomValues(new Uint8Array(16));
    S.key = await deriveKey(p1.value, S.salt);
    S.vault = { entries: [] };
    S.version = 0;
    if (await save()) { haptic('success'); touch(); listScreen(); }
    else { btn.disabled = false; btn.textContent = label; }
  };
  render(
    el('div', { class: 'logo', text: '🔐' }),
    el('h1', { class: 'center', text: 'Welcome!' }),
    el('p', { class: 'center muted', text: 'Create a password to enter the app.' }),
    el('div', { class: 'card' },
      el('label', { text: 'Master password' }), p1, meter(p1),
      el('label', { text: 'Repeat the password' }), p2, err, btn),
    el('p', { class: 'muted', text: '⚠️ This password is never stored or sent anywhere. If you forget it, ' +
      'nobody can recover your passwords — write it down on paper.' }));
  p1.focus();
}

function unlockScreen(blob) {
  const p = el('input', { type: 'password', autocomplete: 'current-password', placeholder: 'Master password' });
  const err = el('div', { class: 'err' });
  const btn = el('button', { class: 'wide', text: 'Unlock' });
  const go = async () => {
    err.textContent = ''; btn.disabled = true; btn.textContent = 'Unlocking…';
    try {
      const o = await openVault(blob, p.value);
      Object.assign(S, o); haptic('success'); touch(); listScreen();
    } catch (_) {
      haptic('error'); err.textContent = 'Wrong password.'; btn.disabled = false; btn.textContent = 'Unlock'; p.select();
    }
  };
  btn.onclick = go;
  p.addEventListener('keydown', (e) => { if (e.key === 'Enter') go(); });
  render(el('div', { class: 'logo', text: '🔐' }), el('h1', { class: 'center', text: 'Vault' }),
    el('div', { class: 'card' }, el('label', { text: 'Master password' }), p, err, btn));
  p.focus();
}

function listScreen(query = '') {
  const q = el('input', { type: 'search', placeholder: 'Search…', value: query });
  const ul = el('ul', { class: 'list' });
  const fill = () => {
    const s = q.value.trim().toLowerCase();
    const items = S.vault.entries
      .filter((e) => !s || [e.title, e.login, e.url, e.note].some((x) => (x || '').toLowerCase().includes(s)))
      .sort((a, b) => a.title.localeCompare(b.title));
    ul.replaceChildren(...items.map((e) => el('li', { onclick: () => viewScreen(e.id) },
      el('div', { class: 't', text: e.title }), el('div', { class: 's', text: e.login || e.url || '' }))));
    if (!items.length) ul.append(el('p', { class: 'muted center', text: S.vault.entries.length ? 'Nothing found' : 'Nothing here yet. Tap «+ Add».' }));
  };
  q.addEventListener('input', fill);
  render(
    el('div', { class: 'top' }, el('h1', { text: '🔐 Vault' }),
      el('div', { class: 'row' },
        el('button', { class: 'ghost', text: '⚙️', title: 'Settings', onclick: settingsScreen }),
        el('button', { class: 'ghost', text: '🔒', title: 'Lock', onclick: () => lock() }))),
    q, el('button', { class: 'wide', text: '+ Add', onclick: () => editScreen(null) }), ul);
  fill();
}

function viewScreen(id) {
  const e = S.vault.entries.find((x) => x.id === id);
  if (!e) return listScreen();
  const hidden = '••••••••••';
  const pw = el('span', { class: 'v', text: hidden });
  let shown = false;
  const field = (name, value, secret) => !value ? null : el('div', { class: 'field' },
    el('label', { text: name }),
    el('div', { class: 'row' }, secret ? pw : el('span', { class: 'v', text: value }),
      secret ? el('button', { class: 'small ghost', text: '👁', onclick: () => { shown = !shown; pw.textContent = shown ? value : hidden; } }) : null,
      el('button', { class: 'small', text: 'Copy', onclick: () => copy(value) })));
  render(
    el('button', { class: 'ghost', text: '← Back', onclick: () => listScreen() }),
    el('div', { class: 'card' }, el('h2', { text: e.title }),
      field('Login', e.login), field('Password', e.password, true), field('Website', e.url),
      e.note ? el('div', { class: 'field' }, el('label', { text: 'Note' }), el('div', { class: 'v', text: e.note })) : null,
      el('p', { class: 'muted', text: 'Modified: ' + new Date(e.updated).toLocaleString() })),
    el('button', { class: 'wide', text: 'Edit', onclick: () => editScreen(id) }),
    el('button', {
      class: 'wide danger', text: 'Delete', onclick: async () => {
        const ok = await confirmBox('Delete «' + e.title + '»?');
        if (!ok) return;
        const before = S.vault.entries;
        S.vault.entries = before.filter((x) => x.id !== id);
        if (await save()) { toast('Deleted'); listScreen(); } else S.vault.entries = before;
      },
    }));
}

function confirmBox(text) {
  return new Promise((resolve) => {
    if (tg && tg.showConfirm && tg.isVersionAtLeast && tg.isVersionAtLeast('6.2')) tg.showConfirm(text, resolve);
    else resolve(window.confirm(text));
  });
}

function editScreen(id) {
  const e = id ? S.vault.entries.find((x) => x.id === id) : null;
  const title = el('input', { placeholder: 'e.g. Gmail', value: e ? e.title : '' });
  const login = el('input', { placeholder: 'login or email', autocomplete: 'off', value: e ? e.login || '' : '' });
  const pass = el('input', { type: 'text', autocomplete: 'off', value: e ? e.password || '' : '' });
  const url = el('input', { placeholder: 'https://…', value: e ? e.url || '' : '' });
  const note = el('textarea', {}); note.value = e ? e.note || '' : '';
  const err = el('div', { class: 'err' });
  const saveBtn = el('button', { class: 'wide', text: 'Save' });
  saveBtn.onclick = async () => {
    if (!title.value.trim()) { err.textContent = 'Enter a name.'; return; }
    saveBtn.disabled = true;
    const item = {
      id: e ? e.id : crypto.randomUUID(), title: title.value.trim(), login: login.value.trim(),
      password: pass.value, url: url.value.trim(), note: note.value, updated: Date.now(),
    };
    const before = S.vault.entries;
    S.vault.entries = e ? before.map((x) => x.id === e.id ? item : x) : [...before, item];
    if (await save()) { haptic('success'); toast('Saved to Telegram'); viewScreen(item.id); }
    else { S.vault.entries = before; saveBtn.disabled = false; }
  };
  const pm = meter(pass);
  render(
    el('button', { class: 'ghost', text: '← Cancel', onclick: () => (e ? viewScreen(e.id) : listScreen()) }),
    el('div', { class: 'card' }, el('h2', { text: e ? 'Edit' : 'New entry' }),
      el('label', { text: 'Name' }), title,
      el('label', { text: 'Login' }), login,
      el('label', { text: 'Password' }),
      el('div', { class: 'row' }, pass, el('button', {
        class: 'small', text: '🎲', title: 'Generate',
        onclick: () => { pass.value = genPassword(); pass.dispatchEvent(new Event('input')); },
      })), pm,
      el('label', { text: 'Website' }), url,
      el('label', { text: 'Note' }), note, err, saveBtn));
  pass.dispatchEvent(new Event('input'));
  title.focus();
}

function settingsScreen() {
  const p1 = el('input', { type: 'password', autocomplete: 'new-password', placeholder: 'New master password' });
  const p2 = el('input', { type: 'password', autocomplete: 'new-password', placeholder: 'Once more' });
  const err = el('div', { class: 'err' });
  const label = 'Change master password';
  const change = el('button', { class: 'wide', text: label });
  change.onclick = async () => {
    err.textContent = '';
    if (p1.value.length < 10) { err.textContent = 'Use at least 10 characters.'; return; }
    if (p1.value !== p2.value) { err.textContent = 'Passwords do not match.'; return; }
    change.disabled = true; change.textContent = 'Encrypting…';
    const old = { key: S.key, salt: S.salt };
    S.salt = crypto.getRandomValues(new Uint8Array(16));
    S.key = await deriveKey(p1.value, S.salt);
    if (await save()) { haptic('success'); toast('Master password changed'); listScreen(); }
    else { Object.assign(S, old); change.disabled = false; change.textContent = label; }
  };
  const backup = el('button', { class: 'wide', text: '📤 Send a backup copy to the bot chat' });
  backup.onclick = async () => {
    backup.disabled = true;
    const r = await api('POST', 'backup');
    toast(r.status === 200 ? 'Backup sent to the bot chat' : 'Could not send: ' + errText(r));
    backup.disabled = false;
  };
  render(
    el('button', { class: 'ghost', text: '← Back', onclick: () => listScreen() }),
    el('div', { class: 'card' }, el('h2', { text: 'Settings' }),
      el('p', { class: 'muted', text: 'Entries: ' + S.vault.entries.length + '. Version: ' + S.version + '.' }),
      el('p', { class: 'muted', text: 'The encrypted vault is stored in Telegram — the pinned «vault.json» message ' +
        'in your chat with the bot. Do not delete or unpin it. The server keeps no copy on disk.' }),
      backup),
    el('div', { class: 'card' }, el('h2', { text: label }),
      el('label', { text: 'New password' }), p1, meter(p1), el('label', { text: 'Repeat' }), p2, err, change));
}

start().catch((e) => message('⚠️', 'Error: ' + e.message, true));
