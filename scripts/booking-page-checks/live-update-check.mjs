// End-to-end live-update check for the booking page against a running Aspire stack or cluster.
// One "booker" tab reserves a slot through the real form; observer tabs (separate browser
// contexts, each with its own hub connection) must show the slot as Booked without a
// reload and without losing focus. Driven through headless Chrome (CDP).
// NOTE: this creates one real booking in the target database; see README.md for cleanup instructions.
// Usage: node live-update-check.mjs --origin-a URL --origin-b URL --tenant ID --resource ID --date YYYY-MM-DD
//   --dev-tokens   Aspire/Development stack: unsigned development tokens instead of tokens signed with the
//                  cluster secret (run with NODE_TLS_REJECT_UNAUTHORIZED=0 and --ignore-cert for https://localhost)
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { execFileSync, spawn } from "node:child_process";

const argument = name => {
  const index = process.argv.indexOf(`--${name}`);
  return index < 0 ? null : process.argv[index + 1];
};
const originA = argument("origin-a") ?? "http://127.0.0.1:7087";
const originB = argument("origin-b") ?? "http://127.0.0.1:7088";
const origins = Array.from(new Set([originA, originB]));
const devTokens = process.argv.includes("--dev-tokens");
const tenantId = argument("tenant") ?? "31e90c8f-4356-49bf-a027-3e80fcec44c7";
const resourceId = argument("resource") ?? "92dbbc83-0bd2-4898-aadf-01181b3085cc";
const bookingDate = argument("date");
const bookerEmail = "junie-live-update-check@example.org";
const chromePath = process.env.CHROME_PATH ?? "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
const ignoreCert = process.argv.includes("--ignore-cert");

const encode = value => Buffer.from(JSON.stringify(value)).toString("base64url");
const clusterAdminKey = devTokens ? "" : Buffer.from(execFileSync(
  "kubectl",
  ["get", "secret", "booking-engine-secrets", "-n", "booking-engine", "-o", "jsonpath={.data.admin-api-key}"],
  { encoding: "utf8" }
), "base64").toString("utf8");
let clusterMemberId = null;
const makeUnsignedToken = payload => `${encode({ alg: "none", typ: "JWT" })}.${encode(payload)}.`;
const makeDevelopmentToken = () => makeUnsignedToken({
  sub: "f5dd9e7e-7dc7-4e8c-89e2-0fcbe401fe64",
  tenant_id: tenantId,
  role: "Admin",
  exp: Math.floor(Date.now() / 1000) + 3600
});
const createClusterToken = async () => {
  if (!clusterAdminKey) throw new Error("booking-engine-secrets/admin-api-key is required for the Kubernetes live check.");

  const headers = { "Content-Type": "application/json", "X-Admin-Key": clusterAdminKey };
  const memberResponse = await fetch(`${originA}/admin/tenants/${tenantId}/members`, {
    method: "POST",
    headers,
    body: JSON.stringify({ role: "Member", isActive: true })
  });
  if (!memberResponse.ok) {
    throw new Error(`Admin member provisioning failed with HTTP ${memberResponse.status}.`);
  }
  const member = await memberResponse.json();
  clusterMemberId = member.userId;

  const tokenResponse = await fetch(`${originA}/admin/tenants/${tenantId}/tokens`, {
    method: "POST",
    headers,
    body: JSON.stringify({ userId: member.userId, lifetimeMinutes: 60 })
  });
  if (!tokenResponse.ok) {
    throw new Error(`Admin token issuance failed with HTTP ${tokenResponse.status}.`);
  }
  const issued = await tokenResponse.json();
  return issued.accessToken;
};
let token = devTokens ? makeDevelopmentToken() : "";
const pageUrl = (withToken, origin) => {
  const page = new URL("/booking/", origin);
  page.searchParams.set("tenantId", tenantId);
  page.searchParams.set("resourceId", resourceId);
  if (bookingDate) page.searchParams.set("date", bookingDate);
  if (withToken) page.hash = `access_token=${encodeURIComponent(token)}`;
  return page.toString();
};

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "live-update-chrome-"));
const chrome = spawn(chromePath, [
  "--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profile}`,
  "--no-first-run", "--no-default-browser-check", "--disable-gpu",
  ...(ignoreCert ? ["--ignore-certificate-errors"] : []),
  "about:blank"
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

// Injected into every tab: helpers plus a timestamped log of focus, scroll, live-region
// and slot-state changes.
const instrumentation = `(() => {
  const describe = el => {
    if (!el) return null;
    if (el === document.body) return "body";
    if (el instanceof HTMLInputElement && el.name === "timeSlot") {
      return "slot[" + (el.closest(".slot-option")?.querySelector(".slot-time")?.textContent ?? el.value) + "]";
    }
    return el.tagName.toLowerCase() + (el.id ? "#" + el.id : "");
  };
  const slots = () => Array.from(document.querySelectorAll('#slot-grid input[name="timeSlot"]'));
  const slotInfo = input => ({
    time: input.closest(".slot-option")?.querySelector(".slot-time")?.textContent ?? null,
    state: input.closest(".slot-option")?.querySelector(".slot-state")?.textContent ?? null,
    start: input.dataset.start,
    disabled: input.disabled,
    checked: input.checked
  });
  const fullyVisible = el => {
    if (!el || el === document.body) return null;
    const target = el instanceof HTMLInputElement && el.name === "timeSlot"
      ? el.closest(".slot-option")?.querySelector(".slot-label") ?? el
      : el;
    const rect = target.getBoundingClientRect();
    return rect.top >= 0 && rect.left >= 0 &&
      rect.bottom <= window.innerHeight && rect.right <= document.documentElement.clientWidth;
  };
  const log = [];
  const push = (type, detail) => log.push({ at: Date.now(), type, detail });
  const disabledAt = {};
  const scan = () => {
    for (const input of slots()) {
      if (input.disabled && !(input.dataset.start in disabledAt)) {
        disabledAt[input.dataset.start] = Date.now();
        push("slot-disabled", describe(input));
      }
    }
  };
  document.addEventListener("focusin", event => push("focusin", describe(event.target)), true);
  document.addEventListener("focusout", event => push("focusout", describe(event.target)), true);
  window.addEventListener("scroll", () => push("scroll", Math.round(window.scrollY)), true);
  new MutationObserver(scan).observe(document.getElementById("slot-grid"),
    { subtree: true, attributes: true, childList: true, characterData: true });
  for (const id of ["availability-announcements", "form-error-banner", "booking-success", "live-sync-status"]) {
    const region = document.getElementById(id);
    new MutationObserver(() => {
      const text = region.hidden ? "(hidden)" : region.textContent.trim();
      if (text) push("live:" + id, text);
    }).observe(region, { subtree: true, attributes: true, childList: true, characterData: true });
  }
  const buttonBox = () => document.getElementById("submit-booking-btn").getBoundingClientRect();
  const cardTops = () => Array.from(document.querySelectorAll("#slot-grid .slot-label"))
    .map(label => Math.round(label.getBoundingClientRect().top + window.scrollY));
  window.__lu = {
    describe, slots, slotInfo, log, disabledAt,
    snapshot: () => ({
      buttonTop: +buttonBox().top.toFixed(1),
      buttonBottom: +buttonBox().bottom.toFixed(1),
      buttonInViewport: buttonBox().top >= 0 && buttonBox().bottom <= window.innerHeight,
      cards: cardTops().length,
      rows: new Set(cardTops()).size,
      status: document.getElementById("live-sync-status").textContent,
      legend: document.getElementById("slot-legend").textContent,
      active: describe(document.activeElement),
      activeDisabled: document.activeElement?.disabled ?? null,
      activeFullyVisible: fullyVisible(document.activeElement),
      scrollY: Math.round(window.scrollY),
      email: document.getElementById("customer-email").value,
      emailCaret: document.getElementById("customer-email").selectionStart,
      banner: document.getElementById("form-error-banner").hidden
        ? null : document.getElementById("form-error-banner").textContent,
      slotError: document.getElementById("slot-error").hidden
        ? null : document.getElementById("slot-error").textContent,
      success: document.getElementById("booking-success").hidden
        ? null : document.getElementById("booking-success").textContent,
      announcement: document.getElementById("availability-announcements").textContent,
      slots: slots().map(slotInfo)
    })
  };
  return true;
})()`;

async function openClient(name, { withToken = true, origin = originA } = {}) {
  const { browserContextId } = await send("Target.createBrowserContext");
  const { targetId } = await send("Target.createTarget", { url: "about:blank", browserContextId });
  const { sessionId } = await send("Target.attachToTarget", { targetId, flatten: true });
  const cdp = (method, params) => send(method, params, sessionId);
  const evaluate = async expression => {
    const result = await cdp("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
    if (result.exceptionDetails) throw new Error(`${name}: ${JSON.stringify(result.exceptionDetails)}`);
    return result.result.value;
  };
  await cdp("Page.enable");
  await cdp("Runtime.enable");
  await cdp("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
  await cdp("Emulation.setFocusEmulationEnabled", { enabled: true });
  const navigation = await cdp("Page.navigate", { url: pageUrl(withToken, origin) });
  if (navigation.errorText) throw new Error(`${name}: navigation failed: ${navigation.errorText}`);

  const expectedStatus = withToken ? "Live updates connected" : "Live updates unavailable";
  let ready = null;
  for (let attempt = 0; attempt < 80; attempt++) {
    await sleep(250);
    ready = await evaluate(`({
      status: document.getElementById("live-sync-status")?.textContent ?? "",
      slots: document.querySelectorAll('#slot-grid input[name="timeSlot"]').length
    })`);
    if (ready.status.startsWith(expectedStatus) && ready.slots > 0) break;
  }
  if (!ready.status.startsWith(expectedStatus) || ready.slots === 0) {
    throw new Error(`${name}: page not ready: ${JSON.stringify(ready)}`);
  }
  await evaluate(instrumentation);

  const click = async selectorExpression => {
    const point = await evaluate(`(() => {
      const el = ${selectorExpression};
      el.scrollIntoView({ block: "center", inline: "nearest" });
      const rect = el.getBoundingClientRect();
      return { x: rect.left + rect.width / 2, y: rect.top + rect.height / 2 };
    })()`);
    for (const type of ["mouseMoved", "mousePressed", "mouseReleased"]) {
      await cdp("Input.dispatchMouseEvent", {
        type, x: point.x, y: point.y, button: type === "mouseMoved" ? "none" : "left", clickCount: type === "mouseMoved" ? 0 : 1
      });
    }
    await sleep(100);
  };
  const slotLabel = index => `__lu.slots()[${index}].closest(".slot-option").querySelector(".slot-label")`;
  return { name, cdp, evaluate, click, slotLabel, targetId, browserContextId };
}

const failures = [];
const check = (label, ok, detail = "") => {
  console.log(`${ok ? "PASS" : "FAIL"}  ${label}${detail ? `  (${detail})` : ""}`);
  if (!ok) failures.push(label);
};

async function negotiate(origin, bearerToken) {
  const response = await fetch(`${origin}/hubs/bookings/negotiate?negotiateVersion=1`, {
    method: "POST",
    headers: bearerToken ? { Authorization: `Bearer ${bearerToken}` } : {}
  });
  return response.status;
}

try {
  if (!devTokens) token = await createClusterToken();
  const unsignedToken = makeUnsignedToken({
    sub: "unsigned-cluster-check",
    tenant_id: tenantId,
    role: "Member",
    exp: Math.floor(Date.now() / 1000) + 3600
  });
  for (const [index, origin] of origins.entries()) {
    if (devTokens) {
      check(`API ${index + 1}: unsigned development token accepted (Development opt-in)`, await negotiate(origin, token) === 200);
      check(`API ${index + 1}: request without a token rejected`, await negotiate(origin, null) === 401);
      continue;
    }
    check(`API ${index + 1}: signed token accepted`, await negotiate(origin, token) === 200);
    check(`API ${index + 1}: unsigned token rejected`, await negotiate(origin, unsignedToken) === 401);
  }

  // --- open clients -------------------------------------------------------------------
  const booker = await openClient("booker", { origin: originA });
  const onEmail = await openClient("observer typing an email, other slot selected", { origin: originA });
  const onSlot = await openClient("observer focused on the slot that gets booked", { origin: originB });
  const onButton = await openClient("observer on submit button, same slot selected", { origin: originB });
  const idle = await openClient("observer with nothing focused", { origin: originA });
  const idleAtButton = await openClient("observer with nothing focused, same slot selected, submit button in view", { origin: originB });
  const noToken = await openClient("observer without a token (no live updates)", {
    withToken: false,
    origin: originA
  });
  const observers = [onEmail, onSlot, onButton, idle, idleAtButton];

  const initial = await booker.evaluate(`__lu.snapshot()`);
  console.log(`legend: ${initial.legend}`);
  console.log(`slots at start: ${initial.slots.length}, enabled: ${initial.slots.filter(slot => !slot.disabled).length}`);
  const enabledIndexes = initial.slots.map((slot, index) => (slot.disabled ? -1 : index)).filter(index => index >= 0);
  if (enabledIndexes.length < 4) throw new Error("Not enough enabled slots to run the check.");
  // Third-from-last enabled slot: leaves the first slots free and has a following neighbour.
  const targetIndex = enabledIndexes[enabledIndexes.length - 3];
  const otherIndex = enabledIndexes[0];
  const target = initial.slots[targetIndex];
  const beforeTarget = initial.slots[targetIndex - 1];
  console.log(`slot to book: ${target.time} (${target.start}); neighbour: ${initial.slots[targetIndex + 1]?.time}`);

  // --- put each observer into its state -----------------------------------------------
  await onEmail.click(onEmail.slotLabel(otherIndex));
  await onEmail.click(`document.getElementById("customer-email")`);
  await onEmail.cdp("Input.insertText", { text: "someone.typing@example" });

  await onSlot.click(onSlot.slotLabel(targetIndex));

  await onButton.click(onButton.slotLabel(targetIndex));
  await onButton.evaluate(`document.getElementById("submit-booking-btn").focus()`);

  await idleAtButton.click(idleAtButton.slotLabel(targetIndex));
  await idleAtButton.evaluate(`(() => {
    document.activeElement?.blur();
    document.getElementById("submit-booking-btn").scrollIntoView({ block: "nearest", inline: "nearest" });
  })()`);
  await sleep(200);

  const before = {};
  for (const client of [...observers, noToken]) {
    before[client.name] = await client.evaluate(`(__lu.log.length = 0, __lu.snapshot())`);
    console.log(`before | ${client.name}: active=${before[client.name].active}, selected=${
      before[client.name].slots.find(slot => slot.checked)?.time ?? "none"}, visible=${
      before[client.name].activeFullyVisible}, scrollY=${before[client.name].scrollY}, button top/bottom=${
      before[client.name].buttonTop}/${before[client.name].buttonBottom} (in viewport ${before[client.name].buttonInViewport}), cards=${
      before[client.name].cards}, rows=${before[client.name].rows}`);
  }
  // First load: with up to five rows of slots the submit button fits above the 900px fold without scrolling.
  const idleFirstLoad = before[idle.name];
  if (idleFirstLoad.rows <= 5) {
    check("first load: submit button visible without scrolling", idleFirstLoad.scrollY === 0 && idleFirstLoad.buttonInViewport,
      `scrollY=${idleFirstLoad.scrollY}, button top/bottom ${idleFirstLoad.buttonTop}/${idleFirstLoad.buttonBottom} of 900, rows=${idleFirstLoad.rows}`);
  } else {
    console.log(`  (first-load fold check skipped: ${idleFirstLoad.rows} rows of slots)`);
  }

  if (!process.argv.includes("--inspect-only")) {
  // --- booker reserves the slot through the real form ---------------------------------
  await booker.click(booker.slotLabel(targetIndex));
  await booker.click(`document.getElementById("customer-email")`);
  await booker.cdp("Input.insertText", { text: bookerEmail });
  const submittedAt = Date.now();
  await booker.click(`document.getElementById("submit-booking-btn")`);

  let bookerState = null;
  for (let attempt = 0; attempt < 60; attempt++) {
    await sleep(250);
    bookerState = await booker.evaluate(`__lu.snapshot()`);
    if (bookerState.success || bookerState.banner) break;
  }
  console.log(`\n=== booker ===`);
  console.log(`success: ${bookerState.success}; banner: ${bookerState.banner}`);
  check("booker: booking accepted through the form", Boolean(bookerState.success) && !bookerState.banner);
  check("booker: booked slot shown as Booked",
    bookerState.slots.find(slot => slot.start === target.start)?.state === "Booked" &&
      bookerState.slots.find(slot => slot.start === target.start)?.disabled);

  // --- wait for the push to reach the observers ---------------------------------------
  for (const client of observers) {
    let arrivedAt = null;
    for (let attempt = 0; attempt < 80; attempt++) {
      arrivedAt = await client.evaluate(`__lu.disabledAt[${JSON.stringify(target.start)}] ?? null`);
      if (arrivedAt) break;
      await sleep(250);
    }
    await sleep(1500);
    const after = await client.evaluate(`__lu.snapshot()`);
    const log = await client.evaluate(`__lu.log`);
    const was = before[client.name];
    console.log(`\n=== ${client.name} ===`);
    check("slot switched to Booked + disabled without reload",
      after.slots.find(slot => slot.start === target.start)?.state === "Booked" &&
        after.slots.find(slot => slot.start === target.start)?.disabled,
      arrivedAt ? `${arrivedAt - submittedAt} ms after the booker clicked Reserve` : "never arrived");
    check("status still connected", after.status === "Live updates connected", after.status);
    const focusEvents = log.filter(entry => entry.type === "focusin" || entry.type === "focusout");
    const focusDetail = `before=${was.active}, after=${after.active}, focus events=${JSON.stringify(focusEvents.map(entry => `${entry.type}:${entry.detail}`))}`;
    if (was.active === `slot[${target.time}]`) {
      // The focused slot was taken: focus moves once to the first available later slot,
      // skipping any slot made unavailable by the booking's cleanup buffer.
      const targetStartMs = Date.parse(target.start);
      const stillAvailable = after.slots.filter(slot => !slot.disabled);
      const recovery = stillAvailable.find(slot => Date.parse(slot.start) > targetStartMs) ??
        [...stillAvailable].reverse().find(slot => Date.parse(slot.start) < targetStartMs);
      check("focus moved once to the next available slot after the booked one",
        Boolean(recovery) && after.active === `slot[${recovery.time}]` &&
          focusEvents.filter(entry => entry.type === "focusin").length === 1,
        `expected slot[${recovery?.time}] with one focusin; ${focusDetail}`);
      check("the newly focused slot was not selected for the user", !after.slots.some(slot => slot.checked));
    } else {
      check("focus did not move", after.active === was.active && focusEvents.length === 0, focusDetail);
    }
    check("focused control is not disabled", after.activeDisabled !== true, `activeDisabled=${after.activeDisabled}`);
    check("focused control still fully visible", after.activeFullyVisible !== false,
      `visible=${after.activeFullyVisible}, scrollY ${was.scrollY} -> ${after.scrollY}`);
    const buttonDetail = `button top/bottom ${was.buttonTop}/${was.buttonBottom} -> ${after.buttonTop}/${after.buttonBottom} of 900, cards ${was.cards} -> ${after.cards}, rows ${was.rows} -> ${after.rows}`;
    if (was.buttonInViewport) {
      check("submit button still inside the 1280x900 viewport", after.buttonInViewport, buttonDetail);
    } else {
      console.log(`  (submit button was below the fold before the update; ${buttonDetail})`);
    }
    check("typed email and caret kept", after.email === was.email && after.emailCaret === was.emailCaret,
      `"${after.email}" caret ${after.emailCaret}`);
    const wasSelected = was.slots.find(slot => slot.checked)?.start ?? null;
    const nowSelected = after.slots.find(slot => slot.checked)?.start ?? null;
    if (wasSelected === target.start) {
      check("selection of the taken slot was cleared", nowSelected === null, `selected=${nowSelected}`);
      check("banner tells the user the selected time was taken", Boolean(after.banner), after.banner ?? "no banner");
    } else {
      check("own selection kept", nowSelected === wasSelected, `selected=${nowSelected}`);
      check("no error banner", after.banner === null, after.banner ?? "");
      check("polite announcement made", /is now booked/.test(after.announcement), after.announcement);
    }
    console.log(`  slots now disabled: ${after.slots.filter(slot => slot.disabled).map(slot => `${slot.time} [${slot.state}]`).join(", ")}`);
    console.log(`  log: ${JSON.stringify(log.map(entry => `+${entry.at - submittedAt}ms ${entry.type} ${entry.detail}`))}`);
  }

  // --- control: tab without a token must stay stale -----------------------------------
  const staleState = await noToken.evaluate(`__lu.snapshot()`);
  console.log(`\n=== ${noToken.name} ===`);
  const staleTarget = staleState.slots.find(slot => slot.start === target.start);
  check("control: slot still shows Available (proves the change above came from the push)",
    staleTarget?.state === "Available" && !staleTarget?.disabled,
    `${staleTarget?.state}; status: ${staleState.status}`);

  // --- stale tab tries the slot just before the booking (its cleanup time now collides) ---
  const staleBeforeTarget = staleState.slots.find(slot => slot.start === beforeTarget?.start);
  if (staleBeforeTarget && !staleBeforeTarget.disabled) {
    console.log(`  stale tab reserves ${staleBeforeTarget.time} (cleanup would run into the new booking)`);
    await noToken.click(noToken.slotLabel(staleState.slots.indexOf(staleBeforeTarget)));
    await noToken.click(`document.getElementById("customer-email")`);
    await noToken.cdp("Input.insertText", { text: "junie-stale-tab-check@example.org" });
    await noToken.evaluate(`document.getElementById("submit-booking-btn").focus()`);
    await noToken.cdp("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: "\r" });
    await noToken.cdp("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    let rejected = null;
    for (let attempt = 0; attempt < 40; attempt++) {
      await sleep(250);
      rejected = await noToken.evaluate(`__lu.snapshot()`);
      if (rejected.banner || rejected.success) break;
    }
    await sleep(1000);
    rejected = await noToken.evaluate(`__lu.snapshot()`);
    check("stale tab: server rejects the overlapping booking", Boolean(rejected.banner) && !rejected.success,
      `banner: ${rejected.banner}; success: ${rejected.success}`);
    const rejectedBeforeTarget = rejected.slots.find(slot => slot.start === beforeTarget.start);
    const rejectedTarget = rejected.slots.find(slot => slot.start === target.start);
    check("stale tab: rejected slot is disabled", rejectedBeforeTarget?.disabled, rejectedBeforeTarget?.state);
    check("stale tab: focus is on an available slot", /^slot\[/.test(rejected.active ?? "") && rejected.activeDisabled !== true,
      `active=${rejected.active}`);
    check("stale tab: booked slot now shown as taken after the refresh", rejectedTarget?.disabled,
      rejectedTarget?.state);
  } else {
    console.log("  (slot before the booking is not available in the stale tab; 409 path not exercised)");
  }

  // --- compare with what a fresh page load shows --------------------------------------
  const fresh = await openClient("fresh load after the booking");
  const freshState = await fresh.evaluate(`__lu.snapshot()`);
  const freshEnabled = new Set(freshState.slots.filter(slot => !slot.disabled).map(slot => slot.start));
  console.log(`\n=== fresh load after the booking ===`);
  console.log(`  slots listed: ${freshState.slots.length}; listed starts: ${freshState.slots.map(slot => slot.time).join(", ")}`);
  for (const client of [booker, ...observers, noToken]) {
    const state = await client.evaluate(`__lu.snapshot()`);
    const wronglyEnabled = state.slots.filter(slot => !slot.disabled && !freshEnabled.has(slot.start)).map(slot => slot.time);
    const wronglyDisabled = state.slots.filter(slot => slot.disabled && freshEnabled.has(slot.start)).map(slot => slot.time);
    check(`${client.name}: bookable slots match a fresh load`, wronglyEnabled.length === 0 && wronglyDisabled.length === 0,
      `still enabled but not offered by the API: [${wronglyEnabled.join(", ")}]; disabled but offered: [${wronglyDisabled.join(", ")}]`);
  }
  }
} catch (error) {
  console.log(`ERROR ${error.stack ?? error}`);
  failures.push("script error");
} finally {
  if (!devTokens && clusterMemberId) {
    try {
      const cleanupResponse = await fetch(`${originA}/admin/tenants/${tenantId}/members`, {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-Admin-Key": clusterAdminKey },
        body: JSON.stringify({ userId: clusterMemberId, role: "Member", isActive: false })
      });
      if (!cleanupResponse.ok) console.log(`WARN  test membership cleanup failed with HTTP ${cleanupResponse.status}`);
    } catch (error) {
      console.log(`WARN  test membership cleanup failed: ${error.message}`);
    }
  }
  ws.close();
  chrome.kill();
  await sleep(500);
  fs.rmSync(profile, { recursive: true, force: true });
}
console.log(`\n${failures.length === 0 ? "ALL CHECKS PASSED" : `${failures.length} CHECK(S) FAILED`}`);
process.exit(failures.length === 0 ? 0 : 1);
