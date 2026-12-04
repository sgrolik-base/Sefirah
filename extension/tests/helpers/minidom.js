// Tiny read-only DOM for node tests of the page-context adapters (no dependencies, synthetic fixtures only).
// Supports what the adapters use: querySelectorAll/querySelector/closest/matches with tag, #id, .class,
// [attr], [attr="v"], [attr^="v"], [attr*="v"], descendant combinator and comma lists; textContent; getAttribute.
// Every click()/dispatchEvent()/focus() is recorded so tests can prove the adapters never trigger anything.
'use strict';

const VOID = new Set(['area', 'base', 'br', 'col', 'embed', 'hr', 'img', 'input', 'link', 'meta', 'source', 'track', 'wbr']);

class Node {
  constructor(doc) { this.ownerDocument = doc; this.parentNode = null; this.childNodes = []; }
  get textContent() { return this.childNodes.map((c) => c.textContent).join(''); }
}

class Text extends Node {
  constructor(doc, text) { super(doc); this.text = text; this.nodeType = 3; }
  get textContent() { return this.text; }
}

class Element extends Node {
  constructor(doc, tag, attrs) {
    super(doc);
    this.nodeType = 1;
    this.localName = tag;
    this.tagName = tag.toUpperCase();
    this.attrs = attrs;
    // A cross-origin iframe: the browser returns null for contentDocument. Tests may set a same-origin one.
    if (tag === 'iframe') this.contentDocument = null;
  }
  get children() { return this.childNodes.filter((c) => c instanceof Element); }
  getAttribute(name) { return Object.prototype.hasOwnProperty.call(this.attrs, name) ? this.attrs[name] : null; }
  hasAttribute(name) { return Object.prototype.hasOwnProperty.call(this.attrs, name); }
  setAttribute(name, value) { this.attrs[name] = String(value); this.ownerDocument.mutations.push(['setAttribute', name]); }
  matches(selector) { return parseSelectorList(selector).some((complex) => matchComplex(this, complex)); }
  closest(selector) {
    const list = parseSelectorList(selector);
    for (let el = this; el instanceof Element; el = el.parentNode) if (list.some((c) => matchComplex(el, c))) return el;
    return null;
  }
  querySelectorAll(selector) {
    const list = parseSelectorList(selector);
    const out = [];
    const walk = (node) => {
      for (const child of node.children) {
        if (list.some((c) => matchComplex(child, c))) out.push(child);
        walk(child);
      }
    };
    walk(this);
    return out;
  }
  querySelector(selector) { return this.querySelectorAll(selector)[0] || null; }
  click() { this.ownerDocument.interactions.push(['click', this.localName]); }
  focus() { this.ownerDocument.interactions.push(['focus', this.localName]); }
  dispatchEvent(event) { this.ownerDocument.interactions.push(['dispatchEvent', event && event.type]); return true; }
}

class Document extends Element {
  constructor() {
    super(null, '#document', {});
    this.ownerDocument = this;
    this.interactions = [];
    this.mutations = [];
  }
}

function decodeEntities(s) {
  return s.replace(/&(amp|lt|gt|quot|#39|nbsp);/g, (_, e) => ({ amp: '&', lt: '<', gt: '>', quot: '"', '#39': "'", nbsp: ' ' })[e]);
}

/** Parses well-formed synthetic HTML (fixtures are written for this parser, not arbitrary web pages). */
function parseHTML(html) {
  const doc = new Document();
  const stack = [doc];
  const re = /<!--[\s\S]*?-->|<!doctype[^>]*>|<\/([a-zA-Z0-9-]+)\s*>|<([a-zA-Z0-9-]+)((?:\s+[^\s=>/]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s>]+))?)*)\s*(\/?)>|([^<]+)/gi;
  let m;
  while ((m = re.exec(html)) !== null) {
    const top = stack[stack.length - 1];
    if (m[1]) {
      const tag = m[1].toLowerCase();
      for (let i = stack.length - 1; i > 0; i--) if (stack[i].localName === tag) { stack.length = i; break; }
    } else if (m[2]) {
      const tag = m[2].toLowerCase();
      const attrs = {};
      const attrRe = /([^\s=>/]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+)))?/g;
      let a;
      while ((a = attrRe.exec(m[3] || '')) !== null) attrs[a[1].toLowerCase()] = decodeEntities(a[2] ?? a[3] ?? a[4] ?? '');
      const el = new Element(doc, tag, attrs);
      el.parentNode = top;
      top.childNodes.push(el);
      if (!VOID.has(tag) && !m[4]) stack.push(el);
    } else if (m[5]) {
      const t = new Text(doc, decodeEntities(m[5]));
      t.parentNode = top;
      top.childNodes.push(t);
    }
  }
  return doc;
}

function splitTop(s, sepRe) {
  const parts = [];
  let depth = 0; let quote = null; let cur = '';
  for (const ch of s) {
    if (quote) { if (ch === quote) quote = null; cur += ch; continue; }
    if (ch === '"' || ch === "'") { quote = ch; cur += ch; continue; }
    if (ch === '[') depth++;
    if (ch === ']') depth--;
    if (depth === 0 && sepRe.test(ch)) { if (cur.trim()) parts.push(cur.trim()); cur = ''; continue; }
    cur += ch;
  }
  if (cur.trim()) parts.push(cur.trim());
  return parts;
}

function parseCompound(s) {
  const c = { tag: null, ids: [], classes: [], attrs: [] };
  const re = /^([a-zA-Z0-9-]+|\*)|#([\w-]+)|\.([\w-]+)|\[\s*([\w-]+)\s*(?:([\^*]?=)\s*(?:"([^"]*)"|'([^']*)'|([^\]\s]+))\s*(i)?)?\s*\]/g;
  let m; let consumed = 0;
  while ((m = re.exec(s)) !== null) {
    if (m.index !== consumed) throw new Error('unsupported selector: ' + s);
    consumed = re.lastIndex;
    if (m[1]) c.tag = m[1] === '*' ? null : m[1].toLowerCase();
    else if (m[2]) c.ids.push(m[2]);
    else if (m[3]) c.classes.push(m[3]);
    else c.attrs.push({ name: m[4].toLowerCase(), op: m[5] || null, value: m[6] ?? m[7] ?? m[8] ?? '', ci: !!m[9] });
  }
  if (consumed !== s.length) throw new Error('unsupported selector: ' + s);
  return c;
}

function parseSelectorList(selector) {
  return splitTop(selector, /,/).map((complex) => splitTop(complex, /\s/).map(parseCompound));
}

function matchCompound(el, c) {
  if (!(el instanceof Element) || el instanceof Document) return false;
  if (c.tag && el.localName !== c.tag) return false;
  if (c.ids.some((id) => el.getAttribute('id') !== id)) return false;
  const cls = (el.getAttribute('class') || '').split(/\s+/);
  if (c.classes.some((k) => !cls.includes(k))) return false;
  return c.attrs.every(({ name, op, value, ci }) => {
    let v = el.getAttribute(name);
    if (v === null) return false;
    if (!op) return true;
    let want = value;
    if (ci) { v = v.toLowerCase(); want = want.toLowerCase(); }
    if (op === '=') return v === want;
    if (op === '^=') return v.startsWith(want);
    return v.includes(want);
  });
}

function matchComplex(el, compounds) {
  if (!matchCompound(el, compounds[compounds.length - 1])) return false;
  let i = compounds.length - 2;
  for (let anc = el.parentNode; i >= 0 && anc; anc = anc.parentNode) if (matchCompound(anc, compounds[i])) i--;
  return i < 0;
}

module.exports = { parseHTML };
