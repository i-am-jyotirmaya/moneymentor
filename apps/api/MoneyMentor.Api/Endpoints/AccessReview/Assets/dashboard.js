"use strict";
const api = "/api/admin/access-requests";
const byId = (id) => document.getElementById(id);
const loginForm = byId("login");
const signInButton = byId("signInButton");
const feedback = byId("feedback");
const rows = byId("rows");
const filter = byId("filter");
const more = byId("more");
const confirmation = byId("confirmation");
let token = null;
let expiryTimer = null;
let cursor = null;
let busy = false;
let selected = null;
let generation = 0;

function show(message) {
  feedback.textContent = message;
  feedback.hidden = !message;
}

function clearSession(message = "") {
  generation++;
  token = null;
  cursor = null;
  selected = null;
  clearTimeout(expiryTimer);
  if (confirmation.open) confirmation.close("cancel");
  rows.replaceChildren();
  byId("empty").hidden = true;
  more.hidden = true;
  byId("dashboard").hidden = true;
  byId("logout").hidden = true;
  byId("signin").hidden = false;
  loginForm.reset();
  show(message);
}

function setBusy(value) {
  busy = value;
  for (const button of [signInButton, byId("refresh"), filter, more, ...rows.querySelectorAll("button")]) {
    button.disabled = value;
  }
}

async function request(path, options = {}) {
  return fetch(api + path, {
    ...options, credentials: "omit", cache: "no-store", redirect: "error",
    referrerPolicy: "no-referrer",
    headers: { ...(token ? { Authorization: "Bearer " + token } : {}), ...options.headers },
  });
}

function checkAuthorization(response) {
  if ([401, 403, 428].includes(response.status)) {
    clearSession("Session ended or this account is not authorized. Sign in again.");
    return false;
  }
  return true;
}

function cell(text, secondary) {
  const td = document.createElement("td");
  td.textContent = String(text ?? "");
  if (secondary) {
    const detail = document.createElement("span");
    detail.textContent = secondary;
    td.append(detail);
  }
  return td;
}

function reviewButton(item, action, label) {
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = label;
  if (action === "reject") button.className = "secondary";
  button.addEventListener("click", () => {
    if (busy || !token) return;
    selected = { id: item.id, action };
    confirmation.returnValue = "cancel";
    byId("confirm-title").textContent = label + " request #" + item.queueNumber + "?";
    byId("confirm-detail").textContent = action === "reject"
      ? "Reject access for " + item.email + ". Any unused invitation will be invalidated."
      : (action === "resend" ? "Replace the previous link and send" : "Approve and send") + " a private invitation to " + item.email + ".";
    confirmation.showModal();
  });
  return button;
}

function render(item) {
  const row = document.createElement("tr");
  row.append(cell("#" + item.queueNumber));
  const applicant = cell(item.name, item.email);
  if (item.reason) {
    const reason = document.createElement("span");
    reason.textContent = item.reason;
    applicant.append(reason);
  }
  row.append(applicant, cell(new Date(item.requestedAt).toLocaleString()),
    cell(item.status, item.deliveryStatus ? "Email: " + item.deliveryStatus : ""));
  const actionCell = document.createElement("td");
  const actions = document.createElement("div");
  actions.className = "actions";
  if (item.status === "Pending" || item.status === "Rejected") {
    actions.append(reviewButton(item, "approve", "Approve"));
  }
  if (item.status === "Approved") actions.append(reviewButton(item, "resend", "Resend"));
  if (item.status === "Pending" || item.status === "Approved") actions.append(reviewButton(item, "reject", "Reject"));
  actionCell.append(actions);
  row.append(actionCell);
  rows.append(row);
}

async function load(append = false) {
  if (!token) return;
  const current = generation;
  const params = new URLSearchParams({ status: filter.value, limit: "50", after: String(append ? cursor : 0) });
  const response = await request("?" + params);
  if (current !== generation || !token || !checkAuthorization(response)) return;
  if (!response.ok) throw new Error("Queue unavailable.");
  const page = await response.json();
  if (current !== generation || !token) return;
  if (!append) rows.replaceChildren();
  for (const item of page.items) render(item);
  cursor = page.nextAfter;
  more.hidden = cursor === null;
  byId("empty").hidden = rows.children.length !== 0;
}

async function refresh(append = false) {
  if (!token || busy) return;
  setBusy(true);
  show("");
  try { await load(append); }
  catch { show("Could not load requests. Refresh to try again."); }
  finally { setBusy(false); }
}

loginForm.addEventListener("submit", async (event) => {
  event.preventDefault();
  if (busy) return;
  setBusy(true);
  show("");
  try {
    const response = await request("/login", {
      method: "POST", headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ email: byId("email").value.trim(), password: byId("password").value })
    });
    byId("password").value = "";
    if (response.status === 429) {
      show("Too many sign-in attempts. Wait and try again.");
      return;
    }
    if (!response.ok) {
      show("Sign-in failed or this account is not authorized.");
      return;
    }
    const session = await response.json();
    token = session.accessToken;
    const remaining = new Date(session.accessTokenExpiresAt).getTime() - Date.now();
    if (!token || !Number.isFinite(remaining) || remaining <= 0) {
      clearSession("Session expired. Sign in again.");
      return;
    }
    expiryTimer = setTimeout(() => clearSession("Session expired. Sign in again."), Math.min(remaining, 2147483647));
    loginForm.reset();
    filter.value = "pending";
    await load();
    if (token) {
      byId("signin").hidden = true;
      byId("dashboard").hidden = false;
      byId("logout").hidden = false;
    }
  } catch { clearSession("Could not sign in. Try again."); }
  finally { setBusy(false); }
});

byId("logout").addEventListener("click", async () => {
  if (!token) return;
  const pending = request("/logout", { method: "POST" });
  clearSession("Signed out locally.");
  try {
    const response = await pending;
    if (!response.ok) show("Signed out locally. Server revocation was not confirmed.");
  } catch { show("Signed out locally. Server revocation was not confirmed."); }
});
byId("refresh").addEventListener("click", () => refresh());
filter.addEventListener("change", () => refresh());
more.addEventListener("click", () => refresh(true));

confirmation.addEventListener("close", async () => {
  const review = selected;
  selected = null;
  if (confirmation.returnValue !== "confirm" || !review || busy || !token) return;
  const current = generation;
  setBusy(true);
  show("Saving review…");
  try {
    const response = await request("/" + encodeURIComponent(review.id) + "/" + review.action, { method: "POST" });
    if (current !== generation || !token || !checkAuthorization(response)) return;
    show(response.ok ? "Review saved." : "Review could not be confirmed. Check the current status before retrying.");
    await load();
  } catch {
    if (current === generation) {
      show("Review could not be confirmed. Refresh before retrying; an invitation may already have been sent.");
    }
  } finally { setBusy(false); }
});

// Avoid retaining applicant records when the browser restores this page from its history cache.
window.addEventListener("pageshow", (event) => { if (event.persisted) clearSession(); });
