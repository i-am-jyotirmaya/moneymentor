// Self-contained sample month. No storage, credentials or assistant API required.
(() => {
  const preview = document.querySelector("#preview");
  const phone = preview.querySelector(".phone");
  const system = matchMedia("(prefers-color-scheme: dark)");
  const modes = preview.querySelectorAll("[data-mode]");

  function setTheme(mode) {
    phone.style.colorScheme = mode;
    for (const button of modes) {
      button.setAttribute("aria-pressed", button.dataset.mode === mode);
    }
  }

  const followSystem = () => setTheme(system.matches ? "dark" : "light");
  followSystem();
  system.addEventListener("change", followSystem);
  for (const button of modes) {
    button.addEventListener("click", () => {
      system.removeEventListener("change", followSystem);
      setTheme(button.dataset.mode);
    });
  }

  const heading = phone.querySelector("h3");
  const screens = phone.querySelectorAll(".screens > div");
  const routes = phone.querySelectorAll(".dock button");
  const prompt = phone.querySelector("#assistant > strong");
  function showScreen(id) {
    prompt.textContent = "Log it, or ask about it.";
    for (const screen of screens) screen.hidden = screen.id !== id;
    for (const button of routes) {
      if (button.getAttribute("aria-controls") === id) {
        button.setAttribute("aria-current", "page");
        heading.textContent = button.textContent.trim();
      } else {
        button.removeAttribute("aria-current");
      }
    }
    heading.focus({ preventScroll: true });
    heading.scrollIntoView({ block: "nearest" });
  }

  for (const button of routes) {
    button.addEventListener("click", () => showScreen(button.getAttribute("aria-controls")));
  }

  const income = 80000;
  const expenses = [
    { name: "Groceries", category: "Food", amount: 7900 },
    { name: "Train tickets", category: "Travel", amount: 7800 },
    { name: "Dining", category: "Food", amount: 5100 },
    { name: "Bills", category: "Other", amount: 5200 },
    { name: "Rent", category: "Housing", amount: 26000 },
  ];
  const samples = {
    lunch: { name: "Lunch", category: "Food", amount: 240 },
    cab: { name: "Cab", category: "Travel", amount: 360 },
  };
  const added = [];
  const money = (value) => "₹" + value.toLocaleString("en-IN");
  const entries = phone.querySelector(".entries");
  const choices = phone.querySelectorAll("[data-expense]");
  const reply = phone.querySelector(".reply");
  const status = reply.querySelector("p");
  const undo = reply.querySelector(".undo");
  const fare = reply.querySelector(".fare");

  function getMonth() {
    const totals = { Housing: 0, Food: 0, Travel: 0, Other: 0 };
    const rows = [...added, ...expenses];
    let spent = 0;
    for (const row of rows) {
      totals[row.category] += row.amount;
      spent += row.amount;
    }
    return { rows, totals, spent, saved: income - spent };
  }

  function renderMonth() {
    const { rows, totals, spent, saved } = getMonth();
    const rate = Math.round((saved / income) * 100);
    phone.querySelector(".balance strong").textContent = "+" + money(saved);
    phone.querySelector(".totals span:last-child b").textContent = money(spent);
    phone.querySelector(".gauge b").textContent = rate + "%";
    phone.querySelector(".gauge circle:last-child").setAttribute("stroke-dasharray", rate + " 100");

    let end = 0;
    const donut = phone.querySelector(".donut");
    for (const [category, value] of Object.entries(totals)) {
      const share = (value / spent) * 100;
      phone.querySelector(`[data-share="${category}"]`).textContent = Math.round(share) + "%";
      end += share;
      donut.style.setProperty("--" + category.toLowerCase() + "-end", end + "%");
    }

    entries.replaceChildren();
    for (const row of [...rows, { name: "Salary", category: "Income", amount: income }]) {
      const item = document.createElement("div");
      const category = document.createElement("small");
      category.textContent = row.category;
      const amount = document.createElement("b");
      const credit = row.category === "Income";
      amount.textContent = (credit ? "+" : "−") + money(row.amount);
      item.append(row.name, category, amount);
      entries.append(item);
    }
    for (const button of choices) {
      button.disabled = added.includes(samples[button.dataset.expense]);
    }
  }

  function respond(message, action) {
    reply.hidden = false;
    status.textContent = message;
    undo.hidden = action !== undo;
    fare.hidden = action !== fare;
  }

  function log(expense) {
    added.unshift(expense);
    renderMonth();
    respond("Logged " + money(expense.amount) + " under " + expense.category + ".", undo);
    undo.focus({ preventScroll: true });
  }

  for (const button of choices) {
    button.addEventListener("click", () => {
      if (button.dataset.expense === "cab") {
        respond("How much was the cab?", fare);
        fare.focus({ preventScroll: true });
      } else {
        log(samples[button.dataset.expense]);
      }
    });
  }
  fare.addEventListener("click", () => log(samples.cab));
  undo.addEventListener("click", () => {
    const removed = added.shift();
    renderMonth();
    respond(removed.name + " removed.");
    Array.from(choices)
      .find((button) => samples[button.dataset.expense] === removed)
      .focus();
  });
  for (const button of phone.querySelectorAll("[data-question]")) {
    button.addEventListener("click", () => {
      const { saved, totals } = getMonth();
      respond(
        button.dataset.question === "food"
          ? "You spent " + money(totals.Food) + " on food in April."
          : "You kept " + money(saved) + " of your " + money(income) + " income in April.",
      );
    });
  }
  for (const button of phone.querySelectorAll("[data-compose]")) {
    button.addEventListener("click", () => {
      showScreen("assistant");
      const ask = button.dataset.compose === "ask";
      const target = ask ? null : phone.querySelector("[data-expense]:enabled");
      prompt.textContent = ask ? "Ask about April" : "Log an expense";
      if (!ask && !target) respond("Both examples are logged. Reset to try again.");
      (target ?? phone.querySelector("[data-question]")).focus({ preventScroll: true });
    });
  }
  phone.querySelector(".reset").addEventListener("click", () => {
    added.length = 0;
    renderMonth();
    reply.hidden = true;
    showScreen("dashboard");
  });

  renderMonth();
  for (const control of preview.querySelectorAll(".appearance, .reset, .quick-actions, .dock")) {
    control.hidden = false;
  }
})();
