(() => {
    "use strict";

    const days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    const byId = id => document.getElementById(id);
    const signInPanel = byId("sign-in-panel");
    const dashboardPanel = byId("dashboard-panel");
    const signInForm = byId("sign-in-form");
    const bootstrapModal = id => bootstrap.Modal.getOrCreateInstance(byId(id));
    const state = {
        tenantId: "",
        token: "",
        role: "Member",
        resources: [],
        bookings: [],
        nextCursor: null,
        bookingsRequestId: 0,
        tokenExpiresAt: null,
        expiryTimer: null,
        hub: null,
        cancelBookingId: null,
        refreshTimer: null
    };

    function setMessage(id, message, isError = false) {
        const element = byId(id);
        element.textContent = message;
        element.classList.toggle("text-danger", isError);
        element.classList.toggle("text-body-secondary", !isError);
    }

    function accessTokenKey(tenantId) {
        return `bookingengine.access-token.${tenantId}`;
    }

    function readTokenClaims(token) {
        const parts = token.trim().split(".");
        if (parts.length !== 3 || !parts[1]) return null;
        try {
            let encoded = parts[1].replace(/-/g, "+").replace(/_/g, "/");
            encoded += "=".repeat((4 - encoded.length % 4) % 4);
            const bytes = Uint8Array.from(atob(encoded), character => character.charCodeAt(0));
            const claims = JSON.parse(new TextDecoder().decode(bytes));
            return claims && typeof claims === "object" && !Array.isArray(claims) ? claims : null;
        } catch {
            return null;
        }
    }

    function readTokenTenantIds(token) {
        const claims = readTokenClaims(token);
        if (!claims) return [];

        const tenantIds = new Set();
        const addValue = value => {
            if (Array.isArray(value)) {
                for (const item of value) addValue(item);
                return;
            }
            if (typeof value !== "string") return;

            const trimmed = value.trim();
            if (!trimmed) return;
            if (trimmed.startsWith("[")) {
                try {
                    const parsed = JSON.parse(trimmed);
                    if (Array.isArray(parsed)) {
                        addValue(parsed);
                        return;
                    }
                } catch {
                    // Fall through to the same delimited parsing used by the API.
                }
            }

            for (const part of trimmed.split(/[ ,]+/)) {
                const compact = part.replace(/-/g, "");
                if (!/^[0-9a-f]{32}$/i.test(compact)) continue;
                const normalized = compact.toLowerCase();
                const tenantId = `${normalized.slice(0, 8)}-${normalized.slice(8, 12)}-${normalized.slice(12, 16)}-${normalized.slice(16, 20)}-${normalized.slice(20)}`;
                tenantIds.add(tenantId);
            }
        };

        for (const claimType of ["tenant_id", "tenantId", "tenant", "tenants"]) {
            addValue(claims[claimType]);
        }
        return [...tenantIds];
    }

    function resolveTenantId(token, preferredTenantId) {
        if (!readTokenClaims(token)) {
            throw new Error("That does not look like a readable access token. Paste a JWT access token.");
        }

        const tenantIds = readTokenTenantIds(token);
        if (tenantIds.length === 0) {
            throw new Error("The access token does not contain a valid tenant ID.");
        }
        if (tenantIds.length === 1) return tenantIds[0];

        const preferred = readTenantGuid(preferredTenantId);
        if (preferred && tenantIds.includes(preferred)) return preferred;
        throw new Error("This token contains multiple tenant IDs. Open the dashboard link with ?tenantId=<tenant-guid> to choose one.");
    }

    function readTenantGuid(value) {
        if (typeof value !== "string") return null;
        const compact = value.trim().replace(/-/g, "");
        if (!/^[0-9a-f]{32}$/i.test(compact)) return null;
        const normalized = compact.toLowerCase();
        return `${normalized.slice(0, 8)}-${normalized.slice(8, 12)}-${normalized.slice(12, 16)}-${normalized.slice(16, 20)}-${normalized.slice(20)}`;
    }

    function readQueryTenantId() {
        return new URLSearchParams(window.location.search).get("tenantId") || "";
    }

    function rememberTenantInAddress(tenantId) {
        const url = new URL(window.location.href);
        if (url.searchParams.get("tenantId") === tenantId) return;
        url.searchParams.set("tenantId", tenantId);
        history.replaceState(null, "", `${url.pathname}${url.search}`);
    }

    function readTokenExpiry(token) {
        const claims = readTokenClaims(token);
        if (!claims) return null;
        try {
            const expirySeconds = Number(claims.exp);
            return Number.isFinite(expirySeconds) ? expirySeconds * 1000 : null;
        } catch {
            return null;
        }
    }

    function formatRemainingTime(milliseconds) {
        const seconds = Math.max(0, Math.ceil(milliseconds / 1000));
        const hours = Math.floor(seconds / 3600);
        const minutes = Math.floor((seconds % 3600) / 60);
        if (hours > 0) return `${hours}h ${minutes}m`;
        return `${minutes}m ${seconds % 60}s`;
    }

    function updateTokenExpiry() {
        if (state.tokenExpiresAt === null) {
            byId("token-expiry").textContent = "Token expiry unavailable";
            byId("token-warning").classList.add("d-none");
            byId("token-warning").classList.remove("d-flex");
            return;
        }

        const remaining = state.tokenExpiresAt - Date.now();
        if (remaining <= 0) {
            signOut("Your access token has expired. Sign in with a new token to continue.");
            return;
        }

        byId("token-expiry").textContent = `Token expires in ${formatRemainingTime(remaining)}`;
        const showWarning = remaining <= 5 * 60 * 1000;
        byId("token-warning").classList.toggle("d-none", !showWarning);
        byId("token-warning").classList.toggle("d-flex", showWarning);
    }

    function startTokenExpiryTimer() {
        if (state.expiryTimer) window.clearInterval(state.expiryTimer);
        state.expiryTimer = null;
        state.tokenExpiresAt = readTokenExpiry(state.token);
        updateTokenExpiry();
        if (state.tokenExpiresAt !== null) {
            state.expiryTimer = window.setInterval(updateTokenExpiry, 1000);
        }
    }

    function showSignIn(message = "") {
        if (state.expiryTimer) window.clearInterval(state.expiryTimer);
        state.expiryTimer = null;
        state.tokenExpiresAt = null;
        dashboardPanel.classList.add("d-none");
        signInPanel.classList.remove("d-none");
        byId("sign-out").classList.add("d-none");
        byId("live-status").textContent = "Not connected";
        byId("live-status").className = "badge text-bg-secondary";
        byId("sign-in-error").textContent = message;
        byId("token-expiry").textContent = "";
        byId("token-warning").classList.add("d-none");
        byId("token-warning").classList.remove("d-flex");
        setSessionMessage("");
        window.clearTimeout(state.refreshTimer);
        state.refreshTimer = null;
        for (const modalId of ["cancel-modal", "resource-modal", "availability-modal", "replace-token-modal"]) {
            bootstrap.Modal.getInstance(byId(modalId))?.hide();
        }
        if (state.hub) {
            void state.hub.stop();
            state.hub = null;
        }
    }

    function signOut(message) {
        if (state.tenantId) sessionStorage.removeItem(accessTokenKey(state.tenantId));
        state.token = "";
        byId("access-token").value = "";
        showSignIn(message);
    }

    function apiUrl(path) {
        return `/api/dashboard${path}`;
    }

    async function readSession(token, tenantId) {
        const response = await fetch(apiUrl("/session"), {
            headers: {
                Authorization: `Bearer ${token}`,
                "X-Tenant-Id": tenantId
            }
        });
        return response.ok ? response.json() : null;
    }

    function setSessionMessage(message) {
        const element = byId("session-message");
        element.textContent = message;
        element.classList.toggle("d-none", !message);
    }

    function applySession(session) {
        state.role = session.role;
        byId("tenant-name").textContent = session.tenantName;
        byId("tenant-description").textContent = `${session.tenantSlug} · ${session.ianaTimezone}`;
        byId("member-role").textContent = session.role;
        byId("add-resource").classList.toggle("d-none", session.role !== "Admin");
    }

    function renderRoleGatedContent() {
        renderBookings(state.bookings, false);
        renderResources();
    }

    async function api(path, options = {}) {
        const headers = new Headers(options.headers || {});
        headers.set("Authorization", `Bearer ${state.token}`);
        headers.set("X-Tenant-Id", state.tenantId);
        if (options.body && !headers.has("Content-Type")) {
            headers.set("Content-Type", "application/json");
        }

        const response = await fetch(apiUrl(path), { ...options, headers });
        if (response.status === 401) {
            signOut("Your access token is invalid or expired. Sign in with a new token to continue.");
            throw new Error("Your access token is invalid or expired.");
        }

        if (response.status === 403) {
            if (path === "/session") {
                signOut("This token no longer has an active membership in the selected tenant.");
                throw new Error("This token is not authorized for the selected tenant.");
            }

            let session = null;
            try {
                session = await readSession(state.token, state.tenantId);
            } catch {
                session = null;
            }

            if (!session) {
                signOut("Your tenant membership is no longer active. Sign in with an active member token.");
                throw new Error("Your tenant membership is no longer active.");
            }

            applySession(session);
            renderRoleGatedContent();
            const message = `Your current membership role is ${session.role}; dashboard controls have been updated.`;
            setSessionMessage(message);
            throw new Error("The request was not authorized; your session role has been refreshed.");
        }

        if (!response.ok) {
            let detail = `Request failed (${response.status}).`;
            try {
                const problem = await response.json();
                detail = problem.detail || problem.title || detail;
            } catch {
                // Keep the generic status message for a non-ProblemDetails response.
            }
            throw new Error(detail);
        }

        return response.status === 204 ? null : response.json();
    }

    async function startDashboard(token, preferredTenantId = "") {
        const resolvedTenantId = resolveTenantId(token, preferredTenantId);
        state.tenantId = resolvedTenantId;
        state.token = token.trim();
        byId("sign-in-error").textContent = "";

        const session = await api("/session");
        sessionStorage.setItem(accessTokenKey(state.tenantId), state.token);
        rememberTenantInAddress(state.tenantId);
        signInPanel.classList.add("d-none");
        dashboardPanel.classList.remove("d-none");
        byId("sign-out").classList.remove("d-none");
        setSessionMessage("");
        applySession(session);
        startTokenExpiryTimer();
        if (!state.token) return;

        await Promise.all([loadResources(), loadBookings()]);
        await connectToHub();
    }

    async function loadBookings({ append = false } = {}) {
        const requestId = ++state.bookingsRequestId;
        const cursor = append ? state.nextCursor : null;
        const loadMoreButton = byId("load-more-bookings");
        if (append && !cursor) return;
        if (append) {
            loadMoreButton.disabled = true;
        } else {
            state.nextCursor = null;
            loadMoreButton.classList.add("d-none");
            loadMoreButton.disabled = true;
        }

        const params = new URLSearchParams();
        const from = byId("filter-from").value;
        const to = byId("filter-to").value;
        const status = byId("filter-status").value;
        const resourceId = byId("filter-resource").value;
        if (from) params.set("fromUtc", new Date(`${from}T00:00:00`).toISOString());
        if (to) params.set("toUtc", new Date(`${to}T23:59:59.999`).toISOString());
        if (status) params.set("status", status);
        if (resourceId) params.set("resourceId", resourceId);
        if (cursor) params.set("cursor", cursor);

        setMessage("bookings-message", "Loading bookings…");
        try {
            const result = await api(`/bookings?${params.toString()}`);
            if (requestId !== state.bookingsRequestId) return;
            state.bookings = append ? [...state.bookings, ...result.bookings] : result.bookings;
            state.nextCursor = result.nextCursor;
            renderBookings(result.bookings, append);
        } catch (error) {
            if (requestId === state.bookingsRequestId) {
                setMessage("bookings-message", error.message, true);
            }
        } finally {
            if (requestId === state.bookingsRequestId) {
                loadMoreButton.disabled = !state.nextCursor;
            }
        }
    }

    function renderBookings(bookings, append) {
        const body = byId("bookings-table");
        if (!append) body.replaceChildren();
        for (const booking of bookings) {
            const row = document.createElement("tr");
            appendCell(row, new Date(booking.startUtc).toLocaleString());
            appendCell(row, booking.resourceName);
            appendCell(row, booking.customerEmail);
            const statusCell = document.createElement("td");
            const badge = document.createElement("span");
            badge.className = `badge ${booking.status === "Cancelled" ? "text-bg-secondary" : "text-bg-success"}`;
            badge.textContent = booking.status;
            statusCell.append(badge);
            row.append(statusCell);
            appendCell(row, new Date(booking.endUtc).toLocaleString());

            const actions = document.createElement("td");
            if (state.role === "Admin" && booking.status !== "Cancelled" && booking.status !== "Completed") {
                const cancelButton = document.createElement("button");
                cancelButton.type = "button";
                cancelButton.className = "btn btn-outline-danger btn-sm";
                cancelButton.textContent = "Cancel";
                cancelButton.addEventListener("click", () => openCancelModal(booking.bookingId));
                actions.append(cancelButton);
            }
            row.append(actions);
            body.append(row);
        }

        if (!append && bookings.length === 0) {
            const row = document.createElement("tr");
            const cell = document.createElement("td");
            cell.colSpan = 6;
            cell.className = "text-center text-body-secondary py-4";
            cell.textContent = "No bookings match these filters.";
            row.append(cell);
            body.append(row);
        }

        const loadedCount = state.bookings.length;
        setMessage("bookings-message", state.nextCursor
            ? `Showing ${loadedCount} bookings. More are available.`
            : `${loadedCount} booking${loadedCount === 1 ? "" : "s"}.`);
        byId("load-more-bookings").classList.toggle("d-none", !state.nextCursor);
    }

    function appendCell(row, text) {
        const cell = document.createElement("td");
        cell.textContent = text;
        row.append(cell);
    }

    async function loadResources() {
        setMessage("resources-message", "Loading resources…");
        try {
            state.resources = await api("/resources");
            renderResources();
        } catch (error) {
            setMessage("resources-message", error.message, true);
        }
    }

    function renderResources() {
        const list = byId("resources-list");
        const filter = byId("filter-resource");
        const selectedResourceId = filter.value;
        list.replaceChildren();
        filter.replaceChildren(new Option("All resources", ""));

        for (const resource of state.resources) {
            filter.add(new Option(resource.name, resource.resourceId));
            const card = document.createElement("article");
            card.className = "card resource-card";
            const content = document.createElement("div");
            content.className = "card-body";
            const header = document.createElement("div");
            header.className = "d-flex flex-wrap justify-content-between gap-2";
            const title = document.createElement("h3");
            title.className = "h5";
            title.textContent = resource.name;
            const type = document.createElement("span");
            type.className = "badge text-bg-light";
            type.textContent = resource.resourceType;
            header.append(title, type);
            if (!resource.isActive) {
                const inactive = document.createElement("span");
                inactive.className = "badge text-bg-secondary";
                inactive.textContent = "Inactive";
                header.append(inactive);
            }
            const details = document.createElement("p");
            details.className = "text-body-secondary mb-2";
            details.textContent = `Capacity ${resource.capacity} · ${resource.bufferMinutesAfter} minute buffer`;
            const schedule = document.createElement("p");
            schedule.className = "mb-0";
            schedule.textContent = resource.availability.length
                ? resource.availability.map(window => `${window.dayOfWeek}: ${window.startLocalTime.slice(0, 5)}–${window.endLocalTime.slice(0, 5)}`).join(" · ")
                : "No weekly availability set.";
            content.append(header, details, schedule);
            if (resource.isActive) {
                const bookingParameters = new URLSearchParams({
                    tenantId: state.tenantId,
                    resourceId: resource.resourceId,
                    resourceName: resource.name
                });
                const bookingLink = document.createElement("a");
                bookingLink.className = "btn btn-outline-primary btn-sm mt-3";
                bookingLink.href = `/booking/?${bookingParameters.toString()}`;
                bookingLink.textContent = "Open booking page";
                content.append(bookingLink);
            }
            if (state.role === "Admin") {
                const actions = document.createElement("div");
                actions.className = "d-flex flex-wrap gap-2 mt-3";
                const editResource = document.createElement("button");
                editResource.type = "button";
                editResource.className = "btn btn-outline-primary btn-sm";
                editResource.textContent = "Edit";
                editResource.addEventListener("click", () => openResourceModal(resource));
                const editAvailability = document.createElement("button");
                editAvailability.type = "button";
                editAvailability.className = "btn btn-outline-secondary btn-sm";
                editAvailability.textContent = "Edit availability";
                editAvailability.addEventListener("click", () => openAvailabilityModal(resource));
                actions.append(editResource, editAvailability);
                content.append(actions);
            }
            card.append(content);
            list.append(card);
        }

        filter.value = selectedResourceId;
        if (state.resources.length === 0) {
            setMessage("resources-message", "No resources have been created for this tenant.");
        } else {
            setMessage("resources-message", `${state.resources.length} resource${state.resources.length === 1 ? "" : "s"}.`);
        }
    }

    async function connectToHub() {
        if (!window.signalR) {
            setLiveStatus("Live updates unavailable", false);
            return;
        }

        state.hub = new signalR.HubConnectionBuilder()
            .withUrl(`/hubs/bookings?tenantId=${encodeURIComponent(state.tenantId)}`, {
                accessTokenFactory: () => state.token
            })
            .withAutomaticReconnect()
            .build();
        state.hub.on("BookingUpdated", () => {
            window.clearTimeout(state.refreshTimer);
            state.refreshTimer = window.setTimeout(() => void loadBookings(), 250);
        });
        state.hub.onreconnecting(() => setLiveStatus("Reconnecting…", false));
        state.hub.onreconnected(() => setLiveStatus("Live updates connected", true));
        state.hub.onclose(() => {
            if (!state.token) return;
            if (state.tokenExpiresAt !== null && state.tokenExpiresAt <= Date.now()) {
                signOut("Your access token has expired. Sign in with a new token to continue.");
            } else {
                setLiveStatus("Live updates disconnected", false);
            }
        });

        try {
            await state.hub.start();
            setLiveStatus("Live updates connected", true);
        } catch {
            setLiveStatus("Live updates unavailable", false);
        }
    }

    function setLiveStatus(message, connected) {
        const badge = byId("live-status");
        badge.textContent = message;
        badge.className = `badge ${connected ? "text-bg-success" : "text-bg-secondary"}`;
    }

    function openCancelModal(bookingId) {
        state.cancelBookingId = bookingId;
        byId("cancel-reason").value = "";
        byId("cancel-error").textContent = "";
        bootstrapModal("cancel-modal").show();
    }

    function openResourceModal(resource = null) {
        byId("resource-form").reset();
        byId("resource-error").textContent = "";
        byId("resource-id").value = resource?.resourceId || "";
        byId("resource-title").textContent = resource ? `Edit resource · ${resource.name}` : "Add resource";
        byId("save-resource").textContent = resource ? "Save changes" : "Save resource";
        if (resource) {
            byId("resource-name").value = resource.name;
            byId("resource-type").value = resource.resourceType;
            byId("resource-capacity").value = resource.capacity;
            byId("resource-buffer").value = resource.bufferMinutesAfter;
            byId("resource-active").checked = resource.isActive;
        }
        bootstrapModal("resource-modal").show();
    }

    function openAvailabilityModal(resource) {
        byId("availability-resource-id").value = resource.resourceId;
        byId("availability-title").textContent = `Weekly availability · ${resource.name}`;
        byId("availability-error").textContent = "";
        const existing = new Map(resource.availability.map(window => [window.dayOfWeek, window]));
        const container = byId("availability-days");
        container.replaceChildren();
        for (const day of days) {
            const window = existing.get(day);
            const row = document.createElement("div");
            row.className = "availability-day border rounded p-2";
            const label = document.createElement("label");
            label.className = "form-check-label fw-medium";
            const checkbox = document.createElement("input");
            checkbox.type = "checkbox";
            checkbox.className = "form-check-input me-2 availability-enabled";
            checkbox.checked = Boolean(window);
            checkbox.setAttribute("aria-label", `Enable ${day}`);
            label.append(checkbox, document.createTextNode(day));
            const start = createTimeInput("availability-start", window?.startLocalTime || "09:00:00");
            const end = createTimeInput("availability-end", window?.endLocalTime || "17:00:00");
            row.append(label, start, end);
            container.append(row);
        }
        bootstrapModal("availability-modal").show();
    }

    function createTimeInput(className, value) {
        const input = document.createElement("input");
        input.type = "time";
        input.step = "60";
        input.className = `form-control ${className}`;
        input.value = value.slice(0, 5);
        return input;
    }

    signInForm.addEventListener("submit", async event => {
        event.preventDefault();
        try {
            await startDashboard(byId("access-token").value, readQueryTenantId());
        } catch (error) {
            showSignIn(error.message);
        }
    });

    byId("sign-out").addEventListener("click", () => {
        signOut("You have signed out.");
    });

    byId("use-new-token").addEventListener("click", () => {
        byId("replacement-token").value = "";
        byId("replacement-token-error").textContent = "";
        bootstrapModal("replace-token-modal").show();
    });

    byId("replace-token-form").addEventListener("submit", async event => {
        event.preventDefault();
        byId("replacement-token-error").textContent = "";
        const token = byId("replacement-token").value.trim();
        try {
            const session = await readSession(token, state.tenantId);
            if (!session) {
                byId("replacement-token-error").textContent = "That token could not be validated for this tenant.";
                return;
            }

            if (state.hub) {
                await state.hub.stop();
                state.hub = null;
            }
            state.token = token;
            sessionStorage.setItem(accessTokenKey(state.tenantId), state.token);
            applySession(session);
            renderRoleGatedContent();
            startTokenExpiryTimer();
            if (!state.token) return;
            bootstrapModal("replace-token-modal").hide();
            byId("replacement-token").value = "";
            await Promise.all([loadResources(), loadBookings()]);
            await connectToHub();
            setSessionMessage("Your new token is active. Your filters and current tab were kept.");
        } catch (error) {
            byId("replacement-token-error").textContent = error.message;
        }
    });

    byId("refresh-bookings").addEventListener("click", () => void loadBookings());
    byId("load-more-bookings").addEventListener("click", () => void loadBookings({ append: true }));
    byId("booking-filters").addEventListener("submit", event => {
        event.preventDefault();
        void loadBookings();
    });
    byId("booking-filters").addEventListener("change", () => void loadBookings());

    byId("cancel-form").addEventListener("submit", async event => {
        event.preventDefault();
        byId("cancel-error").textContent = "";
        try {
            await api(`/bookings/${encodeURIComponent(state.cancelBookingId)}/cancel`, {
                method: "POST",
                body: JSON.stringify({ reason: byId("cancel-reason").value })
            });
            bootstrapModal("cancel-modal").hide();
            await loadBookings();
        } catch (error) {
            if (state.role === "Admin") {
                byId("cancel-error").textContent = error.message;
            } else {
                bootstrapModal("cancel-modal").hide();
                setMessage("bookings-message", error.message, true);
            }
        }
    });

    byId("add-resource").addEventListener("click", () => openResourceModal());

    byId("resource-form").addEventListener("submit", async event => {
        event.preventDefault();
        byId("resource-error").textContent = "";
        try {
            const resourceId = byId("resource-id").value;
            const request = {
                name: byId("resource-name").value,
                resourceType: byId("resource-type").value,
                capacity: Number(byId("resource-capacity").value),
                bufferMinutesAfter: Number(byId("resource-buffer").value)
            };
            if (resourceId) request.isActive = byId("resource-active").checked;
            await api(resourceId ? `/resources/${encodeURIComponent(resourceId)}` : "/resources", {
                method: resourceId ? "PUT" : "POST",
                body: JSON.stringify(request)
            });
            bootstrapModal("resource-modal").hide();
            await loadResources();
        } catch (error) {
            byId("resource-error").textContent = error.message;
        }
    });

    byId("availability-form").addEventListener("submit", async event => {
        event.preventDefault();
        byId("availability-error").textContent = "";
        const rows = [...byId("availability-days").children];
        const windows = rows.flatMap((row, index) => {
            const enabled = row.querySelector(".availability-enabled").checked;
            if (!enabled) return [];
            return [{
                dayOfWeek: days[index],
                startLocalTime: `${row.querySelector(".availability-start").value}:00`,
                endLocalTime: `${row.querySelector(".availability-end").value}:00`
            }];
        });
        try {
            const resourceId = byId("availability-resource-id").value;
            await api(`/resources/${encodeURIComponent(resourceId)}/availability`, {
                method: "PUT",
                body: JSON.stringify({ windows })
            });
            bootstrapModal("availability-modal").hide();
            await loadResources();
        } catch (error) {
            byId("availability-error").textContent = error.message;
        }
    });

    const queryTenantId = readQueryTenantId();
    const fragment = new URLSearchParams(window.location.hash.slice(1));
    const fragmentToken = fragment.get("access_token") || "";
    if (fragmentToken) {
        history.replaceState(null, "", `${window.location.pathname}${window.location.search}`);
    }
    byId("access-token").value = fragmentToken
        || sessionStorage.getItem(accessTokenKey(readTenantGuid(queryTenantId) || queryTenantId))
        || "";
    if (byId("access-token").value) {
        void startDashboard(byId("access-token").value, queryTenantId).catch(error => showSignIn(error.message));
    }
})();