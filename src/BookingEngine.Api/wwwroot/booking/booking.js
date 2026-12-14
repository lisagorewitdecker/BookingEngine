(() => {
  "use strict";

  const query = new URLSearchParams(window.location.search);
  const tenantId = (query.get("tenantId") ?? "").trim();
  const resourceId = (query.get("resourceId") ?? "").trim();
  const hasExplicitDate = Boolean(query.get("date"));
  let requestedDate = query.get("date") || formatLocalDate(new Date());
  const browserTimeZone = Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC";
  let displayTimeZone = browserTimeZone;
  let tenantDateInitialized = hasExplicitDate;
  const slotMinutes = Number.parseInt(query.get("slotMinutes") ?? "30", 10);
  const resourceName = (query.get("resourceName") ?? "").trim();
  const tokenStorageKey = `bookingengine.access-token.${tenantId}`;
  const isValidTenantId = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(tenantId);
  const isValidResourceId = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(resourceId);

  const form = document.getElementById("booking-form");
  const slotGrid = document.getElementById("slot-grid");
  const slotFieldset = document.getElementById("slot-fieldset");
  const slotLegend = document.getElementById("slot-legend");
  const slotEmpty = document.getElementById("slot-empty");
  const dateInput = document.getElementById("booking-date");
  const submitButton = document.getElementById("submit-booking-btn");
  const emailInput = document.getElementById("customer-email");
  const banner = document.getElementById("form-error-banner");
  const successMessage = document.getElementById("booking-success");
  const announcements = document.getElementById("availability-announcements");
  const statusText = document.getElementById("live-sync-status");
  const statusRegion = document.querySelector(".connection-status");
  const dashboardNavigation = document.getElementById("dashboard-navigation");
  const dashboardLink = document.getElementById("dashboard-link");

  const slotRecords = new Map();
  const seenEvents = new Set();
  const ownBookingIds = new Set();
  const occupiedIntervals = [];
  const queuedEvents = [];
  const focusRingClearance = 8;
  let connection = null;
  let submitting = false;
  let lastRequest = null;
  let latestSlotsRequest = 0;

  const fieldRegistry = {
    customerEmail: {
      control: emailInput,
      errorEl: document.getElementById("email-error"),
      hintIds: ["email-hint"]
    },
    timeSlot: {
      getControls: () => Array.from(form.querySelectorAll('input[name="timeSlot"]')),
      errorEl: document.getElementById("slot-error"),
      hintIds: ["slot-group-hint"]
    }
  };

  function formatLocalDate(date) {
    const year = date.getFullYear();
    const month = String(date.getMonth() + 1).padStart(2, "0");
    const day = String(date.getDate()).padStart(2, "0");
    return `${year}-${month}-${day}`;
  }

  function formatDateInTimeZone(date, timeZone) {
    const parts = new Intl.DateTimeFormat("en-CA", {
      timeZone,
      year: "numeric",
      month: "2-digit",
      day: "2-digit"
    }).formatToParts(date);
    const values = Object.fromEntries(parts.map(part => [part.type, part.value]));
    return `${values.year}-${values.month}-${values.day}`;
  }

  function updateDateBounds() {
    const today = formatDateInTimeZone(new Date(), displayTimeZone);
    const lastBookableDate = new Date(`${today}T12:00:00Z`);
    lastBookableDate.setUTCDate(lastBookableDate.getUTCDate() + 90);
    dateInput.min = today;
    dateInput.max = lastBookableDate.toISOString().slice(0, 10);
  }

  function validatedTimeZone(value) {
    if (typeof value !== "string" || !value) return browserTimeZone;
    try {
      new Intl.DateTimeFormat(undefined, { timeZone: value });
      return value;
    } catch {
      return browserTimeZone;
    }
  }

  function normalizeGuid(value) {
    return String(value ?? "").toLowerCase();
  }

  function syncDescribedBy(element, ids) {
    const uniqueIds = Array.from(new Set(ids.filter(Boolean)));
    if (uniqueIds.length === 0) {
      element.removeAttribute("aria-describedby");
    } else {
      element.setAttribute("aria-describedby", uniqueIds.join(" "));
    }
  }

  function controlsFor(field) {
    return field.control ? [field.control] : field.getControls();
  }

  function setFieldError(fieldKey, message) {
    const field = fieldRegistry[fieldKey];
    if (!field) return;

    field.errorEl.textContent = message;
    field.errorEl.hidden = false;
    const controls = controlsFor(field).filter(control => fieldKey !== "timeSlot" || !control.disabled);
    for (const control of controls) {
      control.setAttribute("aria-invalid", "true");
      syncDescribedBy(control, [...field.hintIds, field.errorEl.id]);
    }
  }

  function clearFieldError(fieldKey) {
    const field = fieldRegistry[fieldKey];
    if (!field) return;

    field.errorEl.textContent = "";
    field.errorEl.hidden = true;
    for (const control of controlsFor(field)) {
      control.setAttribute("aria-invalid", "false");
      syncDescribedBy(control, field.hintIds);
    }
  }

  function clearAllErrors() {
    for (const key of Object.keys(fieldRegistry)) clearFieldError(key);
    banner.textContent = "";
    banner.hidden = true;
  }

  function isFullyVisible(element) {
    const rect = element.getBoundingClientRect();
    return rect.top >= 0 && rect.left >= 0 &&
      rect.bottom <= window.innerHeight && rect.right <= document.documentElement.clientWidth;
  }

  function keepFormControlsVisible(update) {
    const focusedControl = document.activeElement;
    const focusWasVisible = form.contains(focusedControl) && isFullyVisible(focusedControl);
    // Not on the first render: filling the empty grid must not scroll a freshly loaded page
    const submitWasVisible = slotGrid.childElementCount > 0 && isFullyVisible(submitButton);
    update();
    if (submitWasVisible && !isFullyVisible(submitButton)) {
      submitButton.scrollIntoView({ block: "nearest", inline: "nearest", behavior: "instant" });
    }
    // The focused control goes last, so it wins when both cannot fit in the viewport
    if (focusWasVisible && document.activeElement === focusedControl && !isFullyVisible(focusedControl)) {
      focusedControl.scrollIntoView({ block: "nearest", inline: "nearest", behavior: "instant" });
    }
  }

  function ensureSlotCardVisible(input) {
    if (!(input instanceof HTMLInputElement)) return;

    const card = input.closest(".slot-option")?.querySelector(".slot-label") ?? input;
    requestAnimationFrame(() => {
      if (document.activeElement !== input) return;

      card.scrollIntoView({ block: "nearest", inline: "nearest", behavior: "instant" });
      const rect = card.getBoundingClientRect();
      if (rect.height + 2 * focusRingClearance > window.innerHeight) return;

      if (rect.top < focusRingClearance) {
        window.scrollBy({ top: rect.top - focusRingClearance, behavior: "instant" });
      } else if (rect.bottom > window.innerHeight - focusRingClearance) {
        window.scrollBy({ top: rect.bottom - (window.innerHeight - focusRingClearance), behavior: "instant" });
      }
    });
  }

  function ensureBannerVisible() {
    requestAnimationFrame(() => {
      if (document.activeElement !== banner) return;

      const rect = banner.getBoundingClientRect();
      if (rect.height + 2 * focusRingClearance > window.innerHeight) {
        window.scrollBy({ top: rect.top - focusRingClearance, behavior: "instant" });
        return;
      }

      banner.scrollIntoView({ block: "nearest", inline: "nearest", behavior: "instant" });
      const settledRect = banner.getBoundingClientRect();
      if (settledRect.top < focusRingClearance) {
        window.scrollBy({ top: settledRect.top - focusRingClearance, behavior: "instant" });
      } else if (settledRect.bottom > window.innerHeight - focusRingClearance) {
        window.scrollBy({ top: settledRect.bottom - (window.innerHeight - focusRingClearance), behavior: "instant" });
      }
    });
  }

  function showBannerError(message, moveFocus = false) {
    keepFormControlsVisible(() => {
      banner.textContent = message;
      banner.hidden = false;
    });
    if (moveFocus) banner.focus();
  }

  function hideBanner() {
    banner.textContent = "";
    banner.hidden = true;
  }

  function setConnectionStatus(message, connected = null) {
    keepFormControlsVisible(() => {
      statusText.textContent = message;
      if (connected === null) {
        statusRegion.removeAttribute("data-connected");
      } else {
        statusRegion.dataset.connected = String(connected);
      }
    });
  }

  function announce(message) {
    announcements.textContent = "";
    window.requestAnimationFrame(() => {
      announcements.textContent = message;
    });
  }

  function slotKey(startTime) {
    const timestamp = Date.parse(startTime);
    return Number.isNaN(timestamp) ? String(startTime) : String(timestamp);
  }

  function formatSlotTime(startTime, endTime) {
    const formatter = new Intl.DateTimeFormat(undefined, {
      timeZone: displayTimeZone,
      hour: "numeric",
      minute: "2-digit"
    });
    return `${formatter.format(new Date(startTime))} – ${formatter.format(new Date(endTime))}`;
  }

  function overlaps(startA, endA, startB, endB) {
    return Date.parse(startA) < Date.parse(endB) && Date.parse(endA) > Date.parse(startB);
  }

  function isOccupied(record) {
    return occupiedIntervals.some(interval =>
      normalizeGuid(interval.resourceId) === normalizeGuid(resourceId) &&
      overlaps(record.startTime, record.endTime, interval.startUtc, interval.endUtc));
  }

  function getSelectedInput() {
    return form.querySelector('input[name="timeSlot"]:checked');
  }

  function findFirstEnabledSlot() {
    return Array.from(form.querySelectorAll('input[name="timeSlot"]'))
      .find(input => !input.disabled && input.getAttribute("aria-disabled") !== "true") ?? null;
  }

  function findSlotInput(key) {
    return Array.from(slotGrid.querySelectorAll('input[name="timeSlot"]'))
      .find(input => slotKey(input.value) === key) ?? null;
  }

  function focusedSlotKey() {
    const active = document.activeElement;
    return active instanceof HTMLInputElement && active.name === "timeSlot" && slotGrid.contains(active)
      ? slotKey(active.value)
      : null;
  }

  function findRecoverySlot(key) {
    const origin = Number(key);
    const inputs = Array.from(slotGrid.querySelectorAll('input[name="timeSlot"]'))
      .filter(input => !input.disabled && input.getAttribute("aria-disabled") !== "true");
    const later = inputs.find(input => Date.parse(input.value) > origin);
    if (later) return later;

    for (let index = inputs.length - 1; index >= 0; index--) {
      if (Date.parse(inputs[index].value) < origin) return inputs[index];
    }
    return null;
  }

  // A slot that is disabled or re-rendered while it has focus drops focus to <body>. Put focus back on the
  // same slot when it is still available, otherwise on the nearest available slot (it is focused, not
  // selected), otherwise on the email field or the submit button.
  function restoreSlotFocus(key) {
    if (!key) return;
    const current = findSlotInput(key);
    const active = document.activeElement;
    const currentUnavailable = current && (current.disabled || current.getAttribute("aria-disabled") === "true");
    const focusLost = !active || active === document.body || active === current && currentUnavailable ||
      !active.isConnected || active.disabled === true;
    if (!focusLost) return;

    if (current && !currentUnavailable) {
      if (active !== current) current.focus();
      return;
    }
    (findRecoverySlot(key) ?? (emailInput.disabled ? submitButton : emailInput)).focus();
  }

  function createSlotOption() {
    const option = document.createElement("div");
    option.className = "slot-option";

    const input = document.createElement("input");
    input.className = "slot-input";
    input.type = "radio";
    input.name = "timeSlot";
    input.setAttribute("aria-invalid", "false");

    const label = document.createElement("label");
    label.className = "slot-label";

    const time = document.createElement("span");
    time.className = "slot-time";

    const state = document.createElement("span");
    state.className = "slot-state";

    label.append(time, state);
    option.append(input, label);
    return option;
  }

  function updateSlotOption(option, record) {
    const booked = record.booked || isOccupied(record);
    const unavailable = !booked && record.unavailable;
    const input = option.querySelector(".slot-input");
    const label = option.querySelector(".slot-label");
    option.className = `slot-option${booked ? " slot-option--booked" : unavailable ? " slot-option--unavailable" : ""}`;
    option.dataset.slotId = record.startTime;
    input.id = `slot-${slotKey(record.startTime)}`;
    input.value = record.startTime;
    input.dataset.start = record.startTime;
    input.dataset.end = record.endTime;
    input.disabled = booked || unavailable;
    input.removeAttribute("aria-disabled");
    input.setAttribute("aria-invalid", "false");
    syncDescribedBy(input, fieldRegistry.timeSlot.hintIds);
    label.htmlFor = input.id;
    option.querySelector(".slot-time").textContent = formatSlotTime(record.startTime, record.endTime);
    option.querySelector(".slot-state").textContent = booked ? "Booked" : unavailable ? "Unavailable" : "Available";
  }

  function renderSlots(preferredSelection = null) {
    const records = Array.from(slotRecords.values())
      .sort((left, right) => Date.parse(left.startTime) - Date.parse(right.startTime));

    records.forEach((record, index) => {
      const key = slotKey(record.startTime);
      let option = Array.from(slotGrid.children)
        .find(child => slotKey(child.dataset.slotId) === key);
      if (!option) option = createSlotOption();
      updateSlotOption(option, record);

      const current = slotGrid.children[index] ?? null;
      if (current !== option) slotGrid.insertBefore(option, current);
    });

    while (slotGrid.children.length > records.length) {
      slotGrid.lastElementChild.remove();
    }

    for (const input of slotGrid.querySelectorAll('input[name="timeSlot"]')) {
      input.checked = Boolean(preferredSelection && slotKey(input.value) === preferredSelection && !input.disabled);
    }
    slotEmpty.hidden = records.some(record => !record.booked && !record.unavailable && !isOccupied(record));
  }

  function refreshSlotGrid(preferredSelection = null) {
    const focusedSlot = focusedSlotKey();
    keepFormControlsVisible(() => renderSlots(preferredSelection));
    restoreSlotFocus(focusedSlot);
  }

  function updateSlotAsBooked(input, preserveFocusedInput = false) {
    if (!input) return;
    const record = slotRecords.get(slotKey(input.value));
    if (record) {
      record.booked = true;
      record.unavailable = false;
    }
    input.checked = false;
    const retainFocus = preserveFocusedInput && document.activeElement === input;
    input.disabled = !retainFocus;
    if (retainFocus) {
      input.setAttribute("aria-disabled", "true");
    } else {
      input.removeAttribute("aria-disabled");
    }
    input.setAttribute("aria-invalid", "false");
    const option = input.closest(".slot-option");
    if (option) {
      option.classList.add("slot-option--booked");
      const state = option.querySelector(".slot-state");
      if (state) state.textContent = "Booked";
    }
  }

  function updateSlotAsUnavailable(input) {
    if (!input) return;
    const record = slotRecords.get(slotKey(input.value));
    if (record) {
      record.unavailable = true;
      record.booked = false;
    }
    input.checked = false;
    input.disabled = true;
    input.setAttribute("aria-invalid", "false");
    const option = input.closest(".slot-option");
    if (option) {
      option.classList.add("slot-option--unavailable");
      const state = option.querySelector(".slot-state");
      if (state) state.textContent = "Unavailable";
    }
  }

  function addOccupiedInterval(resource, startUtc, endUtc, bookingId) {
    if (!startUtc || !endUtc || normalizeGuid(resource) !== normalizeGuid(resourceId)) return;
    if (occupiedIntervals.some(interval => interval.bookingId && interval.bookingId === bookingId)) return;
    occupiedIntervals.push({ resourceId: resource, startUtc, endUtc, bookingId });
  }

  async function loadSlots({ preserveSelection = true, announceUnavailableSelection = false } = {}) {
    const requestId = ++latestSlotsRequest;
    const utcOffsetMinutes = -new Date(`${requestedDate}T12:00:00`).getTimezoneOffset();
    const params = new URLSearchParams({
      resourceId,
      date: requestedDate,
      slotMinutes: String(slotMinutes),
      utcOffsetMinutes: String(utcOffsetMinutes)
    });

    try {
      const response = await fetch(`/api/availability/slots?${params}`, {
        headers: { "X-Tenant-Id": tenantId },
        credentials: "same-origin"
      });
      if (!response.ok) {
        const problem = await readProblem(response);
        throw new Error(problem?.detail || `Availability could not be loaded (HTTP ${response.status}).`);
      }

      const result = await response.json();
      // A newer request is in flight and will render the current state
      if (requestId !== latestSlotsRequest) return true;

      // Read selection and focus only now, so changes made while the request was in flight are kept
      const oldSelection = preserveSelection ? getSelectedInput() : null;
      const selectedKey = oldSelection ? slotKey(oldSelection.value) : null;
      displayTimeZone = validatedTimeZone(result.timeZone);
      updateDateBounds();
      if (!tenantDateInitialized) {
        tenantDateInitialized = true;
        const tenantDate = formatDateInTimeZone(new Date(), displayTimeZone);
        if (tenantDate !== requestedDate) {
          requestedDate = tenantDate;
          dateInput.value = requestedDate;
          return loadSlots({ preserveSelection: false });
        }
      }

      const incomingKeys = new Set();
      const incomingRecords = [];
      for (const slot of result.slots ?? []) {
        const startTime = slot.startTime;
        const endTime = slot.endTime;
        if (!startTime || !endTime) continue;
        const key = slotKey(startTime);
        incomingKeys.add(key);
        const record = slotRecords.get(key) ?? { startTime, endTime, booked: false, unavailable: false };
        record.startTime = startTime;
        record.endTime = endTime;
        record.unavailable = false;
        if (!isOccupied(record)) record.booked = false;
        slotRecords.set(key, record);
        incomingRecords.push(record);
      }

      for (const [key, record] of slotRecords) {
        if (!incomingKeys.has(key)) {
          const superseded = incomingRecords.some(incoming =>
            overlaps(record.startTime, record.endTime, incoming.startTime, incoming.endTime));
          if (superseded) {
            slotRecords.delete(key);
          } else {
            record.unavailable = !record.booked && !isOccupied(record);
          }
        }
      }

      refreshSlotGrid(selectedKey);
      const selectionStillAvailable = selectedKey && Array.from(slotGrid.querySelectorAll('input[name="timeSlot"]'))
        .some(input => slotKey(input.value) === selectedKey && !input.disabled);
      if (selectedKey && !selectionStillAvailable) {
        if (announceUnavailableSelection) {
          showBannerError("Your selected time is no longer available. Please choose another slot.");
        }
      }
      slotLegend.textContent = `Select a time slot (${formatDateLabel(requestedDate)}, ${displayTimeZone})`;
      slotEmpty.hidden = Array.from(slotRecords.values()).some(record =>
        !record.booked && !record.unavailable && !isOccupied(record));
      return true;
    } catch (error) {
      if (requestId !== latestSlotsRequest) return true;
      const selected = getSelectedInput();
      refreshSlotGrid(selected ? slotKey(selected.value) : null);
      showBannerError(error.message || "Availability could not be loaded. Please try again.");
      slotEmpty.hidden = true;
      return false;
    }
  }

  function formatDateLabel(value) {
    return new Intl.DateTimeFormat(undefined, {
      dateStyle: "medium",
      timeZone: displayTimeZone
    }).format(new Date(`${value}T12:00:00Z`));
  }

  async function readProblem(response) {
    try {
      return await response.json();
    } catch {
      return null;
    }
  }

  function validateClientSide() {
    let firstInvalid = null;
    const selected = getSelectedInput();
    if (!selected || selected.disabled || selected.getAttribute("aria-disabled") === "true") {
      setFieldError("timeSlot", "Please select an available time slot.");
      firstInvalid = findFirstEnabledSlot() ?? slotFieldset;
    } else {
      clearFieldError("timeSlot");
    }

    const email = emailInput.value.trim();
    if (!email) {
      setFieldError("customerEmail", "Confirmation email is required.");
      firstInvalid ??= emailInput;
    } else if (!emailInput.checkValidity()) {
      setFieldError("customerEmail", "Enter a valid email address (for example, name@example.com).");
      firstInvalid ??= emailInput;
    } else {
      clearFieldError("customerEmail");
    }
    return firstInvalid;
  }

  function applyApi400ProblemDetails(problem) {
    const fieldErrors = problem?.errors && typeof problem.errors === "object" ? problem.errors : null;
    let firstTarget = null;
    if (fieldErrors) {
      for (const [rawKey, messages] of Object.entries(fieldErrors)) {
        const normalized = rawKey.split(".").pop()?.toLowerCase();
        const message = Array.isArray(messages) ? messages.join(" ") : String(messages ?? "");
        if (!message) continue;
        if (normalized === "customeremail" || normalized === "email") {
          setFieldError("customerEmail", message);
          firstTarget ??= emailInput;
        } else if (["startutc", "endutc", "slot", "timeslot"].includes(normalized)) {
          setFieldError("timeSlot", message);
          firstTarget ??= findFirstEnabledSlot() ?? slotFieldset;
        }
      }
    }

    showBannerError(problem?.detail || problem?.title || "Please check the highlighted fields and try again.");
    return firstTarget ?? banner;
  }

  async function handleSlotConflict(problem, submittedStart) {
    const input = Array.from(form.querySelectorAll('input[name="timeSlot"]'))
      .find(candidate => slotKey(candidate.value) === slotKey(submittedStart));
    // The slot itself may be booked or only blocked by a neighbouring booking's cleanup time; the page
    // cannot tell which, so it is labelled "Unavailable" rather than "Booked".
    updateSlotAsUnavailable(input);

    const message = problem?.detail || "That time slot was just booked by someone else. Please choose another slot.";
    setFieldError("timeSlot", message);
    showBannerError(message);
    // Other slots may have become unbookable too (the booking's cleanup time blocks its neighbours)
    const slotsLoaded = await loadSlots({ preserveSelection: false });
    setFieldError("timeSlot", message);
    if (!slotsLoaded) showBannerError(message);
    return findRecoverySlot(slotKey(submittedStart)) ?? slotFieldset;
  }

  async function handleDomainProblem(problem, submittedStart) {
    const code = String(problem?.code ?? "");
    const detail = problem?.detail || "The selected booking cannot be completed. Please review your selection.";
    if (code === "booking.insufficient_lead_time" || code === "booking.outside_operating_hours") {
      const input = Array.from(form.querySelectorAll('input[name="timeSlot"]'))
        .find(candidate => slotKey(candidate.value) === slotKey(submittedStart));
      updateSlotAsUnavailable(input);
      const nextStep = code === "booking.insufficient_lead_time"
        ? "Please choose a later time slot."
        : "Please choose another time slot.";
      const message = `${detail} ${nextStep}`;
      setFieldError("timeSlot", message);
      showBannerError(message);
      const slotsLoaded = await loadSlots({ preserveSelection: false });
      setFieldError("timeSlot", message);
      if (!slotsLoaded) showBannerError(message);
      return findFirstEnabledSlot() ?? slotFieldset;
    }

    if (code.startsWith("booking.") && code !== "booking.resource_not_found") {
      setFieldError("timeSlot", detail);
    }
    showBannerError(detail);
    return code.startsWith("booking.") && code !== "booking.resource_not_found"
      ? findFirstEnabledSlot() ?? slotFieldset
      : banner;
  }

  function createIdempotencyKey() {
    if (window.crypto?.randomUUID) return window.crypto.randomUUID();
    return `${Date.now()}-${Math.random().toString(16).slice(2)}`;
  }

  function setSubmitting(value) {
    submitting = value;
    submitButton.setAttribute("aria-disabled", String(value));
    form.setAttribute("aria-busy", String(value));
  }

  async function submitBooking(event) {
    event.preventDefault();
    if (submitting) return;
    clearAllErrors();
    successMessage.hidden = true;

    const invalidTarget = validateClientSide();
    if (invalidTarget) {
      invalidTarget.focus();
      return;
    }

    const selectedSlot = getSelectedInput();
    const payload = {
      resourceId,
      customerEmail: emailInput.value.trim(),
      startUtc: new Date(selectedSlot.dataset.start).toISOString(),
      endUtc: new Date(selectedSlot.dataset.end).toISOString()
    };
    const serializedPayload = JSON.stringify(payload);
    if (!lastRequest || lastRequest.payload !== serializedPayload) {
      lastRequest = { payload: serializedPayload, key: createIdempotencyKey() };
    }

    setSubmitting(true);
    try {
      const response = await fetch("/api/bookings", {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "X-Tenant-Id": tenantId,
          "Idempotency-Key": lastRequest.key
        },
        body: serializedPayload,
        credentials: "same-origin"
      });

      if (response.ok) {
        const booking = await response.json();
        ownBookingIds.add(normalizeGuid(booking.bookingId));
        addOccupiedInterval(resourceId, booking.startUtc ?? payload.startUtc, booking.occupiedEndUtc ?? payload.endUtc, normalizeGuid(booking.bookingId));
        markIntervalBooked(resourceId, booking.startUtc ?? payload.startUtc, booking.occupiedEndUtc ?? payload.endUtc);
        keepFormControlsVisible(() => {
          successMessage.textContent = "Your booking request was submitted successfully.";
          successMessage.hidden = false;
          hideBanner();
        });
        lastRequest = null;
        void loadSlots({ preserveSelection: false });
        return;
      }

      const problem = await readProblem(response);
      let focusTarget = banner;
      if (response.status === 400) {
        focusTarget = applyApi400ProblemDetails(problem);
      } else if (response.status === 409 && problem?.code === "booking.slot_conflict") {
        focusTarget = await handleSlotConflict(problem, payload.startUtc);
      } else if (response.status === 422) {
        focusTarget = await handleDomainProblem(problem, payload.startUtc);
      } else {
        showBannerError(problem?.detail || "Unable to complete your reservation right now. Please try again.");
      }
      focusTarget.focus();
      // A server error can follow a booking that was saved, so keep the key: the next attempt replays it.
      if (response.status < 500) lastRequest = null;
    } catch {
      showBannerError("Network error while reserving your slot. Check your connection and try again.", true);
    } finally {
      setSubmitting(false);
      for (const eventMessage of queuedEvents.splice(0)) handleBookingUpdate(eventMessage);
    }
  }

  function markIntervalBooked(resource, startUtc, endUtc) {
    for (const input of Array.from(form.querySelectorAll('input[name="timeSlot"]'))) {
      if (normalizeGuid(resource) === normalizeGuid(resourceId) &&
          overlaps(input.dataset.start, input.dataset.end, startUtc, endUtc)) {
        updateSlotAsBooked(input, true);
      }
    }
  }

  function extractBooking(envelope) {
    if (!envelope || !envelope.payload) return null;
    if (typeof envelope.payload === "string") {
      try {
        return JSON.parse(envelope.payload);
      } catch {
        return null;
      }
    }
    return envelope.payload;
  }

  function handleBookingUpdate(envelope) {
    const messageId = normalizeGuid(envelope?.outboxMessageId ?? envelope?.messageId);
    if (messageId && seenEvents.has(messageId)) return;
    if (messageId) seenEvents.add(messageId);

    const booking = extractBooking(envelope);
    if (!booking || normalizeGuid(booking.resourceId) !== normalizeGuid(resourceId)) return;
    const bookingId = normalizeGuid(booking.bookingId);
    const isCancellation = String(envelope?.eventType ?? "").endsWith("BookingCancelledEvent");
    if (isCancellation) {
      if (bookingId) {
        const occupiedIndex = occupiedIntervals.findIndex(interval =>
          normalizeGuid(interval.bookingId) === bookingId);
        if (occupiedIndex >= 0) occupiedIntervals.splice(occupiedIndex, 1);
      }
      void loadSlots({ preserveSelection: true });
      announce("A time slot became available.");
      return;
    }

    if (bookingId && ownBookingIds.has(bookingId)) return;
    if (!booking.startUtc || !booking.endUtc) return;

    const startsOnRequestedDate = formatDateInTimeZone(new Date(booking.startUtc), displayTimeZone) === requestedDate;
    const endsOnRequestedDate = formatDateInTimeZone(new Date(new Date(booking.endUtc).getTime() - 1), displayTimeZone) === requestedDate;
    if (!startsOnRequestedDate && !endsOnRequestedDate) return;

    const selected = getSelectedInput();
    const selectionWasTaken = selected && overlaps(
      selected.dataset.start,
      selected.dataset.end,
      booking.startUtc,
      booking.endUtc);

    addOccupiedInterval(booking.resourceId, booking.startUtc, booking.endUtc, bookingId);
    markIntervalBooked(booking.resourceId, booking.startUtc, booking.endUtc);

    if (selectionWasTaken) {
      clearFieldError("timeSlot");
      showBannerError("The selected time was just booked by someone else. Please choose another slot.");
    } else {
      const matching = Array.from(slotRecords.values()).find(record =>
        overlaps(record.startTime, record.endTime, booking.startUtc, booking.endUtc));
      announce(`${matching ? formatSlotTime(matching.startTime, matching.endTime) : "A time slot"} is now booked.`);
    }

    // The event only names the booked window. Slots whose cleanup time would run into it are no longer
    // bookable either, so sync with the server, which applies the resource's buffer.
    void loadSlots({ preserveSelection: true, announceUnavailableSelection: true });
  }

  function wireSignalREvents(hubConnection) {
    hubConnection.on("BookingUpdated", envelope => {
      if (submitting) {
        queuedEvents.push(envelope);
      } else {
        handleBookingUpdate(envelope);
      }
    });

    hubConnection.onreconnecting(() => {
      setConnectionStatus("Reconnecting to live availability updates…", false);
    });

    hubConnection.onreconnected(async () => {
      setConnectionStatus("Live updates connected", true);
      await loadSlots({ preserveSelection: true, announceUnavailableSelection: true });
    });

    hubConnection.onclose(() => {
      setConnectionStatus("Live updates paused; refresh to sync slots", false);
    });
  }

  function takeTokenFromFragment() {
    const fragment = new URLSearchParams(window.location.hash.slice(1));
    const fragmentToken = fragment.get("access_token");
    if (fragmentToken) {
      try {
        window.sessionStorage.setItem(tokenStorageKey, fragmentToken);
      } catch {
        return null;
      }
      window.history.replaceState(null, "", `${window.location.pathname}${window.location.search}`);
    }

    try {
      return window.sessionStorage.getItem(tokenStorageKey);
    } catch {
      return null;
    }
  }

  function updateDashboardLink() {
    const dashboardParameters = new URLSearchParams();
    if (isValidTenantId) dashboardParameters.set("tenantId", tenantId);
    dashboardLink.href = `/dashboard/${dashboardParameters.toString() ? `?${dashboardParameters}` : ""}`;

    let storedToken = null;
    try {
      storedToken = window.sessionStorage.getItem(tokenStorageKey);
    } catch {
      // The dashboard remains available for invalid booking URLs even when storage is disabled.
    }
    let hasMemberToken = false;
    if (storedToken) {
      const tokenParts = storedToken.trim().split(".");
      if (tokenParts.length === 3 && tokenParts[1]) {
        try {
          let encodedClaims = tokenParts[1].replace(/-/g, "+").replace(/_/g, "/");
          encodedClaims += "=".repeat((4 - encodedClaims.length % 4) % 4);
          const claims = JSON.parse(window.atob(encodedClaims));
          const tenantTokenClaim = claims?.tenant_id ?? claims?.tenantId;
          const tenantMatches = value => Array.isArray(value)
            ? value.some(tenantMatches)
            : typeof value === "string" && value.toLowerCase() === tenantId.toLowerCase();
          hasMemberToken = tenantMatches(tenantTokenClaim);
        } catch {
          // Ignore malformed stored tokens; the dashboard validates them on sign-in.
        }
      }
    }
    const showDashboardNavigation = !isValidTenantId || !isValidResourceId || hasMemberToken;
    dashboardNavigation.hidden = !showDashboardNavigation;
    dashboardNavigation.parentElement.classList.toggle("has-dashboard-navigation", showDashboardNavigation);
  }

  async function connectToHub() {
    const token = takeTokenFromFragment();
    updateDashboardLink();
    if (!token) {
      setConnectionStatus("Live updates unavailable; no access token was provided", false);
      return;
    }
    if (!window.signalR) {
      setConnectionStatus("Live updates unavailable; the SignalR client did not load", false);
      return;
    }

    const hubUrl = new URL("/hubs/bookings", window.location.origin);
    hubUrl.searchParams.set("tenantId", tenantId);
    connection = new signalR.HubConnectionBuilder()
      .withUrl(hubUrl.toString(), { accessTokenFactory: () => token })
      .withAutomaticReconnect()
      .build();
    wireSignalREvents(connection);

    try {
      await connection.start();
      setConnectionStatus("Live updates connected", true);
    } catch {
      setConnectionStatus("Could not connect to live availability updates", false);
    }
  }

  function initialize() {
    document.getElementById("resource-description").textContent = resourceName || "Choose an available time and enter your confirmation email.";
    dateInput.value = requestedDate;
    updateDateBounds();
    updateDashboardLink();
    banner.addEventListener("focusin", ensureBannerVisible);
    slotGrid.addEventListener("focusin", event => {
      if (event.target instanceof HTMLInputElement && event.target.name === "timeSlot") {
        ensureSlotCardVisible(event.target);
      }
    });
    emailInput.addEventListener("input", () => clearFieldError("customerEmail"));
    dateInput.addEventListener("change", () => {
      if (!dateInput.value || dateInput.value === requestedDate) return;
      requestedDate = dateInput.value;
      tenantDateInitialized = true;
      slotRecords.clear();
      refreshSlotGrid(null);
      slotEmpty.hidden = true;
      slotLegend.textContent = `Select a time slot (${formatDateLabel(requestedDate)}, ${displayTimeZone})`;
      clearFieldError("timeSlot");
      hideBanner();
      void loadSlots({ preserveSelection: false });
    });
    form.addEventListener("change", event => {
      if (event.target instanceof HTMLInputElement && event.target.name === "timeSlot") {
        clearFieldError("timeSlot");
        hideBanner();
      }
    });
    form.addEventListener("submit", submitBooking);

    if (!tenantId || !isValidResourceId) {
      showBannerError("This booking page needs a valid tenantId and resourceId in its URL. Return to the dashboard and open a resource booking link.");
      setConnectionStatus("Live updates unavailable; booking configuration is incomplete", false);
      return;
    }
    if (!Number.isInteger(slotMinutes) || slotMinutes < 5 || slotMinutes > 240) {
      showBannerError("slotMinutes must be a whole number between 5 and 240.");
      return;
    }
    if (!/^\d{4}-\d{2}-\d{2}$/.test(requestedDate) || Number.isNaN(Date.parse(`${requestedDate}T00:00:00`))) {
      showBannerError("date must use the YYYY-MM-DD format.");
      return;
    }

    void loadSlots({ preserveSelection: false });
    void connectToHub();
  }

  initialize();
})();