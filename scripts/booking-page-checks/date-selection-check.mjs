// Date selection regression check for the booking page, driven through headless Chrome (CDP).
// Usage: node date-selection-check.mjs [path-to-wwwroot]
import http from "node:http";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { spawn } from "node:child_process";

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const wwwroot = path.resolve(process.argv[2] ?? path.join(scriptDir, "../../src/BookingEngine.Api/wwwroot"));
const chromePath = process.env.CHROME_PATH ?? "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
const mime = { ".html": "text/html", ".css": "text/css", ".js": "text/javascript" };
const tenantId = "9f2504e0-4f89-41d3-9a0c-0305e82c3301";
const resourceId = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";
const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC";
const localDate = date => {
  const year = date.getFullYear();
  const month = String(date.getMonth() + 1).padStart(2, "0");
  const day = String(date.getDate()).padStart(2, "0");
  return `${year}-${month}-${day}`;
};
const addDays = (value, days) => {
  const date = new Date(`${value}T12:00:00Z`);
  date.setUTCDate(date.getUTCDate() + days);
  return date.toISOString().slice(0, 10);
};
const today = localDate(new Date());
const delayedDate = addDays(today, 2);
const latestDate = addDays(today, 3);
const requests = [];

const slot = (date, hour) => {
  const start = new Date(`${date}T${String(hour).padStart(2, "0")}:00:00.000Z`);
  return { startTime: start.toISOString(), endTime: new Date(start.getTime() + 30 * 60000).toISOString() };
};

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, "http://localhost");
  if (url.pathname === "/lib/signalr/signalr.min.js") {
    res.writeHead(200, { "Content-Type": "text/javascript" });
    res.end("window.signalR = { HubConnectionBuilder: class { withUrl() { return this; } withAutomaticReconnect() { return this; } build() { return { on() {}, onreconnecting() {}, onreconnected() {}, onclose() {}, async start() {} }; } } };");
    return;
  }
  if (url.pathname === "/__test/requests") {
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify(requests));
    return;
  }
  if (url.pathname === "/api/availability/slots") {
    const date = url.searchParams.get("date");
    requests.push(date);
    if (date === delayedDate) await new Promise(resolve => setTimeout(resolve, 900));
    const slots = date === addDays(today, 1) ? [slot(date, 15)]
      : date === delayedDate ? [slot(date, 16)]
        : date === latestDate ? [slot(date, 17)] : [];
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ slots, timeZone }));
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
const profile = fs.mkdtempSync(path.join(os.tmpdir(), "booking-date-check-chrome-"));
let chrome;
let ws;

try {
  chrome = spawn(chromePath, [
    "--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profile}`,
    "--no-first-run", "--no-default-browser-check", "--disable-gpu", "about:blank"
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
    chrome.once("error", reject);
    chrome.once("exit", code => reject(new Error(`Chrome exited before starting (code ${code})`)));
  });

  ws = new WebSocket(wsUrl);
  await new Promise((resolve, reject) => {
    ws.onopen = resolve;
    ws.onerror = reject;
  });
  let nextId = 0;
  const pending = new Map();
  ws.onmessage = event => {
    const message = JSON.parse(event.data);
    if (!message.id || !pending.has(message.id)) return;
    const { resolve, reject } = pending.get(message.id);
    pending.delete(message.id);
    if (message.error) reject(new Error(JSON.stringify(message.error)));
    else resolve(message.result);
  };
  function send(method, params = {}, sessionId) {
    const id = ++nextId;
    ws.send(JSON.stringify({ id, method, params, sessionId }));
    return new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
  }
  const { targetId } = await send("Target.createTarget", { url: "about:blank" });
  const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
  const cdp = (method, params) => send(method, params, sessionId);
  await cdp("Page.enable");
  await cdp("Runtime.enable");

  async function evaluate(expression) {
    const result = await cdp("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
    if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
    return result.result.value;
  }
  const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
  async function waitFor(expression, description) {
    for (let attempt = 0; attempt < 80; attempt++) {
      if (await evaluate(expression)) return;
      await sleep(50);
    }
    throw new Error(`Timed out waiting for ${description}`);
  }
  function setDate(value) {
    return evaluate(`(() => {
      const input = document.getElementById("booking-date");
      if (!input) return false;
      input.value = ${JSON.stringify(value)};
      input.dispatchEvent(new Event("change", { bubbles: true }));
      return input.value;
    })()`);
  }

  const pageUrl = `${origin}/booking/?tenantId=${tenantId}&resourceId=${resourceId}&date=${today}`;
  await cdp("Page.navigate", { url: pageUrl });
  await waitFor(`document.getElementById("slot-empty") && !document.getElementById("slot-empty").hidden`, "initial empty-day availability");

  const initialDate = await evaluate(`document.getElementById("booking-date")?.value ?? null`);
  if (initialDate !== today) throw new Error(`Date picker did not initialize to today (${today}); got ${initialDate}`);
  const dateBounds = await evaluate(`({
    min: document.getElementById("booking-date").min,
    max: document.getElementById("booking-date").max,
    slots: document.getElementById("slot-grid").children.length
  })`);
  if (dateBounds.min !== today || dateBounds.max !== addDays(today, 90) || dateBounds.slots !== 0) {
    throw new Error(`Unexpected initial date bounds or slots: ${JSON.stringify(dateBounds)}`);
  }
  console.log("PASS initial empty day: date picker shows today and no slots are offered");

  if (!await setDate(addDays(today, 1))) throw new Error("Could not change the date picker to tomorrow");
  await waitFor(`document.querySelectorAll('#slot-grid input[name="timeSlot"]:not(:disabled)').length === 1`, "tomorrow's available slot");
  console.log("PASS date change: an available slot appears for the selected date");

  await setDate(today);
  await waitFor(`document.getElementById("slot-grid").children.length === 0 && !document.getElementById("slot-empty").hidden`, "empty state after returning to today");
  console.log("PASS return navigation: the next-day slot is cleared and today's empty state returns");

  await setDate(delayedDate);
  await waitFor(`fetch("/__test/requests").then(response => response.json()).then(dates => dates.includes(${JSON.stringify(delayedDate)}))`, "delayed availability request");
  await setDate(latestDate);
  await waitFor(`document.querySelector('#slot-grid input[name="timeSlot"]')?.dataset.start?.startsWith(${JSON.stringify(latestDate)})`, "latest date response");
  await sleep(1000);
  const finalState = await evaluate(`({
    date: document.getElementById("booking-date").value,
    slots: Array.from(document.querySelectorAll('#slot-grid input[name="timeSlot"]')).map(input => input.dataset.start)
  })`);
  if (finalState.date !== latestDate || finalState.slots.length !== 1 || !finalState.slots[0].startsWith(latestDate)) {
    throw new Error(`A stale response replaced the latest date's slots: ${JSON.stringify(finalState)}`);
  }
  console.log("PASS delayed response: an older request cannot replace the selected date's slots");
} finally {
  ws?.close();
  if (chrome && chrome.exitCode === null) {
    const exited = new Promise(resolve => chrome.once("exit", resolve));
    chrome.kill();
    await exited;
  }
  await new Promise(resolve => server.close(resolve));
  fs.rmSync(profile, { recursive: true, force: true });
}