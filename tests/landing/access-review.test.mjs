import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

const script = readFileSync(new URL("../../apps/api/MoneyMentor.Api/Endpoints/AccessReview/Assets/dashboard.js", import.meta.url), "utf8");

function element(tag = "div") {
  const node = {
    tag, children: [], listeners: new Map(), hidden: false, disabled: false,
    textContent: "", value: "", returnValue: "", open: false,
    addEventListener(name, callback) { this.listeners.set(name, callback); },
    append(...children) { this.children.push(...children); },
    replaceChildren(...children) { this.children = children; },
    querySelectorAll(selector) {
      return this.children.flatMap(child => [
        ...(child.tag === selector ? [child] : []), ...child.querySelectorAll(selector),
      ]);
    },
    reset() {},
    showModal() { this.open = true; },
    close(value) { this.returnValue = value; this.open = false; },
    async fire(name) { return this.listeners.get(name)?.({ preventDefault() {} }); },
    set innerHTML(_) { throw Error("Applicant data must never render as HTML."); },
  };
  return node;
}

const applicant = {
  id: "00000000-0000-0000-0000-000000000001", queueNumber: 42, name: "<img onerror=alert(1)>",
  email: "fake@example.test", status: "Pending", reason: "<script>bad()</script>",
  requestedAt: "2026-12-21T10:00:00Z", deliveryStatus: null,
};

function harness({ loginStatus = 200, reviewStatus = 204 } = {}) {
  const nodes = new Map();
  const calls = [];
  const timers = [];
  const get = id => {
    if (!nodes.has(id)) nodes.set(id, element());
    return nodes.get(id);
  };
  get("signin").hidden = false;
  get("dashboard").hidden = true;
  get("filter").value = "pending";
  get("email").value = "owner@example.test";
  get("password").value = "test-password-only";
  get("login").reset = () => { get("email").value = ""; get("password").value = ""; };
  const result = (status, body = {}) => ({ status, ok: status >= 200 && status < 300, json: async () => body });
  const context = {
    document: { getElementById: get, createElement: element },
    window: { addEventListener() {} },
    URLSearchParams, Date, encodeURIComponent,
    setTimeout(callback) { timers.push(callback); return timers.length; },
    clearTimeout() {},
    fetch: async (url, options) => {
      calls.push({ url, options });
      if (url.endsWith("/login")) return result(loginStatus, {
        accessToken: "test-token", accessTokenExpiresAt: new Date(Date.now() + 60_000).toISOString()
      });
      if (url.endsWith("/logout")) return result(204);
      if (url.includes("?")) return result(200, { items: [applicant], nextAfter: null });
      return result(reviewStatus);
    },
  };
  vm.runInNewContext(script, context);
  return { get, calls, timers, login: () => get("login").fire("submit") };
}

test("unauthorized login does not display the queue or fetch applicant data", async () => {
  const ui = harness({ loginStatus: 401 });
  await ui.login();
  assert.equal(ui.calls.length, 1);
  assert.equal(ui.get("dashboard").hidden, true);
  assert.equal(ui.get("rows").children.length, 0);
  assert.equal(ui.get("password").value, "");
  assert.match(ui.get("feedback").textContent, /not authorized/);
});

test("owner loads pending queue with cookie-free bearer; applicant content is literal text", async () => {
  const ui = harness();
  await ui.login();
  assert.equal(ui.calls.length, 2);
  assert.equal(ui.calls[0].options.credentials, "omit");
  assert.equal(ui.calls[1].options.credentials, "omit");
  assert.equal(ui.calls[1].options.headers.Authorization, "Bearer test-token");
  assert.match(ui.calls[1].url, /status=pending/);
  assert.equal(ui.get("dashboard").hidden, false);
  const row = ui.get("rows").children[0];
  assert.equal(row.children[0].textContent, "#42");
  assert.equal(row.children[1].textContent, applicant.name);
  assert.equal(row.children[1].children[1].textContent, applicant.reason);
});

test("review requires explicit confirmation; cancelling never writes", async () => {
  const ui = harness();
  await ui.login();
  const approve = ui.get("rows").querySelectorAll("button")[0];
  await approve.fire("click");
  assert.equal(ui.calls.length, 2);
  assert.equal(ui.get("confirmation").open, true);
  ui.get("confirmation").close("cancel");
  await ui.get("confirmation").fire("close");
  assert.equal(ui.calls.length, 2);
  await approve.fire("click");
  ui.get("confirmation").close("confirm");
  await ui.get("confirmation").fire("close");
  assert.match(ui.calls[2].url, /\/approve$/);
  assert.equal(ui.calls[2].options.method, "POST");
  assert.equal(ui.calls[2].options.headers.Authorization, "Bearer test-token");
  assert.match(ui.get("feedback").textContent, /Review saved/);
});

test("ambiguous review failure refreshes without retrying approval", async () => {
  const ui = harness({ reviewStatus: 409 });
  await ui.login();
  await ui.get("rows").querySelectorAll("button")[0].fire("click");
  ui.get("confirmation").close("confirm");
  await ui.get("confirmation").fire("close");
  assert.equal(ui.calls.filter(call => call.url.endsWith("/approve")).length, 1);
  assert.match(ui.get("feedback").textContent, /could not be confirmed/);
});

test("sign out clears applicant data and revokes only the current bearer session", async () => {
  const ui = harness();
  await ui.login();
  await ui.get("logout").fire("click");
  const last = ui.calls.at(-1);
  assert.match(last.url, /\/logout$/);
  assert.equal(last.options.headers.Authorization, "Bearer test-token");
  assert.equal(ui.get("dashboard").hidden, true);
  assert.equal(ui.get("rows").children.length, 0);
});

test("expiry hides the queue and removes applicant data", async () => {
  const ui = harness();
  await ui.login();
  ui.timers[0]();
  assert.equal(ui.get("dashboard").hidden, true);
  assert.equal(ui.get("rows").children.length, 0);
  assert.match(ui.get("feedback").textContent, /Session expired/);
});
