// WCAG 1.4.10 Reflow check for the booking page, driven through headless Chrome (CDP).
// Usage: node reflow-check.mjs [path-to-wwwroot]
import http from "node:http";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { spawn } from "node:child_process";

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const wwwroot = path.resolve(process.argv[2] ?? path.join(scriptDir, "../../src/BookingEngine.Api/wwwroot"));
const chromePath = process.env.CHROME_PATH ?? "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
const longToken = "unbroken-validation-token-".repeat(4) + "end";
const longEmail = "very.long.customer.address+bookings.confirmation.2026@subdomain.example.org";
const mime = { ".html": "text/html", ".css": "text/css", ".js": "text/javascript" };

const server = http.createServer((req, res) => {
  const url = new URL(req.url, "http://localhost");
  if (url.pathname === "/api/availability/slots") {
    const slots = [];
    for (let i = 0; i < 12; i++) {
      const start = new Date(Date.UTC(2026, 10, 27, 14, 0) + i * 30 * 60000);
      slots.push({ startTime: start.toISOString(), endTime: new Date(start.getTime() + 30 * 60000).toISOString() });
    }
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ slots }));
    return;
  }
  if (url.pathname === "/api/bookings") {
    res.writeHead(400, { "Content-Type": "application/problem+json" });
    res.end(JSON.stringify({
      title: "Validation failed",
      detail: `The reservation for ${longEmail} between 2026-11-27T14:00:00.0000000+00:00 and 2026-11-27T14:30:00.0000000+00:00 was rejected (${longToken}).`,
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

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "reflow-chrome-"));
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

async function evaluate(expression) {
  const result = await cdp("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
  if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
  return result.result.value;
}

const audit = `(() => {
  const root = document.documentElement;
  const viewport = root.clientWidth;
  const issues = [];
  const describe = el => el.tagName.toLowerCase() + (el.id ? "#" + el.id : "") +
    (typeof el.className === "string" && el.className ? "." + el.className.trim().split(/\\s+/).join(".") : "");
  const skipped = el => el.closest(".visually-hidden, [hidden]") || el.classList.contains("slot-input");
  const visible = el => {
    if (skipped(el)) return false;
    const rect = el.getBoundingClientRect();
    return rect.width > 0 || rect.height > 0;
  };

  if (root.scrollWidth > root.clientWidth) issues.push("document scrollWidth " + root.scrollWidth + " > clientWidth " + root.clientWidth);
  if (document.body.scrollWidth > document.body.clientWidth) issues.push("body scrollWidth " + document.body.scrollWidth + " > clientWidth " + document.body.clientWidth);

  for (const el of document.body.querySelectorAll("*")) {
    if (!visible(el)) continue;
    const rect = el.getBoundingClientRect();
    if (rect.right > viewport + 0.5 || rect.left < -0.5) {
      issues.push("outside viewport: " + describe(el) + " [" + rect.left.toFixed(1) + ", " + rect.right.toFixed(1) + "]");
    }
    const style = getComputedStyle(el);
    if (el.tagName !== "INPUT" && style.overflowX !== "visible" && el.scrollWidth > el.clientWidth + 1) {
      issues.push("clipped horizontally: " + describe(el));
    }
    if (el.tagName !== "INPUT" && style.overflowY !== "visible" && el.scrollHeight > el.clientHeight + 1) {
      issues.push("clipped vertically: " + describe(el));
    }
    // Text must stay inside the box of the element that owns it.
    for (const node of el.childNodes) {
      if (node.nodeType !== Node.TEXT_NODE || !node.textContent.trim()) continue;
      const range = document.createRange();
      range.selectNodeContents(node);
      for (const textRect of range.getClientRects()) {
        if (textRect.right > rect.right + 1 || textRect.left < rect.left - 1 ||
            textRect.bottom > rect.bottom + 1 || textRect.top < rect.top - 1) {
          issues.push("text escapes box: " + describe(el) + " text[" + textRect.left.toFixed(1) + ", " + textRect.right.toFixed(1) +
            "] box[" + rect.left.toFixed(1) + ", " + rect.right.toFixed(1) + "]");
          break;
        }
      }
    }
  }

  // Siblings in the flow containers must not overlap each other.
  for (const container of document.querySelectorAll(".booking-card, .page-header, #booking-form, .slot-group, .slot-grid, .field, .slot-label, .connection-status")) {
    const children = Array.from(container.children).filter(visible);
    for (let i = 0; i < children.length; i++) {
      for (let j = i + 1; j < children.length; j++) {
        const a = children[i].getBoundingClientRect();
        const b = children[j].getBoundingClientRect();
        const overlapX = Math.min(a.right, b.right) - Math.max(a.left, b.left);
        const overlapY = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
        if (overlapX > 1 && overlapY > 1) issues.push("overlap: " + describe(children[i]) + " x " + describe(children[j]));
      }
    }
  }

  const grid = document.getElementById("slot-grid");
  const columns = getComputedStyle(grid).gridTemplateColumns.split(" ").filter(Boolean).length;
  return { issues: Array.from(new Set(issues)), columns, slots: grid.children.length, viewport };
})()`;

const showErrors = `(async () => {
  const email = document.getElementById("customer-email");
  email.value = ${JSON.stringify(longEmail)};
  document.querySelector('input[name="timeSlot"]:not(:disabled)').click();
  document.getElementById("booking-form").requestSubmit();
  for (let i = 0; i < 50 && document.getElementById("email-error").hidden; i++) await new Promise(r => setTimeout(r, 50));
  return {
    banner: !document.getElementById("form-error-banner").hidden,
    emailError: !document.getElementById("email-error").hidden,
    slotError: !document.getElementById("slot-error").hidden,
    emailLength: email.value.length
  };
})()`;

const pageUrl = `${origin}/booking/?tenantId=tenant-a&resourceId=3f2504e0-4f89-41d3-9a0c-0305e82c3301&date=2026-11-27` +
  `&resourceName=${encodeURIComponent("Conference-Room-" + "North-Wing-".repeat(6) + "Level-3")}`;

const scenarios = [
  { name: "320x800 (640px @ 200%)", width: 320, height: 800 },
  { name: "320x256 (1280x1024 @ 400%)", width: 320, height: 256 },
  { name: "544x800 (34rem)", width: 544, height: 800 },
  { name: "640x800", width: 640, height: 800 },
  { name: "832x800 (52rem)", width: 832, height: 800 },
  { name: "1280x900", width: 1280, height: 900 },
  { name: "320x800 + 200% text size", width: 320, height: 800, textScale: 2 },
  { name: "640x800 + 200% text size", width: 640, height: 800, textScale: 2 }
];

let failures = 0;
for (const scenario of scenarios) {
  await cdp("Emulation.setDeviceMetricsOverride", { width: scenario.width, height: scenario.height, deviceScaleFactor: 1, mobile: false });
  await cdp("Page.navigate", { url: pageUrl });
  let ready = false;
  for (let i = 0; i < 100 && !ready; i++) {
    await sleep(50);
    ready = await evaluate(`document.readyState === "complete" && document.querySelectorAll('input[name="timeSlot"]').length > 0`).catch(() => false);
  }
  if (!ready) {
    failures++;
    console.log(`FAIL ${scenario.name}: slots never rendered`);
    continue;
  }
  if (scenario.textScale) await evaluate(`document.documentElement.style.fontSize = "${scenario.textScale * 100}%"`);

  for (const state of ["slots loaded", "long email + validation errors"]) {
    let shown = null;
    if (state !== "slots loaded") shown = await evaluate(showErrors);
    const result = await evaluate(audit);
    const ok = result.issues.length === 0 && (!shown || (shown.banner && shown.emailError && shown.slotError));
    if (!ok) failures++;
    console.log(`${ok ? "PASS" : "FAIL"} ${scenario.name} | ${state} | clientWidth=${result.viewport} columns=${result.columns} slots=${result.slots}` +
      (shown ? ` errorsShown=${JSON.stringify(shown)}` : ""));
    for (const issue of result.issues.slice(0, 12)) console.log(`     - ${issue}`);
    if (result.issues.length > 12) console.log(`     … ${result.issues.length - 12} more`);
  }
}

ws.close();
chrome.kill();
server.close();
await sleep(300);
fs.rmSync(profile, { recursive: true, force: true });
console.log(failures === 0 ? "\nALL REFLOW CHECKS PASSED" : `\n${failures} CHECK(S) FAILED`);
process.exit(failures === 0 ? 0 : 1);
