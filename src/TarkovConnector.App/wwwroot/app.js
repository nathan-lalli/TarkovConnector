'use strict';
const $ = s => document.querySelector(s);
/** Builds an element. All text goes in as text nodes, so names from the API can't inject markup. */
function el(tag, props = {}, ...children) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props)) k in e ? e[k] = v : e.setAttribute(k, v);
  e.append(...children.flat(3).filter(c => c != null && c !== false));
  return e;
}
const rub = n => '₽' + Math.round(n).toLocaleString('en-US');
const money = (n, c) => ({ RUB: '₽', EUR: '€', USD: '$' }[c] ?? c + ' ') + Math.round(n).toLocaleString('en-US');
const mode = $('#mode');
let tab = 'Lookup', shown = null, lookup = { q: '', fir: true, id: null }, taskFilter = 'Active', needFilter = 'Active Open';
let drawing = 0;

async function api(path, body) {
  const r = await fetch(/^(logs\/|live(\?|$)|phone$|scan(\/|\?|$))/.test(path) ? `/api/${path}` : `/api/${mode.value}/${path}`, body === undefined ? {} :
    { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
  if (!r.ok) {
    const text = await r.text();
    let message = text;
    try { message = JSON.parse(text); } catch { /* not JSON, show as is */ }
    throw new Error(typeof message === 'string' && message ? message : `Request failed (${r.status})`);
  }
  return r.status === 204 ? null : r.json();
}
const showNotice = error => { $('#notice').textContent = error ?? (shown?.offline ? 'tarkov.dev could not be reached. Showing saved data.' : ''); };
/** Runs a user action and reports any failure where the user can see it. */
async function act(fn) {
  try { await fn(); showNotice(); } catch (e) { showNotice(e.message); }
}
const itemLabel = i => [el('img', { src: i.iconLink, alt: '', loading: 'lazy' }), el('span', {}, i.name)];
const itemButton = i => el('button', { className: 'item', onclick: () => { lookup.id = i.id; go('Lookup'); } }, itemLabel(i));
const table = (heads, rows) => el('div', { className: 'scroll' }, el('table', {},
  el('thead', {}, el('tr', {}, heads.map(h => el('th', { className: h.startsWith('#') ? 'num' : '', scope: 'col' }, h.replace('#', ''))))),
  el('tbody', {}, rows)));
const cell = (...c) => el('td', {}, ...c), num = (...c) => el('td', { className: 'num' }, ...c);
const tag = t => el('span', { className: 'tag' }, t);
const number = (value, label, save, max) => el('input', { type: 'number', min: 0, ...(max ? { max } : {}), value, ariaLabel: label,
  onchange: e => act(async () => { await save(Math.max(0, Math.trunc(+e.target.value || 0))); await draw(); }) });
const filters = (options, current, pick) => el('div', { className: 'row' }, options.map(([v, text]) =>
  el('button', { ariaPressed: v === current, className: v === current ? 'Sell' : '', onclick: () => { pick(v); act(draw); } }, text)));
const needTags = n => [n.foundInRaid && tag('found in raid'), n.gate !== 'Open' && tag({ Active: 'started', Unknown: "can't tell if unlocked", Locked: 'locked' }[n.gate])];

/** True on the PC itself, false on a phone. */
const onPc = ['localhost', '127.0.0.1'].includes(location.hostname);
let liveVersion = null;
const verdictText = v => v === 'KeepForLater' ? 'Keep for later' : v;
const worth = a => a.sell.best && `${rub(a.sell.best.netRub)} · ${rub(a.sell.perSlot)} per slot`;
function liveContent({ items, around, title, message }) {
  const problem = message && el('div', { className: 'card' }, el('div', { className: 'verdict' }, title), el('p', {}, message));
  if (!items.length) return [problem || el('div', { className: 'card' }, el('div', { className: 'verdict' }, 'Nothing checked yet'),
    el('p', {}, 'Look up an item on any device, or scan one in the game, and the answer shows up here.'))];
  const [{ advice: a, foundInRaid, mode: m, maybe }, ...rest] = items.sort((x, y) => x.order - y.order);
  return [problem, el('div', { className: 'card live ' + (maybe ? 'unsure' : a.verdict) },
      el('div', { className: 'item' }, itemLabel(a.item)),
      maybe && el('div', { className: 'maybe' }, 'Not sure this is the right item. ', maybe.length > 0 && 'It could also be ' + [...new Set(maybe.map(i => i.name))].join(', or ') + '.'),
      el('div', { className: 'verdict ' + a.verdict }, maybe && 'If it is: ', verdictText(a.verdict)),
      el('div', { className: 'summary' }, a.summary), el('div', {}, worth(a), a.sell.best && ` · ${a.sell.best.where}`),
      el('div', { className: 'dim' }, `${foundInRaid ? 'Found in raid' : 'Not found in raid'} · ${m === 'Seasonal' ? m : m === 'Pvp' ? 'PvP' : 'PvE'}`)),
    around?.length > 0 && [el('h2', {}, 'In the same place'), table(['Item', 'Verdict', '#Per slot'], around.map(({ advice: r, count }) => el('tr', {},
      cell(el('div', { className: 'item' }, itemLabel(r.item), count > 1 && tag('×' + count))),
      cell(el('span', { className: r.verdict }, verdictText(r.verdict)), r.needs.length > 0 && el('div', { className: 'dim' }, r.summary)), num(r.sell.best ? rub(r.sell.perSlot) : ''))))],
    rest.length > 0 && [el('h2', {}, 'Before that'), table(['Item', 'Verdict', '#Worth'], rest.map(({ advice: r }) => el('tr', {},
      cell(el('div', { className: 'item' }, itemLabel(r.item))), cell(el('span', { className: r.verdict }, verdictText(r.verdict))),
      num(r.sell.best ? rub(r.sell.best.netRub) : '')))) ]].flat();
}
async function pollLive() {
  if (tab === 'Live' && !document.hidden) {
    try {
      const live = await api('live?seen=' + encodeURIComponent(liveVersion ?? ''));
      if (live && tab === 'Live') { liveVersion = live.version; $('#live').replaceChildren(...liveContent(live).filter(Boolean)); }
      $('#live')?.classList.remove('lost');
    } catch { $('#live')?.classList.add('lost'); }
  }
  setTimeout(pollLive, 1000);
}

const amount = c => c.foundInRaid + c.other;
const typing = () => !!document.activeElement?.matches('input:not([type=checkbox]),select');
const lists = { 'Hand-ins': 'hand-ins', Sell: 'sell' };
let listVersion = '';
async function loadList(name) {
  const list = await api(lists[name]);
  listVersion = list.version;
  return list;
}
/** Takes the listed items out of the stash. */
const take = (path, rows) => act(async () => {
  try { await api(path, { items: Object.fromEntries(rows.map(r => [r.item.id, r.count])) }); } finally { await draw(); }
});
/** What both lists start with: an unfinished stash scan, and the item checked last. */
function listTop({ last, unsavedPages }, { hasStash }) {
  const a = last?.advice, own = a?.owned;
  const add = () => act(async () => { await api('stash/' + a.item.id, { foundInRaid: own.foundInRaid + (last.foundInRaid ? 1 : 0), other: own.other + (last.foundInRaid ? 0 : 1) }); await draw(); });
  return [unsavedPages > 0 && el('div', { className: 'card row' }, `A stash scan of ${unsavedPages} page${unsavedPages > 1 ? 's' : ''} isn't saved yet, so this list doesn't use it.`, onPc && el('button', { onclick: () => go('Stash') }, 'Check and save it')),
    !hasStash && el('p', {}, 'Your stash list is empty. Scan your stash first, from the Stash tab.'),
    a && el('div', { className: 'card row' }, el('span', { className: 'dim' }, 'Last checked'), el('div', { className: 'item' }, itemLabel(a.item)),
      last.unsure ? el('span', {}, 'Not sure this is the right item.') : el('span', { className: a.verdict }, a.summary),
      el('span', { className: 'dim' }, `${amount(own)} in your stash list`), el('button', { onclick: add }, 'Add 1 to stash'))];
}
/** Redraws the open list after a scan, a saved stash or new prices. */
async function pollLists() {
  if (lists[tab] && listVersion && !document.hidden && !typing()) {
    try { if (await api(`${lists[tab]}?seen=${encodeURIComponent(listVersion)}`)) await draw(); } catch { /* The app was closed; the next action will say so. */ }
  }
  setTimeout(pollLists, 1500);
}

const views = {
  async Live() {
    const live = await api('live');
    liveVersion = live.version;
    return [onPc && !window.opener && el('div', { className: 'row' }, el('button', { onclick: () => window.open('/#Live', 'live', 'popup,width=520,height=760') }, 'Open in its own window')),
      el('div', { id: 'live' }, ...liveContent(live).filter(Boolean))];
  },
  async Lookup() {
    const results = el('div'), detail = el('div');
    let latest = 0;
    const search = () => act(async () => {
      const turn = ++latest, found = lookup.q.trim() ? await api('search?q=' + encodeURIComponent(lookup.q)) : [];
      if (turn !== latest) return;
      results.replaceChildren(...found.map(i => el('button', { className: 'item', onclick: () => { lookup.id = i.id; act(async () => { await show(); await announce(); }); } }, itemLabel(i))));
      if (lookup.q.trim() && !found.length) results.append(el('p', { className: 'dim' }, 'No items match.'));
    });
    const announce = () => api('live/' + lookup.id, { foundInRaid: lookup.fir });
    const show = async () => {
      const a = await api(`items/${lookup.id}?fir=${lookup.fir}`);
      results.replaceChildren();
      const own = { ...a.owned }, saveOwn = async () => { await api('stash/' + a.item.id, { foundInRaid: own.foundInRaid, other: own.other }); };
      detail.replaceChildren(el('div', { className: 'card' },
        el('div', { className: 'item' }, itemLabel(a.item), tag(a.item.slots === 1 ? '1 slot' : a.item.slots + ' slots')),
        el('div', { className: 'verdict ' + a.verdict }, a.verdict === 'KeepForLater' ? 'Keep for later' : a.verdict),
        el('div', {}, a.summary, a.sell.best && ` · worth ${rub(a.sell.best.netRub)} (${rub(a.sell.perSlot)} per slot)`),
        el('div', { className: 'row' }, 'In stash:',
          el('label', {}, 'found in raid ', number(own.foundInRaid, 'Found in raid count', v => { own.foundInRaid = v; return saveOwn(); })),
          el('label', {}, 'other ', number(own.other, 'Other count', v => { own.other = v; return saveOwn(); }))),
        a.needs.length > 0 && [el('h2', {}, 'Needed for'), table(['Source', 'What', '#Missing', ''], a.needs.map(n => el('tr', {},
          cell(n.source), cell(n.detail, n.alternatives > 1 && el('span', { className: 'dim' }, ` (any of ${n.alternatives} items)`)),
          num(`${n.missing} of ${n.count}`), cell(needTags(n)))))],
        el('h2', {}, 'Where to sell'),
        a.sell.options.length ? table(['Where', '#You get', '#Fee', ''], a.sell.options.map(o => el('tr', { className: o.unavailable ? 'dim' : '' },
          cell(o.where), num(rub(o.netRub), o.currency !== 'RUB' && ` (lists at ${money(o.price, o.currency)})`), num(o.feeRub ? rub(o.feeRub) : ''),
          cell(o.unavailable && tag(o.unavailable), o.stale && tag('price over a day old'))))) : el('p', { className: 'dim' }, 'Nobody buys this.')));
    };
    const input = el('input', { type: 'search', placeholder: 'Search for an item', ariaLabel: 'Search for an item', value: lookup.q,
      oninput: e => { lookup.q = e.target.value; search(); } });
    if (lookup.id) await show().catch(() => { lookup.id = null; });
    setTimeout(() => input.focus());
    return [input, el('label', { className: 'row' }, el('input', { type: 'checkbox', checked: lookup.fir,
      onchange: e => { lookup.fir = e.target.checked; if (lookup.id) act(async () => { await show(); await announce(); }); } }), 'This one is found in raid'), results, detail];
  },
  async Needed() {
    const needs = (await api('needs')).filter(n => needFilter.includes(n.gate));
    return [filters([['Active Open', 'Needed now'], ['Unknown', 'Maybe now'], ['Locked', 'Needed later']], needFilter, v => needFilter = v),
      table(['Item', 'For', '#Missing', ''], needs.map(n => el('tr', {},
        cell(n.items.length ? itemButton(n.items[0]) : 'Unknown item', n.alternatives > 1 && el('span', { className: 'dim' }, `or ${n.alternatives - 1} other${n.alternatives > 2 ? 's' : ''}`)),
        cell(n.source, el('div', { className: 'dim' }, n.detail)), num(`${n.missing} of ${n.count}`), cell(needTags(n)))))];
  },
  async 'Hand-ins'() {
    const { list, ...top } = await loadList('Hand-ins'), rows = list.rows;
    const what = r => cell(el('strong', {}, r.need.source), ' ', el('span', { className: 'dim' }, r.trader), ' ', needTags(r.need), r.need.gate === 'Open' && tag('accept it first'), el('div', { className: 'dim' }, r.need.detail));
    const have = r => cell(r.held.map(h => el('div', { className: 'row tight' }, itemButton(h.item), amount(h.count) > 1 && tag('×' + amount(h.count)))));
    const got = r => num(`${r.need.count - r.need.missing} of ${r.need.count}`);
    const lit = r => ({ className: (r.held.length ? r.held.map(h => h.item) : r.need.items).some(i => i.id === top.last?.advice.item.id) ? 'last' : '' });
    const ready = rows.filter(r => r.handIn && r.held.length).sort((a, b) => (a.need.missing > 0) - (b.need.missing > 0));
    const bring = rows.filter(r => !r.handIn && r.held.length), find = rows.filter(r => r.need.missing > 0);
    return [...listTop(top, list),
      el('h2', {}, 'Hand in now'), ready.length ? table(['Task', 'From your stash', '#You have', ''], ready.map(r => el('tr', lit(r), what(r), have(r), got(r),
        cell(el('button', { onclick: () => take('hand-ins/' + r.objectiveId, r.held) }, 'Handed in'))))) : el('p', { className: 'dim' }, 'Nothing in your stash can be handed in right now.'),
      bring.length > 0 && [el('h2', {}, 'Take into raid'), table(['Task', 'From your stash', '#You have'], bring.map(r => el('tr', lit(r), what(r), have(r), got(r))))],
      find.length > 0 && [el('h2', {}, 'Still to find'), table(['Task', 'Item', '#Missing'], find.map(r => el('tr', lit(r), what(r),
        cell(r.need.items.length ? itemButton(r.need.items[0]) : 'Unknown item', r.need.alternatives > 1 && el('span', { className: 'dim' }, `or ${r.need.alternatives - 1} other${r.need.alternatives > 2 ? 's' : ''}`)), num(r.need.missing))))]].flat();
  },
  async Sell() {
    const { list, ...top } = await loadList('Sell');
    const names = { Loot: 'Loot', WeaponParts: 'Weapon parts and magazines', Weapons: 'Weapons', Gear: 'Armor and gear', Ammo: 'Ammo and grenades', MedsAndFood: 'Medicine and food', Keys: 'Keys', Cases: 'Cases' };
    const setItem = (i, sell) => act(async () => { await api('sell/items/' + i.id, { sell }); await draw(); });
    return [...listTop(top, list),
      el('p', {}, `Selling everything below brings in about ${rub(list.groups.reduce((n, g) => n + g.total, 0))}. Items your tasks and hideout need are left out.`),
      el('div', { className: 'row' }, list.kinds.filter(k => k.items || k.selling).map(k => el('label', {}, el('input', { type: 'checkbox', checked: k.selling,
        onchange: e => act(async () => { await api('sell/kinds/' + k.kind, { sell: e.target.checked }); await draw(); }) }), ` ${names[k.kind]} `, el('span', { className: 'dim' }, rub(k.total))))),
      ...list.groups.flatMap(g => [el('div', { className: 'row' }, el('h2', {}, `${g.where} · ${rub(g.total)}`), el('button', { onclick: () => take('sold', g.rows) }, 'Sold all of these')),
        table(['Item', '#Sell', '#Each', '#Total', ''], g.rows.map(r => el('tr', { className: r.item.id === top.last?.advice.item.id ? 'last' : '' },
          cell(itemButton(r.item)), num(amount(r.count).toLocaleString('en-US')),
          num(rub(r.best.netRub), r.best.feeRub > 0 && el('div', { className: 'dim' }, `list at ${money(r.best.price, r.best.currency)}`)), num(rub(r.total)),
          cell(el('div', { className: 'row tight' }, el('button', { onclick: () => take('sold', [r]) }, 'Sold'), el('button', { onclick: () => setItem(r.item, false) }, 'Always keep'), r.best.stale && tag('price over a day old'))))))]),
      ...list.unsellable.length ? [el('h2', {}, 'No trader takes these'), table(['Item', '#Spare'], list.unsellable.map(u => el('tr', {}, cell(itemButton(u.item)), num(u.count))))] : [],
      list.kept.length > 0 && el('details', {}, el('summary', {}, `Always kept (${list.kept.length})`), list.kept.map(i => el('div', { className: 'row tight' }, itemButton(i), el('button', { onclick: () => setItem(i, true) }, 'Allow selling'))))];
  },
  async Stash() {
    const rows = await api('stash'), scan = onPc ? await stashScanSection() : [];
    if (!rows.length) return [...scan, el('p', {}, 'Your stash list is empty. Scan it, or look up an item and enter how many you have.')];
    const total = rows.reduce((s, r) => s + r.spareValue, 0);
    return [...scan, el('p', {}, `Spare items are worth ${rub(total)}.`), table(['Item', '#Found in raid', '#Other', '#Set aside', '#Spare', 'Sell spares to', '#Total'], rows.map(r => {
      const save = c => api('stash/' + r.item.id, { foundInRaid: r.owned.foundInRaid, other: r.owned.other, ...c });
      return el('tr', {}, cell(itemButton(r.item)), num(number(r.owned.foundInRaid, r.item.name + ' found in raid', v => save({ foundInRaid: v }))),
        num(number(r.owned.other, r.item.name + ' other', v => save({ other: v }))), num(r.reserved.foundInRaid + r.reserved.other), num(r.spare),
        cell(r.spare ? r.best ? r.best.where : 'Nobody buys this' : 'Keep all'), num(r.spare ? rub(r.spareValue) : ''));
    }))];
  },
  async Tasks() {
    const all = await api('tasks');
    const set = (t, status) => act(async () => { await api('tasks/' + t.id, { status }); await draw(); });
    const count = s => all.filter(t => t.status === s).length;
    return [filters([['Active', 'Started'], ['Open', 'Available'], ['Unknown', "Can't tell"], ['Locked', 'Locked'], ['Complete', 'Complete'], ['Failed', 'Failed']].map(([s, text]) => [s, `${text} (${count(s)})`]), taskFilter, v => taskFilter = v),
      el('p', { className: 'dim' }, 'Mark the tasks you have started. Starting or completing a task also completes everything required before it. "Can\'t tell" tasks have an unlock condition the game data doesn\'t explain.'),
      table(['Task', 'Trader', '#Level', 'Hand-ins', ''], all.filter(t => t.status === taskFilter).map(t => el('tr', {},
        cell(t.name, ' ', t.kappa && tag('Kappa')), cell(t.traderName), num(t.minPlayerLevel),
        cell(t.objectives.map(o => el('div', {}, number(o.done, o.description, v => api('objectives/' + o.id, { done: Math.min(v, o.count) }), o.count), ` of ${o.count} · ${o.description}`))),
        cell(el('div', { className: 'row' }, t.status === 'Complete' || t.status === 'Failed' ? el('button', { onclick: () => set(t, 'Open') }, 'Reopen')
          : [t.status === 'Active' ? el('button', { onclick: () => set(t, 'Open') }, 'Not started') : el('button', { onclick: () => set(t, 'Active') }, 'Started'),
            el('button', { onclick: () => set(t, 'Complete') }, 'Complete'), el('button', { onclick: () => set(t, 'Failed') }, 'Failed')])))))];
  },
  async Story() {
    const put = (path, body) => act(async () => { try { await api('story/' + path, body); } finally { await draw(); } });
    const uses = { giveItem: 'hand in', useItem: 'bring', key: 'key' };
    const step = s => el('div', { className: 'step' + (s.optional ? ' dim' : ''), style: `margin-left:${s.depth * 26}px` },
      el('label', {}, el('input', { type: 'checkbox', checked: s.done, onchange: e => put('steps/' + s.id, { done: e.target.checked, through: false }) }), ' ', s.optional && 'Optional: ', s.text),
      s.need?.item && !s.done && el('div', { className: 'row tight' }, itemButton(s.need.item), s.need.alternatives > 1 && el('span', { className: 'dim' }, `or ${s.need.alternatives - 1} other${s.need.alternatives > 2 ? 's' : ''}`),
        tag(uses[s.need.type]), s.need.foundInRaid && tag('found in raid'), el('span', { className: s.need.owned >= s.need.count - s.need.handedIn ? 'Keep' : 'dim' }, `you have ${s.need.owned.toLocaleString('en-US')} of ${s.need.count - s.need.handedIn}`),
        s.need.type === 'giveItem' && s.need.count > 1 && el('label', {}, 'handed in ', number(s.need.handedIn, s.text + ': handed in', v => api('objectives/' + s.id, { done: Math.min(v, s.need.count) }), s.need.count))),
      !s.done && !s.optional && el('button', { className: 'small', title: 'Mark this and everything before it as done', onclick: () => put('steps/' + s.id, { done: true, through: true }) }, 'Done up to here'));
    return [el('p', { className: 'dim' }, "The game's logs don't mention the story, so tick off your steps here. Items for chapters you haven't finished are kept out of the Sell list. The steps contain spoilers."),
      ...(await api('story')).map(c => el('details', { className: 'card', open: storyOpen.has(c.id), ontoggle: e => { if (e.target.open) storyOpen.add(c.id); else storyOpen.delete(c.id); } },
        el('summary', {}, el('strong', {}, c.name), ' ', el('span', { className: { Finished: 'Keep', Started: 'Sell' }[c.status] ?? 'dim' }, { Finished: 'Finished', Started: `${c.done} of ${c.total}`, NotStarted: 'Not started' }[c.status]),
          c.status === 'Started' && c.next && el('div', { className: 'dim' }, `Next: ${c.next}`)),
        el('p', {}, el('strong', {}, 'How it starts: '), c.start, ' ', el('a', { href: c.wiki, target: '_blank', rel: 'noopener noreferrer' }, 'Guide on the wiki')),
        el('div', { className: 'row' }, c.status !== 'Started' && el('button', { onclick: () => put('chapters/' + c.id, { status: 'Started' }) }, c.status === 'Finished' ? 'Not finished yet' : 'I have started this'),
          c.status !== 'Finished' && el('button', { onclick: () => put('chapters/' + c.id, { status: 'Finished' }) }, 'I have finished this'),
          c.status !== 'NotStarted' && el('button', { onclick: () => { if (confirm(`Clear everything you ticked in ${c.name}?`)) put('chapters/' + c.id, { status: 'NotStarted' }); } }, 'Start over')),
        c.status !== 'Finished' && c.parts.map(p => [p.title && el('h3', {}, p.title),
          p.conditional && el('label', { className: 'row' }, el('input', { type: 'checkbox', checked: p.chosen, onchange: e => put('paths/' + p.id, { chosen: e.target.checked }) }), 'This applies to me'),
          p.chosen && p.steps.map(step)]))),
      el('p', { className: 'dim' }, 'Story steps are adapted from the ', el('a', { href: 'https://escapefromtarkov.fandom.com/wiki/Story_chapters', target: '_blank', rel: 'noopener noreferrer' }, 'Escape from Tarkov Wiki'), ' (CC BY-NC-SA).')];
  },
  async Hideout() {
    return [table(['Station', 'Your level'], (await api('hideout')).map(s => el('tr', {}, cell(s.name),
      cell(el('select', { ariaLabel: s.name + ' level', onchange: e => act(() => api('hideout/' + s.id, { level: +e.target.value })) },
        Array.from({ length: s.maxLevel + 1 }, (_, i) => el('option', { value: i, selected: i === s.level }, i ? `Level ${i}` : 'Not built')))))))];
  },
  async Settings() {
    const { settings: s, traders } = shown, logs = [...onPc ? [...await scanSection(), ...await overlaySection(), ...await phoneSection()] : [], ...await logSection()];
    const save = change => act(async () => { Object.assign(s, change); try { await api('settings', s); } finally { await overview(); } });
    const check = (key, text) => el('label', {}, text, el('input', { type: 'checkbox', checked: s[key], onchange: e => save({ [key]: e.target.checked }) }));
    return [el('div', { className: 'form' },
      el('label', {}, 'Player level', el('input', { type: 'number', min: 1, max: 79, value: s.level, onchange: e => save({ level: Math.trunc(+e.target.value) }) })),
      el('label', {}, 'Faction', el('select', { onchange: e => save({ faction: e.target.value || null }) },
        [['', 'Show both'], ['USEC', 'USEC'], ['BEAR', 'BEAR']].map(([v, t]) => el('option', { value: v, selected: v === (s.faction ?? '') }, t)))),
      el('label', {}, 'Leave loot worth less than this per slot (₽)', el('input', { type: 'number', min: 0, step: 1000, value: s.minValuePerSlot, onchange: e => save({ minValuePerSlot: Math.trunc(+e.target.value) }) })),
      check('fleaOpen', 'I can sell on the flea market'),
      mode.value === 'Seasonal' && check('refsBuilders', "I picked the Ref's Builders perk (hideout costs GP coins and medals)")),
      el('h2', {}, 'Trader loyalty levels'), el('div', { className: 'form' }, traders.map(t => el('label', {}, t.name,
        el('select', { onchange: e => act(async () => { try { await api('traders/' + t.id, { level: +e.target.value }); } finally { await overview(); } }) },
          Array.from({ length: t.maxLevel }, (_, i) => el('option', { value: i + 1, selected: i + 1 === t.level }, `Level ${i + 1}`)))))), ...logs];
  },
};

const storyOpen = new Set();
let stashRevision = null, keepUnscanned = false;
async function stashScanSection() {
  const [key, s] = await Promise.all([api('scan'), api('scan/stash')]);
  stashRevision = s.revision;
  const on = key.enabled && key.mode === mode.value, change = (path, body) => act(async () => { await api('scan/stash/' + path, body); await draw(); });
  const steps = el('details', { open: !s.pages }, el('summary', {}, 'Fill this from the game'),
    !on && el('p', { className: 'Sell' }, 'First turn on scanning for this mode in Settings.'),
    el('ol', {}, ['In the game, open your stash and click Search. Leave the name empty, and have it include items inside containers.',
      `Rest the mouse on the page arrows at the bottom and press ${key.key}. The Live tab says when the page is read.`,
      `Click to the next page and press ${key.key} again, until the last page.`, 'Come back here, check the result and save.'].map(t => el('li', {}, t))));
  if (!s.pages) return [steps];
  if (s.mode !== mode.value) return [steps, el('p', { className: 'Sell' }, 'There is an unsaved scan for another mode. Switch to that mode to finish it.')];
  const ask = q => {
    const found = el('div', { className: 'row' });
    let turn = 0;
    const pick = i => el('button', { className: 'item', onclick: () => change('answer', { key: q.key, itemId: i.id }) }, itemLabel(i));
    return el('div', { className: 'card question' }, el('div', { className: 'row' }, q.pictures.map(p => el('img', { src: p, alt: 'Picture from the game' }))), el('div', { className: 'answers' },
      q.tiles > 1 && el('div', {}, `Your answer applies to all ${q.tiles}.`), el('div', { className: 'row' }, q.candidates.map(pick)),
      el('div', { className: 'row' }, el('input', { type: 'search', placeholder: 'Something else', ariaLabel: 'Search for the right item', oninput: e => act(async () => {
        const mine = ++turn, items = e.target.value.trim() ? await api('search?q=' + encodeURIComponent(e.target.value)) : [];
        if (mine === turn) found.replaceChildren(...items.slice(0, 8).map(pick));
      }) }), el('button', { onclick: () => change('answer', { key: q.key, itemId: null }) }, 'Leave it out')), found));
  };
  const open = s.unsure.length + s.unreadCounts.length, total = s.items.reduce((n, i) => n + i.count.foundInRaid + i.count.other, 0);
  return [steps, el('h2', {}, `Scanned ${s.pages} page${s.pages > 1 ? 's' : ''}`),
    el('p', {}, `${total.toLocaleString('en-US')} items of ${s.items.length} kinds. Check that the number of pages matches the game.`),
    s.unsure.length > 0 && el('h3', {}, 'What are these?'), ...s.unsure.map(ask),
    s.unreadCounts.length > 0 && el('h3', {}, 'How many are in these stacks?'),
    ...s.unreadCounts.map(q => { const n = el('input', { type: 'number', min: 0, ariaLabel: q.item.name + ' count' });
      return el('div', { className: 'card ask' }, el('img', { src: q.picture, alt: 'Picture from the game' }), el('div', { className: 'row' }, q.item.name, n,
        el('button', { onclick: () => n.value !== '' && change('count', { id: q.id, count: Math.trunc(+n.value) }) }, 'Set'))); }),
    el('details', {}, el('summary', {}, 'Everything found'), table(['Item', '#Found in raid', '#Other'], s.items.map(i => el('tr', {},
      cell(itemButton(i.item)), num(i.count.foundInRaid || ''), num(i.count.other || ''))))),
    el('label', { className: 'row' }, el('input', { type: 'checkbox', checked: keepUnscanned, onchange: e => { keepUnscanned = e.target.checked; } }), "Keep items in my list that weren't in this scan"),
    open > 0 && el('p', { className: 'dim' }, 'Anything you haven\'t answered above is left out.'),
    el('div', { className: 'row' }, el('button', { onclick: () => change('save', { revision: s.revision, replaceAll: !keepUnscanned }) }, 'Save as my stash'),
      el('button', { onclick: () => change('clear', {}) }, 'Discard this scan')), el('h2', {}, 'Your stash')].filter(Boolean);
}
/** Shows newly scanned pages, unless that would interrupt typing. */
async function pollStash() {
  if (tab === 'Stash' && onPc && !document.hidden && stashRevision !== null && !typing()) {
    try { if (await api('scan/stash?seen=' + stashRevision)) await draw(); } catch { /* The app was closed; the next action will say so. */ }
  }
  setTimeout(pollStash, 1500);
}
async function scanSection() {
  const scan = await api('scan'), here = scan.enabled && scan.mode === mode.value;
  const set = change => act(async () => { try { await api('scan', { enabled: here, mode: mode.value, key: scan.key, ...change }); } finally { await draw(); } });
  const state = el('div', { className: scan.problem ? 'Sell' : 'dim' }, scan.problem ?? scan.progress);
  if (scan.progress) setTimeout(async function refresh() {
    if (!state.isConnected) return;
    try { const s = await api('scan'); if (!s.progress) return void await draw(); state.textContent = s.progress; } catch { /* try again */ }
    setTimeout(refresh, 1000);
  }, 1000);
  return [el('h2', {}, 'Scan items in the game'), el('div', { className: 'form' },
    el('label', {}, `Scan with a key while playing ${mode.value === 'Seasonal' ? 'Seasonal' : mode.value === 'Pvp' ? 'PvP' : 'PvE'}`, el('input', { type: 'checkbox', checked: here, onchange: e => set({ enabled: e.target.checked }) })),
    el('label', {}, 'Key', el('select', { onchange: e => set({ key: e.target.value }) }, scan.keys.map(k => el('option', { value: k, selected: k === scan.key }, k)))),
    el('div', {}, 'Point at an item in your stash or a container and press the key. The answer shows in the Live tab. The game must run in borderless mode. While this is on, no other program receives the key.'),
    here && (scan.problem || scan.progress ? state : el('div', { className: 'Keep' }, `Ready. ${scan.itemCount.toLocaleString('en-US')} items can be recognised.`)))];
}
async function overlaySection() {
  const o = await api('scan/overlay');
  const set = change => act(async () => { try { await api('scan/overlay', { enabled: o.enabled, corner: o.corner, seconds: o.seconds, ...change }); } finally { await draw(); } });
  return [el('h2', {}, 'Overlay in the game'), el('div', { className: 'form' },
    el('label', {}, 'Show scan answers on top of the game', el('input', { type: 'checkbox', checked: o.enabled, onchange: e => set({ enabled: e.target.checked }) })),
    o.enabled && [el('label', {}, 'Corner', el('select', { onchange: e => set({ corner: e.target.value }) },
      [['TopLeft', 'Top left'], ['TopRight', 'Top right'], ['BottomLeft', 'Bottom left'], ['BottomRight', 'Bottom right']].map(([v, t]) => el('option', { value: v, selected: v === o.corner }, t)))),
    el('label', {}, 'Seconds to show an answer', el('input', { type: 'number', min: 2, max: 30, value: o.seconds, onchange: e => set({ seconds: Math.trunc(+e.target.value) }) })),
    el('div', { className: 'row' }, el('button', { onclick: () => act(async () => { await api('scan/overlay/example', {}); setTimeout(() => act(async () => { const p = (await api('scan/overlay')).problem; if (p) throw Error(p); }), 500); }) }, 'Show an example')),
    o.problem && el('div', { className: 'Sell' }, o.problem)],
    el('div', {}, 'Clicks go through it to the game, and it moves to the other side if it would cover the item you scanned. The game must run in borderless mode. When this is off, nothing is drawn on your screen.'))];
}
async function phoneSection() {
  const phone = await api('phone');
  const set = change => act(async () => { await api('phone', { enabled: phone.enabled, newKey: false, ...change }); await draw(); });
  return [el('h2', {}, 'Phone and other devices'), el('div', { className: 'form' },
    el('label', {}, 'Let devices on my home network connect', el('input', { type: 'checkbox', checked: phone.enabled, onchange: e => set({ enabled: e.target.checked }) })),
    phone.enabled && [el('div', {}, "Scan this with your phone's camera while it is on the same network. If Windows asks, allow access on private networks."),
      !phone.links.length && el('div', { className: 'Sell' }, 'This PC is not connected to a network with a router.'),
      phone.links.map(l => el('figure', {}, el('img', { src: l.qrCode, alt: 'QR code to connect a phone', width: 220 }), el('figcaption', { className: 'dim' }, l.network))),
      el('div', {}, 'Anyone who scans this can see and change your progress here. It is not your game account.'),
      el('div', { className: 'row' }, el('button', { onclick: () => set({ newKey: true }) }, 'Disconnect all devices and make a new code'))])];
}
async function logSection() {
  const status = await api('logs/status');
  const folder = el('input', { type: 'text', value: status.customFolder ?? '', placeholder: 'Found automatically', size: 44 });
  const since = el('input', { type: 'date' }), clear = el('input', { type: 'checkbox' }), result = el('div');
  const preview = () => act(async () => {
    const p = await api(`logs/preview/${mode.value}` + (since.value ? `?since=${since.value}` : ''));
    clear.checked = p.newCharacter;
    if (!p.characterSeen) return result.replaceChildren(el('p', {}, 'The logs have no character for this mode.'));
    result.replaceChildren(
      el('p', {}, `Found ${p.summary.finished} finished, ${p.summary.started} started and ${p.summary.failed} failed tasks`
        + (p.first ? ` from ${new Date(p.first).toLocaleDateString()} to ${new Date(p.last).toLocaleDateString()}.` : '.')
        + (p.summary.unrecognised ? ` Skipping ${p.summary.unrecognised} others, such as daily tasks.` : '')),
      p.newCharacter && el('p', {}, 'This is a different character from the one you imported before.'),
      el('label', { className: 'row' }, clear, 'Clear my current task progress first'),
      el('button', { onclick: () => act(async () => {
        await api('logs/import/' + mode.value, { since: since.value || null, clearTasks: clear.checked });
        await draw();
      }) }, 'Import these tasks'));
  });
  return [el('h2', {}, 'Game logs'), el('div', { className: 'form' },
    el('div', {}, status.folder ? `Reading ${status.folder}` : "The game's log folder wasn't found. Enter the game's install folder below.",
      status.tracking.includes(mode.value) && ' · Keeping your tasks up to date automatically'),
    status.problem && el('div', { className: 'Sell' }, status.problem),
    onPc && [el('label', {}, 'Game or log folder', folder),
    el('div', { className: 'row' }, el('button', { onclick: () => act(async () => { await api('logs/folder', { folder: folder.value.trim() || null }); await draw(); }) }, 'Save folder'))],
    el('label', {}, 'Only use logs since (optional)', since),
    el('div', { className: 'row' }, el('button', { disabled: !status.folder, onclick: preview }, `Check logs for ${mode.selectedOptions[0].text}`)), result)];
}
let logRevision = null;
/** Shows log updates as they happen, without redrawing under someone who is typing. */
async function pollLogs() {
  try {
    const s = await api('logs/status');
    if (logRevision !== null && s.revision !== logRevision) {
      $('#notice').textContent = s.lastUpdate ?? '';
      if (tab !== 'Settings' && tab !== 'Live' && !typing()) await draw();
    }
    logRevision = s.revision;
    if (s.problem) $('#notice').textContent = s.problem;
  } catch { /* The app was closed; the next action will say so. */ }
}
setInterval(pollLogs, 5000);

async function overview() {
  shown = await api('overview');
}
async function draw() {
  const turn = ++drawing;
  const content = await views[tab]();
  if (turn === drawing) $('#view').replaceChildren(...content.filter(Boolean));
}
function go(name) {
  tab = name;
  history.replaceState(null, '', '#' + name);
  $('#tabs').replaceChildren(...Object.keys(views).map(n => el('button', { onclick: () => go(n), ...(n === tab ? { 'aria-current': 'page' } : {}) }, n)));
  act(draw);
}
async function start() {
  $('#view').replaceChildren(el('p', {}, 'Loading game data…'));
  await act(async () => { await overview(); go(tab); });
}
if (location.hash.slice(1) in views) tab = location.hash.slice(1);
try { mode.value = localStorage.getItem('mode') || 'Seasonal'; } catch { /* storage disabled */ }
pollLive();
pollStash();
pollLists();
mode.onchange = () => { try { localStorage.setItem('mode', mode.value); } catch { /* storage disabled */ } start(); };
start();
