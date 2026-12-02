// Spot-checks after the reflow work: spacing under 200% text, focus-ring clipping, live-region layout.
// Usage: node spot-check.mjs [path-to-wwwroot] [screenshot-dir]
import http from "node:http";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { spawn } from "node:child_process";

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const wwwroot = path.resolve(process.argv[2] ?? path.join(scriptDir, "../../src/BookingEngine.Api/wwwroot"));
const shotDir = process.argv[3] ? path.resolve(process.argv[3]) : null;
const chromePath = process.env.CHROME_PATH ?? "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
const longToken = "unbroken-validation-token-".repeat(4) + "end";
const longEmail = "very.long.customer.address+bookings.confirmation.2026@subdomain.example.org";
const mime = { ".html": "text/html", ".css": "text/css", ".js": "text/javascript" };
const longDetail = `The reservation for ${longEmail} between 2026-11-27T14:00:00.0000000+00:00 and 2026-11-27T14:30:00.0000000+00:00 was rejected (${longToken}).`;
let availabilityFailure = false;
let bookingSuccess = false;
// Live slot refresh (state 5). The stub offers 12 half-hour slots, 14:00-20:00 UTC.
//   "booked":   someone reserves 17:00-17:30 on a resource with a 15-minute cleanup buffer, so the server
//               drops 16:30 (its cleanup would collide) and re-aligns everything after 17:45.
//   "expanded": the schedule grows by six slots (two more rows at three columns).
//   "fifteen":  a full 09:00-16:30 style day of 15 slots (five rows at three columns), used by the first-load fold check.
let slotsMode = "initial";
const slotDay = Date.UTC(2026, 10, 27);
const stubSlot = (hour, minute) => {
  const start = new Date(slotDay + (hour * 60 + minute) * 60000);
  return { startTime: start.toISOString(), endTime: new Date(start.getTime() + 30 * 60000).toISOString() };
};
const initialSlots = Array.from({ length: 12 }, (_, i) => stubSlot(14, i * 30));
const liveBooking = stubSlot(17, 0);
const slotsByMode = {
  initial: initialSlots,
  booked: [...initialSlots.slice(0, 5), stubSlot(17, 45), stubSlot(18, 15), stubSlot(18, 45), stubSlot(19, 15)],
  expanded: [...initialSlots, ...Array.from({ length: 6 }, (_, i) => stubSlot(20, i * 30))],
  fifteen: Array.from({ length: 15 }, (_, i) => stubSlot(14, i * 30))
};
const fakeSignalR = `window.signalR = {
  HubConnectionBuilder: class {
    withUrl() { return this; }
    withAutomaticReconnect() { return this; }
    build() {
      const connection = {
        handlers: new Map(),
        on(name, handler) { this.handlers.set(name, handler); },
        onreconnecting(handler) { this.reconnecting = handler; },
        onreconnected(handler) { this.reconnected = handler; },
        onclose(handler) { this.closed = handler; },
        async start() {},
        trigger(name, value) { return this.handlers.get(name)?.(value); }
      };
      window.__fakeHub = connection;
      return connection;
    }
  }
};`;

const server = http.createServer((req, res) => {
  const url = new URL(req.url, "http://localhost");
  if (url.pathname === "/lib/signalr/signalr.min.js") {
    res.writeHead(200, { "Content-Type": "text/javascript" });
    res.end(fakeSignalR);
    return;
  }
  if (url.pathname === "/__test/slots") {
    slotsMode = url.searchParams.get("mode") ?? "initial";
    res.writeHead(204);
    res.end();
    return;
  }
  if (url.pathname === "/__test/reset") {
    availabilityFailure = false;
    bookingSuccess = false;
    slotsMode = "initial";
    res.writeHead(204);
    res.end();
    return;
  }
  if (url.pathname === "/__test/fail-availability") {
    availabilityFailure = true;
    res.writeHead(204);
    res.end();
    return;
  }
  if (url.pathname === "/__test/succeed-booking") {
    bookingSuccess = true;
    res.writeHead(204);
    res.end();
    return;
  }
  if (url.pathname === "/api/availability/slots") {
    if (availabilityFailure) {
      res.writeHead(503, { "Content-Type": "application/problem+json" });
      res.end(JSON.stringify({ detail: longDetail }));
      return;
    }
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ slots: slotsByMode[slotsMode] ?? initialSlots }));
    return;
  }
  if (url.pathname === "/api/bookings") {
    if (bookingSuccess) {
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(JSON.stringify({
        bookingId: "9f2504e0-4f89-41d3-9a0c-0305e82c3301",
        startUtc: "2026-11-27T14:00:00.000Z",
        endUtc: "2026-11-27T14:30:00.000Z"
      }));
      return;
    }
    res.writeHead(400, { "Content-Type": "application/problem+json" });
    res.end(JSON.stringify({
      title: "Validation failed",
      detail: longDetail,
      errors: {
        customerEmail: [`'${longEmail}' is not a deliverable address.`, `Reference ${longToken}.`],
        startUtc: [`2026-11-27T14:00:00.0000000+00:00/2026-11-27T14:30:00.0000000+00:00 is outside ${longToken}.`]
      }
    }));
    return;
  }
  let rel = decodeURIComponent(url.pathname);
  if (rel.endsWith("/")) rel += "index.html";
  const file = path.join(wwwroot, rel);
  if (!file.startsWith(wwwroot) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) {
    res.writeHead(404);
    res.end();
    return;
  }
  res.writeHead(200, { "Content-Type": mime[path.extname(file)] ?? "application/octet-stream", "Cache-Control": "no-store" });
  fs.createReadStream(file).pipe(res);
});
await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const origin = `http://127.0.0.1:${server.address().port}`;

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "spot-chrome-"));
const chrome = spawn(chromePath, [
  "--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profile}`,
  "--no-first-run", "--no-default-browser-check", "--disable-gpu", "--hide-scrollbars=false", "about:blank"
], { stdio: ["ignore", "ignore", "pipe"] });
const wsUrl = await new Promise((resolve, reject) => {
  let buffer = "";
  const timer = setTimeout(() => reject(new Error("Chrome did not expose a DevTools endpoint")), 20000);
  chrome.stderr.on("data", chunk => {
    buffer += chunk;
    const match = buffer.match(/DevTools listening on (ws:\/\/\S+)/);
    if (match) {
      clearTimeout(timer);
      resolve(match[1]);
    }
  });
});

const ws = new WebSocket(wsUrl);
await new Promise((resolve, reject) => {
  ws.onopen = resolve;
  ws.onerror = reject;
});
let nextId = 0;
const pending = new Map();
ws.onmessage = event => {
  const message = JSON.parse(event.data);
  if (message.id && pending.has(message.id)) {
    const { resolve, reject } = pending.get(message.id);
    pending.delete(message.id);
    if (message.error) reject(new Error(JSON.stringify(message.error)));
    else resolve(message.result);
  }
};
function send(method, params = {}, sessionId) {
  const id = ++nextId;
  ws.send(JSON.stringify({ id, method, params, sessionId }));
  return new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
}
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

const { targetId } = await send("Target.createTarget", { url: "about:blank" });
const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
const cdp = (method, params) => send(method, params, sessionId);
await cdp("Page.enable");
await cdp("Runtime.enable");
await cdp("Emulation.setTimezoneOverride", { timezoneId: "America/Argentina/ComodRivadavia" });
await cdp("Emulation.setFocusEmulationEnabled", { enabled: true });

async function evaluate(expression) {
  const result = await cdp("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
  if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
  return result.result.value;
}
async function key(name, code, vk) {
  await cdp("Input.dispatchKeyEvent", { type: "keyDown", key: name, code, windowsVirtualKeyCode: vk, nativeVirtualKeyCode: vk, text: name === "Enter" ? "\r" : undefined });
  await cdp("Input.dispatchKeyEvent", { type: "keyUp", key: name, code, windowsVirtualKeyCode: vk, nativeVirtualKeyCode: vk });
  await sleep(60);
}
async function waitForLayout() {
  await evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
}
async function screenshot(name) {
  if (!shotDir) return;
  const { data } = await cdp("Page.captureScreenshot", { format: "png" });
  fs.writeFileSync(path.join(shotDir, name), Buffer.from(data, "base64"));
}

const helpers = `window.__sc = (() => {
  const root = document.documentElement;
  const describe = el => el.tagName.toLowerCase() + (el.id ? "#" + el.id : "") +
    (typeof el.className === "string" && el.className ? "." + el.className.trim().split(/\\s+/).join(".") : "");
  const visible = el => !el.closest("[hidden], .visually-hidden") && !el.classList.contains("slot-input") && el.getClientRects().length > 0;
  const px = value => parseFloat(value) || 0;
  const textRects = el => {
    const rects = [];
    const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) {
      if (!walker.currentNode.textContent.trim()) continue;
      const range = document.createRange();
      range.selectNodeContents(walker.currentNode);
      rects.push(...range.getClientRects());
    }
    return rects;
  };
  const lineCount = el => new Set(textRects(el).map(r => Math.round(r.top))).size;
  const contentBox = el => {
    const r = el.getBoundingClientRect();
    const cs = getComputedStyle(el);
    return {
      left: r.left + px(cs.borderLeftWidth) + px(cs.paddingLeft),
      right: r.right - px(cs.borderRightWidth) - px(cs.paddingRight),
      top: r.top + px(cs.borderTopWidth) + px(cs.paddingTop),
      bottom: r.bottom - px(cs.borderBottomWidth) - px(cs.paddingBottom)
    };
  };
  const textInsideContentBox = el => {
    const box = contentBox(el);
    return textRects(el).every(r => r.left >= box.left - 0.75 && r.right <= box.right + 0.75 && r.top >= box.top - 0.75 && r.bottom <= box.bottom + 0.75);
  };

  function spacing() {
    const issues = [];
    const notes = {};
    const rem = px(getComputedStyle(root).fontSize);

    // 1. Vertical rhythm between stacked siblings.
    const gaps = [];
    for (const selector of [".booking-card", ".page-header", "#booking-form", ".slot-group", ".field"]) {
      const children = Array.from(document.querySelector(selector).children).filter(visible);
      for (let i = 0; i + 1 < children.length; i++) {
        const a = children[i].getBoundingClientRect();
        const b = children[i + 1].getBoundingClientRect();
        const gap = b.top - a.bottom;
        gaps.push(describe(children[i]).replace(/\\..*/, "") + " -> " + describe(children[i + 1]).replace(/\\..*/, "") + ": " + gap.toFixed(1));
        if (gap < -0.5) issues.push("overlap between " + describe(children[i]) + " and " + describe(children[i + 1]) + " (" + gap.toFixed(1) + "px)");
        else if (gap < 0.25 * rem) issues.push("crowded: only " + gap.toFixed(1) + "px between " + describe(children[i]) + " and " + describe(children[i + 1]));
      }
    }
    notes.gaps = gaps;

    // 2. Slot cards: text inside padding, rows/columns keep their gap.
    const labels = Array.from(document.querySelectorAll(".slot-label")).filter(visible);
    let maxLines = 0, minRowGap = Infinity, minColGap = Infinity;
    for (const label of labels) {
      maxLines = Math.max(maxLines, lineCount(label.querySelector(".slot-time")) + lineCount(label.querySelector(".slot-state")));
      if (!textInsideContentBox(label)) issues.push("slot text touches/escapes the card padding: " + label.textContent);
      const t = label.querySelector(".slot-time").getBoundingClientRect();
      const s = label.querySelector(".slot-state").getBoundingClientRect();
      if (s.top - t.bottom < -0.5) issues.push("slot time and state overlap: " + label.textContent);
    }
    for (let i = 0; i < labels.length; i++) {
      for (let j = i + 1; j < labels.length; j++) {
        const a = labels[i].getBoundingClientRect(), b = labels[j].getBoundingClientRect();
        const sameRow = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top) > 1;
        const sameCol = Math.min(a.right, b.right) - Math.max(a.left, b.left) > 1;
        if (sameRow) minColGap = Math.min(minColGap, Math.max(a.left, b.left) - Math.min(a.right, b.right));
        if (sameCol) minRowGap = Math.min(minRowGap, Math.max(a.top, b.top) - Math.min(a.bottom, b.bottom));
      }
    }
    notes.slot = { maxLines, heights: Array.from(new Set(labels.map(l => Math.round(l.getBoundingClientRect().height)))),
      minRowGap: +minRowGap.toFixed(1), minColGap: Number.isFinite(minColGap) ? +minColGap.toFixed(1) : null };
    if (minRowGap < 0.5 * rem) issues.push("slot rows closer than 0.5rem: " + minRowGap.toFixed(1));

    // 3. Button: text inside, aligned with the form's left edge, not wider than the form.
    const button = document.getElementById("submit-booking-btn");
    const form = document.getElementById("booking-form").getBoundingClientRect();
    const b = button.getBoundingClientRect();
    notes.button = { lines: lineCount(button), width: +b.width.toFixed(1), height: +b.height.toFixed(1), leftOffset: +(b.left - form.left).toFixed(1), formWidth: +form.width.toFixed(1) };
    if (!textInsideContentBox(button)) issues.push("button text touches/escapes the button padding");
    if (Math.abs(b.left - form.left) > 0.5) issues.push("button not aligned with the form edge");
    if (b.right > form.right + 0.5) issues.push("button wider than the form");

    // 4. Status dot (fixed-size badge) keeps its shape and stays on the text's first line.
    const dot = document.querySelector(".status-dot").getBoundingClientRect();
    const statusText = document.getElementById("live-sync-status");
    const first = textRects(statusText)[0];
    notes.statusDot = { size: dot.width.toFixed(1) + "x" + dot.height.toFixed(1), statusLines: lineCount(statusText),
      dotCenterVsFirstLineCenter: +(((dot.top + dot.bottom) / 2) - ((first.top + first.bottom) / 2)).toFixed(1) };
    if (Math.abs(dot.width - dot.height) > 0.5) issues.push("status dot squashed: " + notes.statusDot.size);
    if (Math.abs(notes.statusDot.dotCenterVsFirstLineCenter) > 1.5) issues.push("status dot is " + notes.statusDot.dotCenterVsFirstLineCenter + "px away from the first line of its text");
    const textBox = statusText.getBoundingClientRect();
    if (dot.right > textBox.left + 0.5) issues.push("status dot overlaps status text");

    // 5. Line heights of body text.
    const ratios = {};
    for (const selector of [".slot-time", ".slot-state", "#slot-legend", "#slot-group-hint", ".field label", "#email-hint", "#slot-error", "#email-error", "#form-error-banner", "#live-sync-status", "#submit-booking-btn"]) {
      const el = document.querySelector(selector);
      if (!el || !visible(el)) continue;
      const cs = getComputedStyle(el);
      const ratio = cs.lineHeight === "normal" ? "normal" : +(px(cs.lineHeight) / px(cs.fontSize)).toFixed(2);
      ratios[selector] = ratio;
      if (ratio === "normal" || ratio < 1.5) issues.push("line-height below 1.5 on " + selector + ": " + ratio);
    }
    notes.lineHeights = ratios;
    return { issues, notes };
  }

  function ring(el) {
    const target = el.classList.contains("slot-input") ? el.nextElementSibling : el;
    const cs = getComputedStyle(target);
    const width = px(cs.outlineWidth), offset = px(cs.outlineOffset);
    const r = target.getBoundingClientRect();
    const grow = width + offset;
    const box = { left: r.left - grow, top: r.top - grow, right: r.right + grow, bottom: r.bottom + grow };
    const issues = [];
    if (document.activeElement !== el) issues.push("not focused");
    if (cs.outlineStyle === "none" || width < 2) issues.push("no visible outline (" + cs.outlineStyle + " " + cs.outlineWidth + ")");
    if (box.left < -0.5 || box.right > root.clientWidth + 0.5) {
      issues.push("ring cut by viewport edge horizontally [" + box.left.toFixed(1) + ", " + box.right.toFixed(1) + "] of " + root.clientWidth);
    }
    for (let a = target.parentElement; a; a = a.parentElement) {
      const acs = getComputedStyle(a);
      const clips = acs.overflowX !== "visible" || acs.overflowY !== "visible" || acs.clipPath !== "none" || /paint|strict|content/.test(acs.contain);
      if (!clips) continue;
      if (a === root || a === document.body) { issues.push("viewport-propagated clipping on " + describe(a) + " (overflow " + acs.overflowX + "/" + acs.overflowY + ")"); continue; }
      const ar = a.getBoundingClientRect();
      if (box.left < ar.left - 0.5 || box.right > ar.right + 0.5 || box.top < ar.top - 0.5 || box.bottom > ar.bottom + 0.5) {
        issues.push("ring clipped by ancestor " + describe(a));
      }
    }
    const neighbours = Array.from(document.querySelectorAll(".slot-label, input:not(.slot-input), button, legend, p, label[for], h1")).filter(visible)
      .filter(n => n !== target && !n.contains(target) && !target.contains(n));
    for (const n of neighbours) {
      const nr = n.getBoundingClientRect();
      const overlapX = Math.min(box.right, nr.right) - Math.max(box.left, nr.left);
      const overlapY = Math.min(box.bottom, nr.bottom) - Math.max(box.top, nr.top);
      if (overlapX > 0.5 && overlapY > 0.5) issues.push("ring overlaps " + describe(n) + " by " + Math.min(overlapX, overlapY).toFixed(1) + "px");
    }
    const visibleHeight = Math.max(0, Math.min(box.bottom, innerHeight) - Math.max(box.top, 0));
    const clippedTop = Math.max(0, -box.top);
    const clippedBottom = Math.max(0, box.bottom - innerHeight);
    const clippedLeft = Math.max(0, -box.left);
    const clippedRight = Math.max(0, box.right - root.clientWidth);
    const clippedPx = Math.max(clippedTop, clippedBottom, clippedLeft, clippedRight);
    const inViewport = Math.min(1, visibleHeight / Math.min(box.bottom - box.top, innerHeight));
    return {
      target: describe(target), focusVisible: el.matches(":focus-visible"), outline: cs.outlineWidth + " " + cs.outlineStyle + " offset " + cs.outlineOffset,
      lines: lineCount(target), height: +r.height.toFixed(1), ringHeight: +(box.bottom - box.top).toFixed(1),
      inViewport: +inViewport.toFixed(4), clippedPx: +clippedPx.toFixed(3),
      clippedTop: +clippedTop.toFixed(3), clippedBottom: +clippedBottom.toFixed(3),
      topEdgeVisible: box.top >= -0.5 && box.top < innerHeight,
      fitsViewport: box.bottom - box.top <= innerHeight, issues
    };
  }

  async function focusAll() {
    const results = [];
    const focusables = [
      ...document.querySelectorAll('input[name="timeSlot"]:not(:disabled)'),
      document.getElementById("customer-email"),
      document.getElementById("submit-booking-btn")
    ];
    const banner = document.getElementById("form-error-banner");
    if (!banner.hidden) focusables.push(banner);
    for (const el of focusables) {
      el.focus();
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      results.push(ring(el));
    }
    return results;
  }

  const docTop = el => el.getBoundingClientRect().top + scrollY;
  function positions() {
    const banner = document.getElementById("form-error-banner");
    const cs = getComputedStyle(banner);
    return {
      scrollY,
      docHeight: root.scrollHeight,
      form: docTop(document.getElementById("booking-form")),
      email: docTop(document.getElementById("customer-email")),
      button: docTop(document.getElementById("submit-booking-btn")),
      buttonViewportTop: document.getElementById("submit-booking-btn").getBoundingClientRect().top,
      bannerHidden: banner.hidden,
      bannerHeight: banner.hidden ? 0 : banner.getBoundingClientRect().height,
      bannerOuter: banner.hidden ? 0 : banner.getBoundingClientRect().height + px(cs.marginTop) + px(cs.marginBottom),
      bannerViewportTop: banner.hidden ? null : banner.getBoundingClientRect().top,
      bannerViewportBottom: banner.hidden ? null : banner.getBoundingClientRect().bottom,
      statusViewportBottom: document.querySelector(".connection-status").getBoundingClientRect().bottom,
      bannerLines: banner.hidden ? 0 : lineCount(banner),
      bannerClipped: !banner.hidden && (banner.scrollHeight > banner.clientHeight + 1 || banner.scrollWidth > banner.clientWidth + 1),
      bannerTextInside: banner.hidden || textInsideContentBox(banner),
      successHidden: document.getElementById("booking-success").hidden,
      active: document.activeElement ? describe(document.activeElement) : null
    };
  }
  // --- live slot refresh: focus trace + before/after snapshot ---
  const who = el => {
    if (!el) return null;
    if (el === document.body) return "body";
    if (el.name === "timeSlot") return "slot[" + (el.closest(".slot-option")?.querySelector(".slot-time")?.textContent ?? el.value) + "]";
    return el.tagName.toLowerCase() + (el.id ? "#" + el.id : "");
  };
  const focusLog = [];
  let tracing = false;
  function traceFocus() {
    focusLog.length = 0;
    if (tracing) return true;
    tracing = true;
    const nativeFocus = HTMLElement.prototype.focus;
    HTMLElement.prototype.focus = function (...args) {
      focusLog.push("focus():" + who(this));
      return nativeFocus.apply(this, args);
    };
    document.addEventListener("focusin", event => focusLog.push("focusin:" + who(event.target)), true);
    document.addEventListener("focusout", event => focusLog.push("focusout:" + who(event.target)), true);
    return true;
  }
  function liveSnapshot() {
    const button = document.getElementById("submit-booking-btn");
    const grid = document.getElementById("slot-grid");
    const banner = document.getElementById("form-error-banner");
    const labels = Array.from(grid.querySelectorAll(".slot-label"));
    const b = button.getBoundingClientRect();
    const hit = document.elementFromPoint(b.left + b.width / 2, b.top + b.height / 2);
    const active = document.activeElement;
    const activeBox = active && active !== document.body
      ? (active.name === "timeSlot" ? active.nextElementSibling : active).getBoundingClientRect() : null;
    const bannerBox = banner.hidden ? null : banner.getBoundingClientRect();
    return {
      innerHeight, scrollY: Math.round(scrollY),
      buttonTop: +b.top.toFixed(1), buttonBottom: +b.bottom.toFixed(1),
      buttonInViewport: b.top >= 0 && b.bottom <= innerHeight,
      buttonClickable: hit === button || button.contains(hit),
      cards: labels.length,
      rows: new Set(labels.map(label => Math.round(label.getBoundingClientRect().top + scrollY))).size,
      gridHeight: +grid.getBoundingClientRect().height.toFixed(1),
      active: who(active),
      activeDisabled: Boolean(active && (active.disabled === true || active.getAttribute("aria-disabled") === "true")),
      activeInViewport: activeBox ? activeBox.top >= 0 && activeBox.bottom <= innerHeight : null,
      banner: banner.hidden ? null : banner.textContent,
      bannerInViewport: bannerBox ? bannerBox.bottom > 0 && bannerBox.top < innerHeight : null,
      slots: Array.from(grid.querySelectorAll('input[name="timeSlot"]')).map(input => ({
        time: input.closest(".slot-option").querySelector(".slot-time").textContent,
        state: input.closest(".slot-option").querySelector(".slot-state").textContent,
        start: input.value, disabled: input.disabled, checked: input.checked
      })),
      log: focusLog.slice()
    };
  }
  return { spacing, ring, focusAll, positions, describe, traceFocus, liveSnapshot };
})(); true`;

const pageUrl = `${origin}/booking/?tenantId=tenant-a&resourceId=3f2504e0-4f89-41d3-9a0c-0305e82c3301&date=2026-11-27` +
  `&resourceName=${encodeURIComponent("Conference Room North Wing Level 3")}`;
let pageLoadId = 0;
let scrollYAfterFirstRender = 0;

const scenarios = [
  { name: "320x800 + 200% text", width: 320, height: 800, textScale: 2 },
  { name: "320x256 + 200% text", width: 320, height: 256, textScale: 2 },
  { name: "640x800 + 200% text", width: 640, height: 800, textScale: 2 },
  { name: "320x256 (1280x1024 @ 400%)", width: 320, height: 256 },
  { name: "1280x900", width: 1280, height: 900 }
];

async function load(scenario) {
  const loadId = ++pageLoadId;
  const targetUrl = new URL(pageUrl);
  targetUrl.searchParams.set("spotCheckRun", String(loadId));
  if (scenario.withoutResourceName) targetUrl.searchParams.delete("resourceName");
  targetUrl.hash = "access_token=spot-check-token";
  await cdp("Emulation.setDeviceMetricsOverride", { width: scenario.width, height: scenario.height, deviceScaleFactor: 1, mobile: false });
  await cdp("Page.navigate", { url: targetUrl.toString() });
  let ready = false;
  for (let i = 0; i < 100 && !ready; i++) {
    await sleep(50);
    ready = await evaluate(`new URLSearchParams(location.search).get("spotCheckRun") === "${loadId}" &&
      document.readyState === "complete" && document.querySelector('input[name="timeSlot"]:not(:disabled)') !== null`).catch(() => false);
  }
  if (!ready) throw new Error(`${scenario.name}: slots never rendered`);
  await sleep(100);
  scrollYAfterFirstRender = await evaluate("Math.round(window.scrollY)");
  await evaluate("window.scrollTo(0, 0)");
  if (scenario.textScale) await evaluate(`document.documentElement.style.fontSize = "${scenario.textScale * 100}%"`);
  await sleep(400);
  await evaluate(helpers);
}

let failures = 0;
function report(title, issues, extra) {
  const ok = issues.length === 0;
  if (!ok) failures++;
  console.log(`  ${ok ? "PASS" : "FAIL"} ${title}${extra ? " | " + extra : ""}`);
  for (const issue of Array.from(new Set(issues)).slice(0, 10)) console.log(`       - ${issue}`);
}
function summarizeRings(rings) {
  const issues = [];
  for (const r of rings) {
    if (!r.focusVisible && !r.target.includes("form-error-banner")) issues.push(`${r.target}: :focus-visible did not match`);
    for (const issue of r.issues) issues.push(`${r.target}: ${issue}`);
    if (r.fitsViewport && r.clippedPx > 0.5) {
      issues.push(`${r.target}: focus ring clipped by ${r.clippedPx}px`);
    } else if (!r.fitsViewport) {
      if (r.clippedTop > 0.5 || !r.topEdgeVisible) issues.push(`${r.target}: tall focus ring is not top-aligned (top clipped ${r.clippedTop}px)`);
      if (r.clippedLeft > 0.5 || r.clippedRight > 0.5) issues.push(`${r.target}: tall focus ring clipped horizontally`);
    }
  }
  const multi = rings.filter(r => r.lines > 2 || (r.lines > 1 && !r.target.includes("slot-label"))).length;
  const partial = rings.filter(r => (r.fitsViewport && r.clippedPx > 0.5) ||
    (!r.fitsViewport && (r.clippedTop > 0.5 || !r.topEdgeVisible || r.clippedLeft > 0.5 || r.clippedRight > 0.5)));
  const tallBanners = rings.filter(r => r.target.includes("form-error-banner") && !r.fitsViewport);
  const extra = `${rings.length} targets, ${multi} multi-line, outline ${rings[0].outline}` +
    (tallBanners.length ? `, banner taller than viewport, top-aligned, ${tallBanners[0].clippedBottom}px continue below` : "") +
    (partial.length ? `, ${partial.length} focus rings clipped (max ${Math.max(...partial.map(r => r.clippedPx))}px)` : ", all fitting focus rings fully in viewport after focus");
  return { issues, extra, partial };
}

for (const scenario of scenarios) {
  console.log(`\n=== ${scenario.name} ===`);
  const tag = scenario.name.replace(/[^a-z0-9]+/gi, "-").toLowerCase();

  // --- state 0: real arrow-key navigation through the radio group ---------------
  await load(scenario);
  await key("Tab", "Tab", 9);
  const walk = [await evaluate(`__sc.ring(document.activeElement)`)];
  for (let i = 0; i < 11; i++) {
    await key("ArrowDown", "ArrowDown", 40);
    walk.push(await evaluate(`__sc.ring(document.activeElement)`));
    if (i === 4) await screenshot(`${tag}-arrow-down.png`);
  }
  await key("Tab", "Tab", 9);
  await key("Tab", "Tab", 9);
  for (let i = 0; i < 2; i++) {
    await cdp("Input.dispatchKeyEvent", { type: "keyDown", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9, nativeVirtualKeyCode: 9, modifiers: 8 });
    await cdp("Input.dispatchKeyEvent", { type: "keyUp", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9, nativeVirtualKeyCode: 9, modifiers: 8 });
    await sleep(60);
  }
  const back = [];
  for (let i = 0; i < 12; i++) {
    back.push(await evaluate(`__sc.ring(document.activeElement)`));
    if (i === 6) await screenshot(`${tag}-arrow-up.png`);
    await key("ArrowUp", "ArrowUp", 38);
  }
  const fractions = list => list.filter(r => r.target.includes("slot-label")).map(r => r.inViewport);
  const down = fractions(walk), up = fractions(back);
  const arrowIssues = [];
  for (const r of [...walk, ...back]) for (const issue of r.issues) arrowIssues.push(`${r.target}: ${issue}`);
  const clippedSlots = [...walk, ...back].filter(r => r.target.includes("slot-label") && r.clippedPx > 0.5);
  if (clippedSlots.length) arrowIssues.push(`focused slot focus ring clipped by up to ${Math.max(...clippedSlots.map(r => r.clippedPx))}px`);
  report("arrow-key walk through slots", arrowIssues, `down=[${down.join(",")}] up=[${up.join(",")}] maxRingClip=${Math.max(...[...walk, ...back].map(r => r.clippedPx))}px focusVisible=${[...walk, ...back].every(r => r.focusVisible)}`);

  if (scenario.width === 320 && scenario.height === 256) {
    await load(scenario);
    await evaluate(`(() => {
      const style = document.createElement("style");
      style.textContent = ".slot-input, .slot-label { scroll-margin: 0 !important; }";
      document.head.append(style);
    })()`);
    await key("Tab", "Tab", 9);
    await waitForLayout();
    const fallbackWalk = [await evaluate(`__sc.ring(document.activeElement)`)];
    for (let i = 0; i < 11; i++) {
      await key("ArrowDown", "ArrowDown", 40);
      await waitForLayout();
      fallbackWalk.push(await evaluate(`__sc.ring(document.activeElement)`));
    }
    for (let i = 0; i < 11; i++) {
      await key("ArrowUp", "ArrowUp", 38);
      await waitForLayout();
      fallbackWalk.push(await evaluate(`__sc.ring(document.activeElement)`));
    }
    const fallbackClipped = fallbackWalk.filter(r => r.target.includes("slot-label") && r.clippedPx > 0.5);
    report("post-layout scroll fallback | zero scroll-margin", fallbackClipped.length
      ? [`focused slot focus ring clipped by up to ${Math.max(...fallbackClipped.map(r => r.clippedPx))}px`]
      : [], `maxRingClip=${Math.max(...fallbackWalk.map(r => r.clippedPx))}px across ArrowDown/ArrowUp`);
  }

  if (process.env.ARROWS_ONLY) continue;

  // --- state 5: live slot refresh (layout shift of the submit button + focus recovery) ---
  const liveCases = [
    { name: "booking push | submit button focused, its selected slot gets booked", focus: "button", mode: "booked" },
    { name: "booking push | nothing focused, selected slot gets booked", focus: "none", mode: "booked" },
    { name: "booking push | focused + selected slot gets booked", focus: "slot", mode: "booked" },
    { name: "refresh adds six slots | submit button focused", focus: "button", mode: "expanded" },
    { name: "refresh adds six slots | nothing focused", focus: "none", mode: "expanded" }
  ];
  for (const liveCase of liveCases) {
    await evaluate(`fetch("/__test/reset").then(() => true)`);
    await load(scenario);
    if (liveCase === liveCases[0]) {
      report("live refresh | first render leaves a freshly loaded page at the top",
        scrollYAfterFirstRender === 0 ? [] : [`page was scrolled to ${scrollYAfterFirstRender}px by the first slot render`], `scrollY ${scrollYAfterFirstRender}`);
    }
    await evaluate(`(() => {
      const target = Array.from(document.querySelectorAll('input[name="timeSlot"]')).find(input => input.value === ${JSON.stringify(liveBooking.startTime)});
      const button = document.getElementById("submit-booking-btn");
      target.click();
      if (${JSON.stringify(liveCase.focus)} === "slot") {
        target.focus();
      } else {
        if (${JSON.stringify(liveCase.focus)} === "button") button.focus(); else document.activeElement?.blur();
        button.scrollIntoView({ block: "nearest", inline: "nearest" });
      }
    })()`);
    await sleep(150);
    await waitForLayout();
    await evaluate(`__sc.traceFocus()`);
    const beforeLive = await evaluate(`__sc.liveSnapshot()`);
    if (liveCase.mode === "booked") {
      await evaluate(`fetch("/__test/slots?mode=booked").then(() => __fakeHub.trigger("BookingUpdated", {
        messageId: "spot-check-live-refresh",
        payload: {
          resourceId: "3f2504e0-4f89-41d3-9a0c-0305e82c3301",
          bookingId: "7f2504e0-4f89-41d3-9a0c-0305e82c3301",
          startUtc: ${JSON.stringify(liveBooking.startTime)},
          endUtc: ${JSON.stringify(liveBooking.endTime)}
        }
      })).then(() => true)`);
    } else {
      await evaluate(`fetch("/__test/slots?mode=expanded").then(() => __fakeHub.reconnected()).then(() => true)`);
    }
    await sleep(400);
    await waitForLayout();
    const afterLive = await evaluate(`__sc.liveSnapshot()`);
    await screenshot(`${tag}-live-${liveCase.mode}-${liveCase.focus}.png`);

    const liveIssues = [];
    const focusIns = afterLive.log.filter(entry => entry.startsWith("focusin:"));
    const focusCalls = afterLive.log.filter(entry => entry.startsWith("focus():"));
    if (liveCase.focus !== "slot") {
      if (!beforeLive.buttonInViewport) {
        liveIssues.push(`precondition: button was not fully in the viewport before the update (bottom ${beforeLive.buttonBottom} of ${beforeLive.innerHeight})`);
      } else if (!afterLive.buttonInViewport) {
        liveIssues.push(`submit button pushed out of the viewport: bottom ${beforeLive.buttonBottom} -> ${afterLive.buttonBottom} of ${afterLive.innerHeight}`);
      } else if (!afterLive.buttonClickable) {
        liveIssues.push("submit button is covered at its centre point");
      }
      if (afterLive.active !== beforeLive.active) liveIssues.push(`focus moved from ${beforeLive.active} to ${afterLive.active}`);
      if (afterLive.log.length) liveIssues.push(`unexpected focus activity: ${afterLive.log.join(", ")}`);
    } else {
      const bookedAt = Date.parse(liveBooking.startTime);
      const enabled = afterLive.slots.filter(slotInfo => !slotInfo.disabled);
      const expected = enabled.find(slotInfo => Date.parse(slotInfo.start) > bookedAt) ??
        [...enabled].reverse().find(slotInfo => Date.parse(slotInfo.start) < bookedAt);
      if (afterLive.active !== `slot[${expected?.time}]`) liveIssues.push(`focus ended on ${afterLive.active}, expected slot[${expected?.time}] (next available after the booked slot)`);
      if (focusIns.length !== 1) liveIssues.push(`${focusIns.length} focus moves instead of 1: ${focusIns.join(" -> ")}`);
      if (focusCalls.length !== 1) liveIssues.push(`${focusCalls.length} focus() calls instead of 1: ${focusCalls.join(", ")}`);
      if (afterLive.activeDisabled) liveIssues.push("focus is on a disabled slot");
      if (afterLive.activeInViewport === false) liveIssues.push("newly focused slot is not fully in the viewport");
      if (afterLive.slots.some(slotInfo => slotInfo.checked)) liveIssues.push("a slot was selected for the user");
      if (beforeLive.buttonInViewport && !afterLive.buttonInViewport) {
        liveIssues.push(`submit button pushed out of the viewport: bottom ${beforeLive.buttonBottom} -> ${afterLive.buttonBottom} of ${afterLive.innerHeight}`);
      }
    }
    if (liveCase.mode === "booked") {
      if (!afterLive.banner) liveIssues.push("alert banner was not shown");
      const booked = afterLive.slots.find(slotInfo => slotInfo.start === liveBooking.startTime);
      if (!booked?.disabled || booked.state !== "Booked") liveIssues.push(`booked slot shows ${booked?.state}, disabled=${booked?.disabled}`);
    }
    report(`live refresh | ${liveCase.name}`, liveIssues,
      `button top/bottom ${beforeLive.buttonTop}/${beforeLive.buttonBottom} -> ${afterLive.buttonTop}/${afterLive.buttonBottom} of ${afterLive.innerHeight}` +
      ` (in viewport ${beforeLive.buttonInViewport} -> ${afterLive.buttonInViewport}), cards ${beforeLive.cards} -> ${afterLive.cards}, rows ${beforeLive.rows} -> ${afterLive.rows},` +
      ` grid height ${beforeLive.gridHeight} -> ${afterLive.gridHeight}, scrollY ${beforeLive.scrollY} -> ${afterLive.scrollY}, focus ${beforeLive.active} -> ${afterLive.active},` +
      ` alert ${afterLive.banner ? (afterLive.bannerInViewport ? "shown, on screen" : "shown, scrolled off screen") : "none"}`);
    if (afterLive.log.length) console.log(`       focus trace: ${afterLive.log.join(" | ")}`);
  }
  await evaluate(`fetch("/__test/reset").then(() => true)`);
  if (process.env.LIVE_ONLY) continue;

  // --- state 1: slots loaded -------------------------------------------------
  await load(scenario);
  let spacing = await evaluate(`__sc.spacing()`);
  report("spacing | slots loaded", spacing.issues, `slot=${JSON.stringify(spacing.notes.slot)} button=${JSON.stringify(spacing.notes.button)} dot=${JSON.stringify(spacing.notes.statusDot)}`);
  console.log(`       gaps: ${spacing.notes.gaps.join("; ")}`);
  console.log(`       line-heights: ${JSON.stringify(spacing.notes.lineHeights)}`);

  await key("Tab", "Tab", 9);
  const firstTab = await evaluate(`__sc.ring(document.activeElement)`);
  await screenshot(`${tag}-focus-first-slot.png`);
  let rings = await evaluate(`__sc.focusAll()`);
  let summary = summarizeRings([firstTab, ...rings]);
  report("focus rings | slots loaded (Tab + keyboard modality)", summary.issues, summary.extra);
  for (const r of summary.partial.slice(0, 3)) console.log(`       · ${r.target} visible fraction ${r.inViewport} (target ${r.height}px, ring ${r.ringHeight}px)`);
  await evaluate(`(() => { const s = document.querySelectorAll('input[name="timeSlot"]'); s[s.length - 1].focus(); })()`);
  await screenshot(`${tag}-focus-last-slot.png`);

  // --- state 2: client-side validation errors (keyboard submit of empty form) --
  await load(scenario);
  await evaluate(`document.getElementById("submit-booking-btn").focus()`);
  const before2 = await evaluate(`__sc.positions()`);
  await key("Enter", "Enter", 13);
  await sleep(150);
  const after2 = await evaluate(`__sc.positions()`);
  const focused2 = await evaluate(`__sc.ring(document.activeElement)`);
  await screenshot(`${tag}-client-errors-focus.png`);
  spacing = await evaluate(`__sc.spacing()`);
  report("spacing | client validation errors", spacing.issues, `button shifted ${(after2.button - before2.button).toFixed(1)}px, focus -> ${after2.active}`);
  console.log(`       gaps: ${spacing.notes.gaps.join("; ")}`);
  rings = await evaluate(`__sc.focusAll()`);
  summary = summarizeRings([focused2, ...rings]);
  report("focus rings | client validation errors", summary.issues, summary.extra);
  await evaluate(`(() => { const s = document.querySelectorAll('input[name="timeSlot"]'); s[s.length - 1].focus(); })()`);
  await screenshot(`${tag}-client-errors-last-slot.png`);
  await evaluate(`scrollTo(0, 0)`);
  await screenshot(`${tag}-top.png`);

  // --- state 3: long server error strings (banner + both field errors) ---------
  await evaluate(`fetch("/__test/reset").then(() => true)`);
  await load(scenario);
  await key("Tab", "Tab", 9);
  await evaluate(`(() => {
    const email = document.getElementById("customer-email");
    email.value = ${JSON.stringify(longEmail)};
    email.dispatchEvent(new Event("input", { bubbles: true }));
    document.querySelector('input[name="timeSlot"]:not(:disabled)').click();
    document.getElementById("submit-booking-btn").focus();
  })()`);
  const before3 = await evaluate(`__sc.positions()`);
  await evaluate(`document.getElementById("booking-form").requestSubmit(document.getElementById("submit-booking-btn"))`);
  for (let i = 0; i < 60; i++) {
    await sleep(50);
    if (await evaluate(`!document.getElementById("form-error-banner").hidden && !document.getElementById("email-error").hidden`)) break;
  }
  await sleep(150);
  const after3 = await evaluate(`__sc.positions()`);
  const focused3 = await evaluate(`__sc.ring(document.activeElement)`);
  await screenshot(`${tag}-server-errors-focus.png`);
  const liveIssues = [];
  if (after3.bannerHidden) liveIssues.push("banner was not shown");
  if (after3.bannerClipped) liveIssues.push("banner content is clipped (scroll size > client size)");
  if (!after3.bannerTextInside) liveIssues.push("banner text escapes its padding box");
  const formShift = after3.form - before3.form;
  if (Math.abs(formShift - after3.bannerOuter) > 1) liveIssues.push(`form moved ${formShift.toFixed(1)}px but banner occupies ${after3.bannerOuter.toFixed(1)}px`);
  if (focused3.inViewport < 0.999 && focused3.fitsViewport) liveIssues.push(`focused control ${focused3.target} only ${focused3.inViewport} visible after the error appeared`);
  for (const issue of focused3.issues) liveIssues.push(`${focused3.target}: ${issue}`);
  report("live region | long server error (focus moves to first invalid control)", liveIssues,
    `banner ${after3.bannerLines} lines / ${after3.bannerHeight.toFixed(1)}px, form pushed ${formShift.toFixed(1)}px, focus -> ${after3.active} (visible ${focused3.inViewport}), scrollY ${before3.scrollY.toFixed(0)} -> ${after3.scrollY.toFixed(0)}`);
  spacing = await evaluate(`__sc.spacing()`);
  report("spacing | long server errors", spacing.issues, `button=${JSON.stringify(spacing.notes.button)}`);
  console.log(`       gaps: ${spacing.notes.gaps.join("; ")}`);
  rings = await evaluate(`__sc.focusAll()`);
  summary = summarizeRings([focused3, ...rings]);
  report("focus rings | long server errors (incl. banner focus)", summary.issues, summary.extra);
  await evaluate(`document.getElementById("form-error-banner").focus()`);
  await screenshot(`${tag}-banner-focus.png`);

  // --- state 4: real async handlers preserve the focused submit button ---------
  for (const updateCase of ["reconnect error", "booking update", "booking success"]) {
    await evaluate(`fetch("/__test/reset").then(() => true)`);
    await load(scenario);
    await evaluate(`(() => {
      document.querySelector('input[name="timeSlot"]:not(:disabled)').click();
      const button = document.getElementById("submit-booking-btn");
      button.focus();
      button.scrollIntoView({ block: "nearest", inline: "nearest" });
    })()`);
    await sleep(100);
    const before4 = await evaluate(`__sc.positions()`);

    if (updateCase === "reconnect error") {
      await evaluate(`(async () => {
        await fetch("/__test/fail-availability");
        await __fakeHub.reconnected();
      })()`);
    } else if (updateCase === "booking update") {
      await evaluate(`__fakeHub.trigger("BookingUpdated", {
        messageId: "spot-check-booking-update",
        payload: {
          resourceId: "3f2504e0-4f89-41d3-9a0c-0305e82c3301",
          bookingId: "8f2504e0-4f89-41d3-9a0c-0305e82c3301",
          startUtc: "2026-11-27T14:00:00.000Z",
          endUtc: "2026-11-27T14:30:00.000Z"
        }
      })`);
    } else {
      await evaluate(`(async () => {
        await fetch("/__test/succeed-booking");
        document.getElementById("customer-email").value = "customer@example.org";
        document.getElementById("customer-email").dispatchEvent(new Event("input", { bubbles: true }));
        document.getElementById("booking-form").requestSubmit(document.getElementById("submit-booking-btn"));
        for (let i = 0; i < 60 && document.getElementById("booking-success").hidden; i++) {
          await new Promise(resolve => setTimeout(resolve, 50));
        }
      })()`);
    }
    await sleep(100);
    const after4 = await evaluate(`__sc.positions()`);
    const focused4 = await evaluate(`__sc.ring(document.activeElement)`);
    const asyncIssues = [];
    const viewportShift = after4.buttonViewportTop - before4.buttonViewportTop;
    if (updateCase === "booking success" && after4.successHidden) asyncIssues.push("success message was not shown");
    if (updateCase !== "booking success" && after4.bannerHidden) asyncIssues.push("banner was not shown");
    if (after4.bannerClipped) asyncIssues.push("banner content is clipped");
    if (!after4.active?.startsWith("button#submit-booking-btn")) asyncIssues.push(`focus moved from submit button to ${after4.active}`);
    if (focused4.clippedPx > 0.5) asyncIssues.push(`focused button ring clipped by ${focused4.clippedPx}px`);
    const bannerStartedInView = before4.statusViewportBottom >= 0 && before4.statusViewportBottom < scenario.height;
    if (scenario.width === 1280 && bannerStartedInView && !after4.bannerHidden &&
        (after4.bannerViewportBottom <= 0 || after4.bannerViewportTop >= scenario.height)) {
      asyncIssues.push("banner scrolled completely out of view");
    }
    for (const issue of focused4.issues) asyncIssues.push(`${focused4.target}: ${issue}`);
    report(`live update | ${updateCase} while focused on the button`, asyncIssues,
      `button moved ${viewportShift.toFixed(1)}px on screen (scrollY ${before4.scrollY.toFixed(0)} -> ${after4.scrollY.toFixed(0)}), ring clip ${focused4.clippedPx}px, focus -> ${after4.active}`);
  }
}

// --- first load at 1280x900: the submit button is above the fold before any scrolling ---
console.log(`\n=== first load, page at the top (1280x900, 100% text) ===`);
for (const foldCase of [
  { name: "15 slots (5 rows), default description", mode: "fifteen", withoutResourceName: true },
  { name: "15 slots (5 rows), long resource name", mode: "fifteen" },
  { name: "12 slots (4 rows), long resource name", mode: "initial" }
]) {
  await evaluate(`fetch("/__test/slots?mode=${foldCase.mode}").then(() => true)`);
  await load({ ...scenarios[4], withoutResourceName: foldCase.withoutResourceName });
  const fold = await evaluate(`(() => {
    if (!document.querySelector("#submit-booking-btn")) return { found: false };
    const box = selector => document.querySelector(selector).getBoundingClientRect();
    const height = selector => Math.round(box(selector).height * 10) / 10;
    const button = box("#submit-booking-btn");
    const cards = Array.from(document.querySelectorAll("#slot-grid .slot-option"));
    return {
      found: true,
      buttonTop: Math.round(button.top * 10) / 10,
      buttonBottom: Math.round(button.bottom * 10) / 10,
      innerHeight,
      scrollY: window.scrollY,
      active: __sc.describe(document.activeElement),
      cards: cards.length,
      rows: new Set(cards.map(card => Math.round(card.getBoundingClientRect().top))).size,
      blocks: {
        cardTop: Math.round(box(".booking-card").top * 10) / 10,
        header: height(".page-header"),
        status: height(".connection-status"),
        legend: height("#slot-legend"),
        slotHint: height("#slot-group-hint"),
        grid: height("#slot-grid"),
        emailField: height("#customer-email").toString() + " input / " + height(".field") + " field",
        button: height("#submit-booking-btn"),
        page: document.documentElement.scrollHeight
      }
    };
  })()`);
  if (!fold.found) {
    report(`submit button visible without scrolling | ${foldCase.name}`, ["#submit-booking-btn not found"]);
    continue;
  }
  const foldIssues = [];
  if (scrollYAfterFirstRender !== 0) foldIssues.push(`first render scrolled the page to ${scrollYAfterFirstRender}`);
  if (fold.scrollY !== 0) foldIssues.push(`expected an un-scrolled page (scrollY 0) when measuring, got ${fold.scrollY}`);
  if (fold.buttonTop < 0) foldIssues.push(`button top ${fold.buttonTop} is above the viewport`);
  if (fold.buttonBottom > fold.innerHeight) foldIssues.push(`button bottom ${fold.buttonBottom} is below the ${fold.innerHeight}px fold`);
  report(`submit button visible without scrolling | ${foldCase.name}`, foldIssues,
    `scrollY ${fold.scrollY}, button ${fold.buttonTop}-${fold.buttonBottom} of ${fold.innerHeight}, ${fold.cards} cards / ${fold.rows} rows, focus ${fold.active}`);
  console.log(`       blocks: ${Object.entries(fold.blocks).map(([name, value]) => `${name}=${value}`).join(", ")}`);
}
await evaluate(`fetch("/__test/reset").then(() => true)`);

// --- pointer interaction still reaches the label now that the radio covers the card ---
await load(scenarios[4]);
const point = await evaluate(`(() => {
  const label = document.querySelectorAll(".slot-label")[2];
  label.scrollIntoView({ block: "center" });
  const r = label.getBoundingClientRect();
  const x = r.left + r.width / 2, y = r.top + r.height / 2;
  const hit = document.elementFromPoint(x, y);
  return { x, y, hit: hit ? __sc.describe(hit) : "null", cursor: hit ? getComputedStyle(hit).cursor : "none" };
})()`);
for (const type of ["mouseMoved", "mousePressed", "mouseReleased"]) {
  await cdp("Input.dispatchMouseEvent", { type, x: point.x, y: point.y, button: type === "mouseMoved" ? "none" : "left", clickCount: type === "mouseMoved" ? 0 : 1 });
}
await sleep(100);
const clicked = await evaluate(`(() => {
  const inputs = Array.from(document.querySelectorAll('input[name="timeSlot"]'));
  return { checkedIndex: inputs.findIndex(i => i.checked), active: __sc.describe(document.activeElement), focusVisible: document.activeElement.matches(":focus-visible") };
})()`);
console.log(`\n=== pointer click on third slot card (1280x900) ===`);
report("mouse click selects the slot", clicked.checkedIndex === 2 ? [] : [`expected slot index 2 to be checked, got ${clicked.checkedIndex}`],
  `hit=${point.hit} cursor=${point.cursor} checkedIndex=${clicked.checkedIndex} active=${clicked.active} focusVisibleAfterMouse=${clicked.focusVisible}`);

ws.close();
chrome.kill();
server.close();
await sleep(300);
fs.rmSync(profile, { recursive: true, force: true });
console.log(failures === 0 ? "\nALL SPOT CHECKS PASSED" : `\n${failures} CHECK GROUP(S) REPORTED FINDINGS`);
process.exit(failures === 0 ? 0 : 1);
