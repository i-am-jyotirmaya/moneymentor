const waitlist = document.querySelector("#waitlist");
const form = waitlist.querySelector("form");
const feedback = form.querySelector(".waitlist-feedback");

for (const button of document.querySelectorAll("[data-waitlist]")) {
  button.addEventListener("click", () => waitlist.showModal());
}

waitlist
  .querySelector(".close")
  .addEventListener("click", () => waitlist.close());
waitlist.addEventListener("close", () => {
  form.reset();
  feedback.hidden = true;
});
form.addEventListener("input", () => {
  feedback.hidden = true;
});

form.addEventListener("submit", (event) => {
  event.preventDefault();
  // Connect the waitlist endpoint here once available. Validation only for now.
  feedback.hidden = false;
});
