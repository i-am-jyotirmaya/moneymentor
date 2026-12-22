const waitlist = document.querySelector("#waitlist");
const form = waitlist.querySelector("form");
const feedback = form.querySelector(".waitlist-feedback");
const submit = form.querySelector('button[type="submit"]');
const nameInput = form.elements.namedItem("name");
const emailInput = form.elements.namedItem("email");
const contact = form.elements.namedItem("contactRequested");
const privacyUrl = resolveSecureUrl(form.dataset.waitlistPrivacyUrl);
const endpoint = privacyUrl ? resolveEndpoint(form.dataset.waitlistEndpoint) : null;
let pending = null;

// Empty by default. Set only to the reviewed HTTPS API URL in a future release.
function resolveSecureUrl(value) {
  try {
    const url = new URL(value);
    const loopback = ["localhost", "127.0.0.1", "[::1]"];
    const local = loopback.includes(location.hostname) && loopback.includes(url.hostname);
    if (
      (url.protocol === "https:" || (local && url.protocol === "http:")) &&
      !url.username && !url.password && !url.search && !url.hash
    ) {
      return url;
    }
  } catch {
    // Invalid or absent configuration must never submit personal details.
  }
  return null;
}

function resolveEndpoint(value) {
  const url = resolveSecureUrl(value);
  return url?.pathname === "/api/public/waitlist" ? url.href : null;
}

if (endpoint) {
  waitlist.querySelector("#waitlist-note").textContent =
    "We’ll retain your name and email to review your request and contact you about access. Joining does not create an account or subscribe you to marketing.";
  document.querySelector(".launch-note").textContent =
    "Request early access. Explore the interactive demo today.";
  const privacy = waitlist.querySelector("#waitlist-privacy");
  privacy.querySelector("a").href = privacyUrl.href;
  privacy.hidden = false;
  contact.closest("label").hidden = false;
  contact.disabled = false;
}

function showFeedback(message) {
  feedback.textContent = message;
  feedback.hidden = false;
}

function setPending(busy) {
  submit.disabled = busy;
  nameInput.readOnly = busy;
  emailInput.readOnly = busy;
  contact.disabled = busy || !endpoint;
  form.setAttribute("aria-busy", String(busy));
}

for (const button of document.querySelectorAll("[data-waitlist]")) {
  button.addEventListener("click", () => waitlist.showModal());
}

waitlist.querySelector(".close").addEventListener("click", () => waitlist.close());
waitlist.addEventListener("close", () => {
  pending?.abort();
  pending = null;
  setPending(false);
  form.reset();
  feedback.hidden = true;
});
form.addEventListener("input", () => {
  if (!pending) feedback.hidden = true;
});

form.addEventListener("submit", async (event) => {
  event.preventDefault();
  if (pending || !form.reportValidity()) return;

  if (!endpoint) {
    showFeedback("Thanks for trying the preview. Signups open soon. Your details haven’t been saved.");
    return;
  }

  const name = nameInput.value.trim();
  const email = emailInput.value.trim();
  if (!name || name.length > 128 || email.length > 254 || !contact.checked) {
    showFeedback("Enter a valid name and email and agree to access-related contact.");
    return;
  }

  const controller = new AbortController();
  pending = controller;
  setPending(true);
  showFeedback("Sending your request…");
  const timeout = setTimeout(() => controller.abort(), 15000);

  try {
    const response = await fetch(endpoint, {
      method: "POST",
      mode: "cors",
      credentials: "omit",
      cache: "no-store",
      redirect: "error",
      referrerPolicy: "no-referrer",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ name, email, contactRequested: true }),
      signal: controller.signal,
    });
    // Ignore results from a previous dialog session.
    if (pending !== controller) return;
    if (response.status === 202) {
      form.reset();
      showFeedback("Your request has been received. We’ll email you if access is approved.");
    } else if (response.status === 400 || response.status === 413 || response.status === 415) {
      showFeedback("Please check your name, email and contact preference, then try again.");
    } else if (response.status === 429) {
      const retry = response.headers.get("Retry-After");
      const seconds = retry && /^\d+$/.test(retry) ? Number(retry) : 0;
      const minutes = Math.ceil(seconds / 60);
      showFeedback(minutes > 0
        ? `Too many requests. Try again in about ${minutes} minute${minutes === 1 ? "" : "s"}.`
        : "Too many requests. Please try again later.");
    } else if (response.status === 403 || response.status === 404) {
      showFeedback("The waitlist is not available right now. Please check back later.");
    } else {
      showFeedback("We couldn’t confirm your request. Please try again.");
    }
  } catch {
    if (pending === controller) {
      showFeedback("We couldn’t confirm your request. Please try again.");
    }
  } finally {
    clearTimeout(timeout);
    if (pending === controller) {
      pending = null;
      setPending(false);
    }
  }
});
