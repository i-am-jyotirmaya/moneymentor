import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

const script = readFileSync(new URL("../../apps/landing/waitlist.js", import.meta.url), "utf8");
const html = readFileSync(new URL("../../apps/landing/index.html", import.meta.url), "utf8");
const api = "https://api.spndrr.test/api/public/waitlist";
const success = "Your request has been received. We’ll email you if access is approved.";

function harness({ endpoint = api, privacyUrl = "https://spndrr.test/privacy", fetchImpl = async () => response(202), hostname = "spndrr.com" } = {}) {
  const listeners = new Map();
  const dialogListeners = new Map();
  const note = {};
  const launch = {};
  const privacyLink = {};
  const privacy = { hidden: true, querySelector: () => privacyLink };
  const feedback = { hidden: true };
  const submit = { disabled: false };
  const name = { value: " Tester " };
  const email = { value: " tester@example.test " };
  const label = { hidden: true };
  const contact = { disabled: true, checked: false, closest: () => label };
  const fields = { name, email, contactRequested: contact };
  const calls = [];
  const timers = new Map();
  let nextTimer = 0;
  const form = {
    dataset: { waitlistEndpoint: endpoint, waitlistPrivacyUrl: privacyUrl },
    elements: { namedItem: (key) => fields[key] },
    querySelector: (selector) => selector === ".waitlist-feedback" ? feedback : submit,
    setAttribute: (key, value) => { form[key] = value; },
    reportValidity: () => form.valid !== false,
    addEventListener: (event, callback) => listeners.set(event, callback),
    reset: () => { name.value = ""; email.value = ""; contact.checked = false; },
  };
  const dialog = {
    querySelector: (selector) => selector === "form" ? form : selector === "#waitlist-note" ? note : selector === "#waitlist-privacy" ? privacy : { addEventListener() {} },
    addEventListener: (event, callback) => dialogListeners.set(event, callback),
  };
  const context = {
    document: { querySelector: (selector) => selector === "#waitlist" ? dialog : launch, querySelectorAll: () => [] },
    URL, location: { hostname }, AbortController,
    fetch: (url, options) => { calls.push({ url, options }); return fetchImpl(url, options); },
    setTimeout: (callback) => { const id = ++nextTimer; timers.set(id, callback); return id; },
    clearTimeout: (id) => timers.delete(id),
  };
  vm.runInNewContext(script, context);
  contact.checked = true;
  return {
    form, feedback, submit, name, email, contact, label, note, launch, privacy, privacyLink, calls,
    send: () => listeners.get("submit")({ preventDefault() {} }),
    close: () => dialogListeners.get("close")(),
    timeout: () => [...timers.values()].forEach((callback) => callback()),
  };
}

function response(status, retry = null) {
  return { status, headers: { get: () => retry } };
}

test("checked-in landing is a no-network preview", async () => {
  assert.match(html, /data-waitlist-endpoint=""/);
  assert.match(html, /data-waitlist-privacy-url=""/);
  const ui = harness({ endpoint: "" });
  await ui.send();
  assert.equal(ui.calls.length, 0);
  assert.match(ui.feedback.textContent, /haven’t been saved/);
  assert.equal(ui.label.hidden, true);
  assert.equal(ui.privacy.hidden, true);
  assert.equal(ui.contact.disabled, true);
});

test("unsafe or incorrect endpoint configuration remains a preview", async () => {
  for (const endpoint of [
    "http://api.spndrr.test/api/public/waitlist",
    "https://api.spndrr.test/api/auth/access-requests",
    "https://api.spndrr.test/api/public/waitlist?email=test",
    "https://user:pass@api.spndrr.test/api/public/waitlist",
    "http://localhost:5000/api/public/waitlist",
  ]) {
    const ui = harness({ endpoint });
    await ui.send();
    assert.equal(ui.calls.length, 0, endpoint);
  }
});

test("missing or unsafe privacy notice keeps the form dormant", async () => {
  for (const privacyUrl of ["", "javascript:alert(1)", "http://spndrr.test/privacy"]) {
    const ui = harness({ privacyUrl });
    await ui.send();
    assert.equal(ui.calls.length, 0);
    assert.equal(ui.privacy.hidden, true);
  }
});

test("invalid or unchecked submissions never send a request", async () => {
  const ui = harness();
  ui.contact.checked = false;
  await ui.send();
  assert.equal(ui.calls.length, 0);
  ui.contact.checked = true;
  ui.form.valid = false;
  await ui.send();
  assert.equal(ui.calls.length, 0);
});

test("one pending request sends only the required fields and acknowledges only 202", async () => {
  let complete;
  const ui = harness({ fetchImpl: () => new Promise((resolve) => { complete = resolve; }) });
  const sending = ui.send();
  await ui.send();
  assert.equal(ui.calls.length, 1);
  assert.equal(ui.submit.disabled, true);
  assert.equal(ui.form["aria-busy"], "true");
  assert.equal(ui.label.hidden, false);
  assert.equal(ui.privacy.hidden, false);
  assert.equal(ui.privacyLink.href, "https://spndrr.test/privacy");
  assert.match(ui.note.textContent, /does not create an account/);
  const { url, options } = ui.calls[0];
  assert.equal(url, api);
  assert.equal(options.method, "POST");
  assert.equal(options.credentials, "omit");
  assert.equal(options.redirect, "error");
  assert.equal(options.cache, "no-store");
  assert.equal(options.referrerPolicy, "no-referrer");
  assert.deepEqual(JSON.parse(options.body), {
    name: "Tester", email: "tester@example.test", contactRequested: true,
  });
  complete(response(202));
  await sending;
  assert.equal(ui.feedback.textContent, success);
  assert.equal(ui.email.value, "");
  assert.equal(ui.submit.disabled, false);
  assert.equal(ui.form["aria-busy"], "false");
});

test("each server failure stays retryable and does not claim enrollment", async () => {
  for (const [status, retry, message] of [
    [400, null, /check your name/],
    [413, null, /check your name/],
    [415, null, /check your name/],
    [403, null, /not available/],
    [404, null, /not available/],
    [429, "91", /2 minutes/],
    [429, null, /try again later/i],
    [500, null, /couldn’t confirm/],
    [200, null, /couldn’t confirm/],
  ]) {
    const ui = harness({ fetchImpl: async () => response(status, retry) });
    await ui.send();
    assert.match(ui.feedback.textContent, message);
    assert.notEqual(ui.feedback.textContent, success);
    assert.equal(ui.email.value.trim(), "tester@example.test");
    assert.equal(ui.submit.disabled, false);
  }
});

test("network error and timeout give ambiguous, retryable feedback", async () => {
  const error = harness({ fetchImpl: async () => { throw new Error("offline"); } });
  await error.send();
  assert.match(error.feedback.textContent, /couldn’t confirm/);
  assert.equal(error.submit.disabled, false);
  const ui = harness({ fetchImpl: (_url, { signal }) => new Promise((_, reject) =>
    signal.addEventListener("abort", () => reject(new Error("aborted"))) ) });
  const sending = ui.send();
  ui.timeout();
  await sending;
  assert.equal(ui.calls[0].options.signal.aborted, true);
  assert.match(ui.feedback.textContent, /couldn’t confirm/);
  assert.equal(ui.submit.disabled, false);
});

test("closing the dialog cancels the submission and ignores a stale success", async () => {
  let complete;
  const ui = harness({ fetchImpl: () => new Promise((resolve) => { complete = resolve; }) });
  const sending = ui.send();
  ui.close();
  assert.equal(ui.calls[0].options.signal.aborted, true);
  assert.equal(ui.email.value, "");
  assert.equal(ui.feedback.hidden, true);
  complete(response(202));
  await sending;
  assert.equal(ui.feedback.hidden, true);
  assert.equal(ui.submit.disabled, false);
});

test("local integration may target a loopback API only from a loopback page", async () => {
  const ui = harness({ endpoint: "http://127.0.0.1:5000/api/public/waitlist", hostname: "127.0.0.1" });
  await ui.send();
  assert.equal(ui.calls.length, 1);
});
