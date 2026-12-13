const waitlist = document.querySelector("#waitlist");
const form = waitlist.querySelector("form");

for (const button of document.querySelectorAll("[data-waitlist]")) {
  button.addEventListener("click", () => waitlist.showModal());
}

waitlist.querySelector(".close").addEventListener("click", () => waitlist.close());
waitlist.addEventListener("close", () => form.reset());

form.addEventListener("submit", (event) => {
  event.preventDefault();
  // Connect the waitlist endpoint here once available. Validation only for now.
});
