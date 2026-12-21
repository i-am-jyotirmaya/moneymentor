// Native-inspired walkthrough using a deterministic, local sample workspace.
(() => {
  const preview = document.querySelector("#preview");
  const phone = preview.querySelector(".phone");
  const $ = (selector) => preview.querySelector(selector);
  const $$ = (selector) => [...preview.querySelectorAll(selector)];
  const system = matchMedia("(prefers-color-scheme: dark)");
  const modes = $$("[data-mode], [data-app-mode]");
  const screenNames = {
    assistant: "Assistant",
    transactions: "Transactions",
    dashboard: "Dashboard",
    planning: "Planning",
    reports: "Judgments",
    household: "Household",
    settings: "Settings",
  };
  const heading = $(".app-title h3");
  const dock = $(".dock");
  const sheet = $(".sheet-layer");
  const sheetContent = $(".sheet-content");
  const composer = $(".composer");
  const input = composer.querySelector("textarea");
  const sendButton = $(".send-button");
  const chat = $(".chat-timeline");
  const currentMonth = "2026-04";
  const monthKeys = Array.from({ length: 12 }, (_, index) => {
    const date = new Date(Date.UTC(2025, 4 + index, 1));
    return date.toISOString().slice(0, 7);
  });
  const monthlyHistory = [
    [69000, 49000],
    [71500, 51000],
    [72000, 50500],
    [72000, 46000],
    [75000, 53500],
    [75000, 56500],
    [76000, 49500],
    [78000, 47000],
    [78000, 55000],
    [80000, 49500],
    [80000, 54000],
    [80000, 52000],
  ];
  const categories = [
    "Rent",
    "Groceries",
    "Travel",
    "Dining",
    "Utilities",
    "Subscriptions",
    "Salary",
  ];
  const money = (amount) => "₹" + Math.abs(amount).toLocaleString("en-IN");
  const signed = (amount) =>
    (amount < 0 ? "−" : amount > 0 ? "+" : "") + money(amount);
  const monthLabel = (key, short = false) =>
    new Intl.DateTimeFormat("en-IN", {
      month: short ? "short" : "long",
      ...(short ? {} : { year: "numeric" }),
      timeZone: "UTC",
    }).format(new Date(key + "-01T00:00:00Z"));
  const dayLabel = (date) =>
    new Intl.DateTimeFormat("en-IN", {
      weekday: "short",
      day: "numeric",
      month: "short",
      timeZone: "UTC",
    }).format(new Date(date + "T00:00:00Z"));
  const SVG_NS = "http://www.w3.org/2000/svg";

  function node(tag, className, text) {
    const element = document.createElement(tag);
    if (className) element.className = className;
    if (text !== undefined) element.textContent = text;
    return element;
  }

  function svg(tag, attributes = {}) {
    const element = document.createElementNS(SVG_NS, tag);
    for (const [name, value] of Object.entries(attributes))
      element.setAttribute(name, value);
    return element;
  }

  function icon(name) {
    const element = svg("svg", { "aria-hidden": "true" });
    element.append(svg("use", { href: "#" + name }));
    return element;
  }

  function button(text, className, onClick, glyph) {
    const element = node("button", className, text);
    element.type = "button";
    if (glyph) element.prepend(icon(glyph));
    element.addEventListener("click", onClick);
    return element;
  }

  function categoryColor(category) {
    let hash = 0;
    for (const character of category)
      hash = (hash * 31 + character.charCodeAt(0)) >>> 0;
    return `var(--cat${hash % 7})`;
  }

  const seed = monthKeys.flatMap((month, index) => {
    const [income, spend] = monthlyHistory[index];
    const groceries = Math.round((spend * 7900) / 52000);
    const travel = Math.round((spend * 7800) / 52000);
    const dining = Math.round((spend * 5100) / 52000);
    const utilities = Math.round((spend * 5200) / 52000);
    const rent = spend - groceries - travel - dining - utilities;
    return [
      ["25", "Groceries", "Groceries", groceries, "expense"],
      ["20", "Train tickets", "Travel", travel, "expense"],
      ["20", "Dinner", "Dining", dining, "expense"],
      ["12", "Household bills", "Utilities", utilities, "expense"],
      ["03", "Rent", "Rent", rent, "expense"],
      ["01", "Salary", "Salary", income, "income"],
    ].map(([day, name, category, amount, type], item) => ({
      id: `${index}-${item}`,
      date: `${month}-${day}`,
      name,
      category,
      amount,
      type,
    }));
  });
  let transactions = seed.map((row) => ({ ...row }));
  let messages = [];
  let deleted = [];
  let nextId = 0;
  let dashboardMonth = currentMonth;
  let transactionMonth = currentMonth;
  let filter = "all";
  let period = 6;
  let chartMonth = currentMonth;
  let pendingCab = false;
  let returnFocus = null;

  function setTheme(mode) {
    phone.style.colorScheme = mode;
    for (const control of modes)
      control.setAttribute(
        "aria-pressed",
        (control.dataset.mode || control.dataset.appMode) === mode,
      );
  }
  const followSystem = () => setTheme(system.matches ? "dark" : "light");
  followSystem();
  system.addEventListener("change", followSystem);
  for (const control of modes)
    control.addEventListener("click", () => {
      system.removeEventListener("change", followSystem);
      setTheme(control.dataset.mode || control.dataset.appMode);
    });

  function monthData(key) {
    const rows = transactions
      .filter((row) => row.date.startsWith(key))
      .sort((a, b) => b.date.localeCompare(a.date));
    let income = 0;
    let spent = 0;
    const totals = new Map();
    for (const row of rows) {
      if (row.type === "income") income += row.amount;
      else if (row.type === "expense") {
        spent += row.amount;
        totals.set(row.category, (totals.get(row.category) || 0) + row.amount);
      }
    }
    return {
      rows,
      income,
      spent,
      saved: income - spent,
      rate: income ? Math.round((100 * (income - spent)) / income) : 0,
      categories: [...totals].sort((a, b) => b[1] - a[1]),
    };
  }

  function showScreen(id, focus = true) {
    for (const screen of $$(".app-screen")) screen.hidden = screen.id !== id;
    heading.textContent = screenNames[id];
    $(".top-action").hidden = id !== "dashboard";
    for (const control of dock.querySelectorAll("button")) {
      const selected =
        control.dataset.route === id ||
        (control.dataset.sheet === "more" &&
          !["assistant", "transactions", "dashboard"].includes(id));
      if (selected) control.setAttribute("aria-current", "page");
      else control.removeAttribute("aria-current");
    }
    if (id === "assistant" && messages.length) scrollChat();
    if (focus) heading.focus({ preventScroll: true });
  }

  function rowAmount(row) {
    return row.type === "income" ? row.amount : -row.amount;
  }

  function txRow(row, interactive = false) {
    const item = interactive
      ? button("", "tx-row", () => editTransaction(row.id))
      : node("div", "tx-row");
    const glyph = node(
      "span",
      "category-icon" + (row.type === "income" ? " income" : ""),
    );
    glyph.setAttribute("aria-hidden", "true");
    glyph.style.setProperty("--category-color", categoryColor(row.category));
    glyph.append(
      icon(row.type === "income" ? "category-income" : "category-bag"),
    );
    const meta = node("span", "tx-meta");
    meta.append(node("strong", "", row.name), node("small", "", row.category));
    const amount = node(
      "span",
      "tx-amount" + (row.type === "income" ? " income" : ""),
      signed(rowAmount(row)),
    );
    item.append(glyph, meta, amount);
    return item;
  }

  function renderTransactions() {
    const data = monthData(transactionMonth);
    $(".transaction-month span").textContent = monthLabel(transactionMonth);
    $("[data-step='-1']").disabled = transactionMonth === monthKeys[0];
    $("[data-step='1']").disabled = transactionMonth === currentMonth;
    $(".money-in").textContent = signed(data.income);
    $(".money-out").textContent = signed(-data.spent);
    const counts = {
      all: data.rows.length,
      expenses: data.rows.filter((row) => row.type === "expense").length,
      income: data.rows.filter((row) => row.type === "income").length,
      transfers: 0,
    };
    for (const control of $$("[data-filter]")) {
      const key = control.dataset.filter;
      control.textContent =
        key[0].toUpperCase() + key.slice(1) + " " + counts[key];
      control.setAttribute("aria-pressed", filter === key);
    }
    const rows = data.rows.filter(
      (row) =>
        filter === "all" ||
        row.type === (filter === "expenses" ? "expense" : filter),
    );
    const entries = $(".entries");
    entries.replaceChildren();
    renderDeleted();
    if (!rows.length) {
      const empty = node("div", "empty-filter");
      empty.append(
        icon("transactions-icon"),
        node(
          "h4",
          "",
          filter === "all" ? "No transactions yet" : "Nothing in this filter",
        ),
        node("p", "", "Try another filter or month."),
      );
      entries.append(empty);
      return;
    }
    for (const date of new Set(rows.map((row) => row.date))) {
      const groupRows = rows.filter((row) => row.date === date);
      const group = node("div", "tx-group");
      const title = node("div", "day-heading");
      title.append(
        node("span", "", dayLabel(date)),
        node(
          "span",
          "",
          signed(groupRows.reduce((sum, row) => sum + rowAmount(row), 0)),
        ),
      );
      group.append(title, ...groupRows.map((row) => txRow(row, true)));
      entries.append(group);
    }
  }

  function deleteTransaction(id) {
    const transaction = transactions.find((row) => row.id === id);
    if (!transaction) return;
    deleted.unshift(transaction);
    transactions = transactions.filter((row) => row.id !== id);
  }

  function renderDeleted() {
    $(".deleted-card").hidden = !deleted.length;
    const list = $(".deleted-entries");
    list.replaceChildren();
    for (const transaction of deleted) {
      const row = node("div", "deleted-row");
      const description = node("div");
      description.append(
        node("strong", "", transaction.name),
        node("p", "", money(transaction.amount)),
      );
      const restore = button("Restore", "text-action", () => {
        transactions.unshift(transaction);
        deleted = deleted.filter((item) => item.id !== transaction.id);
        renderData();
        renderChat();
        $(".transaction-content").focus({ preventScroll: true });
      });
      restore.setAttribute("aria-label", "Restore " + transaction.name);
      row.append(description, restore);
      list.append(row);
    }
  }

  function renderCashChart() {
    const keys = monthKeys.slice(-period);
    const data = keys.map((key) => ({ key, ...monthData(key) }));
    if (!keys.includes(chartMonth)) chartMonth = keys.at(-1);
    const maximum = Math.max(
      30000,
      ...data.flatMap((month) => [month.income, month.spent]),
    );
    const scale = Math.ceil(maximum / 30000) * 30000;
    const chart = $(".cash-chart");
    chart.replaceChildren();
    const grid = node("div", "cash-grid");
    grid.setAttribute("aria-hidden", "true");
    for (const fraction of [1, 2 / 3, 1 / 3]) {
      const line = node("span");
      line.append(
        node("small", "", "₹" + Math.round((scale * fraction) / 1000) + "k"),
      );
      grid.append(line);
    }
    chart.append(grid);
    data.forEach((month, index) => {
      const pair = button("", "bar-pair", () => {
        chartMonth = month.key;
        for (const control of chart.querySelectorAll("button"))
          control.setAttribute(
            "aria-pressed",
            control.dataset.month === chartMonth,
          );
        $(".chart-summary").textContent =
          monthLabel(month.key, true) + " · Net " + signed(month.saved);
      });
      pair.dataset.month = month.key;
      pair.setAttribute("aria-pressed", chartMonth === month.key);
      pair.setAttribute(
        "aria-label",
        `${monthLabel(month.key, true)} · ${monthLabel(month.key)}: income ${money(month.income)}, spending ${money(month.spent)}`,
      );
      for (const amount of [month.income, month.spent]) {
        const bar = node("i");
        bar.style.setProperty("--bar-height", (100 * amount) / scale + "%");
        pair.append(bar);
      }
      if (period === 6 || index % 2 === 1)
        pair.append(node("small", "", monthLabel(month.key, true)));
      chart.append(pair);
    });
    const selected = monthData(chartMonth);
    $(".chart-summary").textContent =
      monthLabel(chartMonth, true) + " · Net " + signed(selected.saved);
    for (const control of $$("[data-period]"))
      control.setAttribute(
        "aria-pressed",
        Number(control.dataset.period) === period,
      );
  }

  function renderSavingsChart() {
    const rates = monthKeys
      .slice(-6)
      .map((key) => ({ key, rate: monthData(key).rate }));
    const chart = $(".savings-chart");
    const max = Math.max(50, ...rates.map((month) => month.rate));
    const min = Math.min(0, ...rates.map((month) => month.rate));
    const plot = svg("svg", {
      viewBox: "0 0 280 105",
      role: "img",
      "aria-label": rates
        .map((month) => monthLabel(month.key, true) + " " + month.rate + "%")
        .join(", "),
    });
    const points = rates.map((month, index) => [
      25 + index * 48,
      8 + ((max - month.rate) * 72) / (max - min),
    ]);
    for (const y of [8, 32, 56, 80])
      plot.append(
        svg("line", {
          x1: "24",
          x2: "267",
          y1: y,
          y2: y,
          stroke: "var(--outline)",
          "stroke-width": "1",
        }),
      );
    const path = points
      .map((point, index) => (index ? "L" : "M") + point.join(" "))
      .join(" ");
    plot.append(
      svg("path", {
        d: path + " L265 80 L25 80 Z",
        fill: "var(--chart-spend)",
        opacity: ".16",
        stroke: "none",
      }),
      svg("path", {
        d: path,
        fill: "none",
        stroke: "var(--chart-spend)",
        "stroke-width": "2.5",
      }),
    );
    for (let index = 0; index < rates.length; index++) {
      const label = svg("text", {
        x: points[index][0],
        y: 97,
        "text-anchor": "middle",
      });
      label.textContent = monthLabel(rates[index].key, true);
      plot.append(label);
    }
    chart.replaceChildren(plot);
    $(".last-rate").textContent = rates.at(-1).rate + "%";
  }

  function renderDashboard() {
    const data = monthData(dashboardMonth);
    $(".balance-label").textContent =
      dashboardMonth === currentMonth
        ? "April so far"
        : monthLabel(dashboardMonth);
    $(".net-money").textContent = signed(data.saved);
    const previousKey = monthKeys[monthKeys.indexOf(dashboardMonth) - 1];
    const delta = previousKey ? data.rate - monthData(previousKey).rate : 0;
    $(".savings-delta").textContent = previousKey
      ? `${delta > 0 ? "↑ " : delta < 0 ? "↓ " : ""}${Math.abs(delta)} pp vs ${monthLabel(previousKey, true)}`
      : "";
    $(".gauge b").textContent = data.rate + "%";
    $(".gauge span").textContent = data.rate < 0 ? "deficit" : "kept";
    $(".gauge circle:last-child").setAttribute(
      "stroke-dasharray",
      `${Math.max(0, Math.min(100, data.rate))} 100`,
    );
    $(".totals span:first-child b").textContent = money(data.income);
    $(".totals span:last-child b").textContent = money(data.spent);
    $(".donut strong").textContent = money(data.spent);
    const legend = $(".category-legend");
    legend.replaceChildren();
    let offset = 0;
    const gradient = [];
    for (const [category, amount] of data.categories) {
      const share = (amount / data.spent) * 100;
      const end = offset + share;
      const color = categoryColor(category);
      gradient.push(
        `${color} ${offset}% ${Math.max(offset, end - 0.5)}%`,
        `var(--surface) ${Math.max(offset, end - 0.5)}% ${end}%`,
      );
      offset = end;
      const item = node("div");
      const dot = node("span", "legend-dot");
      dot.style.background = color;
      dot.setAttribute("aria-hidden", "true");
      const term = node("dt");
      term.append(dot, node("span", "", category));
      item.append(term, node("dd", "", Math.round(share) + "%"));
      legend.append(item);
    }
    $(".donut").style.background = gradient.length
      ? `conic-gradient(${gradient.join(",")})`
      : "var(--sunken)";
    $(".recent-entries").replaceChildren(
      ...data.rows.slice(0, 4).map((row) => txRow(row, true)),
    );
    renderCashChart();
    renderSavingsChart();
  }

  function scrollChat() {
    const area = $(".chat-content");
    area.scrollTop = area.scrollHeight;
  }

  function renderChat() {
    $(".assistant-empty").hidden = messages.length > 0;
    chat.hidden = !messages.length;
    chat.replaceChildren();
    for (const message of messages) {
      const bubble = node(
        "div",
        "chat-bubble " + (message.role === "user" ? "user-message" : "reply"),
      );
      if (message.role === "user") bubble.textContent = message.text;
      else {
        if (message.transaction) {
          const live = transactions.find(
            (row) => row.id === message.transaction.id,
          );
          bubble.append(txRow(live || message.transaction));
          const confirmation = node(
            "div",
            "confirmation" + (live ? "" : " undone"),
            live ? "Added to Transactions" : "Removed from Transactions",
          );
          confirmation.prepend(icon(live ? "check-icon" : "undo-icon"));
          bubble.append(confirmation);
          if (live) {
            const actions = node("div", "reply-actions");
            actions.append(
              button("Edit", "", () => editTransaction(live.id), "edit-icon"),
              button(
                "Undo",
                "",
                () => {
                  deleteTransaction(live.id);
                  renderData();
                  renderChat();
                  input.focus({ preventScroll: true });
                },
                "undo-icon",
              ),
            );
            bubble.append(actions);
          }
        }
        bubble.append(node("p", "", message.text));
        if (message.details?.length) {
          const detail = node("div", "answer-detail");
          const maximum = Math.max(
            ...message.details.map(([, amount]) => amount),
          );
          for (const [category, amount] of message.details) {
            const row = node("div");
            const bar = node("i");
            bar.style.setProperty(
              "--share",
              (maximum ? (amount / maximum) * 100 : 0) + "%",
            );
            row.append(
              node("span", "", category),
              node("strong", "", money(amount)),
              bar,
            );
            detail.append(row);
          }
          bubble.append(detail);
        }
      }
      chat.append(bubble);
    }
    scrollChat();
  }

  function addTransaction(name, category, amount, type = "expense") {
    const transaction = {
      id: "added-" + nextId++,
      date: currentMonth + "-28",
      name,
      category,
      amount,
      type,
    };
    transactions.unshift(transaction);
    renderData();
    return {
      role: "assistant",
      transaction: { ...transaction },
      text: `Tracked ${money(amount)} ${type === "income" ? "as income" : "under " + category}.`,
    };
  }

  function answer(text) {
    const normalized = text.toLowerCase().trim();
    const match = normalized.match(/\d[\d,]*/);
    const amount = match ? Number(match[0].replaceAll(",", "")) : null;
    const validAmount =
      Number.isSafeInteger(amount) && amount > 0 && amount <= 100000000;
    if (/^(?:how|where|what|which|total|compare)\b/.test(normalized)) {
      const month = monthData(currentMonth);
      if (/sav|kept|left/.test(normalized))
        return {
          role: "assistant",
          text:
            month.saved < 0
              ? `You spent ${money(month.saved)} more than your income in April (${month.rate}%).`
              : `You kept ${money(month.saved)} of your ${money(month.income)} income in April (${month.rate}%).`,
        };
      if (/dining|food|grocer/.test(normalized)) {
        const selected = month.categories.filter(([category]) =>
          /food/.test(normalized)
            ? ["Groceries", "Dining"].includes(category)
            : normalized.includes(category.toLowerCase()),
        );
        const total = selected.reduce((sum, [, value]) => sum + value, 0);
        return {
          role: "assistant",
          text: `You spent ${money(total)} on ${/food/.test(normalized) ? "food" : /grocer/.test(normalized) ? "groceries" : "dining"} in April.`,
          details: selected,
        };
      }
      if (/where|spend|spent|money|total/.test(normalized))
        return {
          role: "assistant",
          text: `You spent ${money(month.spent)} in April. Here is where your money went.`,
          details: month.categories,
        };
    }
    if (
      pendingCab &&
      validAmount &&
      /^(?:₹\s*)?\d[\d,]*(?:\s*(?:rupees|rs))?\s*[.!]?$/.test(normalized)
    ) {
      pendingCab = false;
      return addTransaction("Cab", "Travel", amount);
    }
    if (/\bcab\b/.test(normalized)) {
      if (validAmount) {
        pendingCab = false;
        return addTransaction("Cab", "Travel", amount);
      }
      pendingCab = true;
      return { role: "assistant", text: "How much was the cab fare?" };
    }
    if (validAmount) {
      if (/grocer/.test(normalized))
        return addTransaction(
          /\bmore\b/.test(normalized) ? "Groceries at More" : "Groceries",
          "Groceries",
          amount,
        );
      if (/salary/.test(normalized))
        return addTransaction("Salary", "Salary", amount, "income");
      if (/netflix|spotify|subscription/.test(normalized))
        return addTransaction("Netflix and Spotify", "Subscriptions", amount);
      if (/lunch|dinner|dining/.test(normalized))
        return addTransaction(
          /lunch/.test(normalized) ? "Lunch" : "Dining",
          "Dining",
          amount,
        );
    }
    return {
      role: "assistant",
      text: "Try a sample message such as “Spent 450 on groceries at More”, “Took a cab”, or “Where did my money go?”. This preview uses local sample data.",
    };
  }

  function updateComposer() {
    sendButton.disabled = !input.value.trim();
  }
  function fillComposer(text) {
    input.value = text;
    updateComposer();
    input.focus({ preventScroll: true });
  }

  for (const control of $$("[data-prompt]"))
    control.addEventListener("click", () =>
      fillComposer(control.dataset.prompt),
    );
  input.addEventListener("input", updateComposer);
  input.addEventListener("keydown", (event) => {
    if (event.key === "Enter" && !event.shiftKey) {
      event.preventDefault();
      composer.requestSubmit();
    }
  });
  composer.addEventListener("submit", (event) => {
    event.preventDefault();
    const text = input.value.trim();
    if (!text) return;
    messages.push({ role: "user", text }, answer(text));
    input.value = "";
    $(".voice-note").hidden = true;
    updateComposer();
    renderChat();
    input.focus({ preventScroll: true });
  });
  $(".voice-button").addEventListener("click", () => {
    $(".voice-note").hidden = false;
    fillComposer("Took a cab");
  });

  function openSheet(title, populate) {
    returnFocus = document.activeElement;
    $("#sheet-title").textContent = title;
    sheetContent.replaceChildren();
    populate(sheetContent);
    sheet.hidden = false;
    for (const child of phone.children) if (child !== sheet) child.inert = true;
    $(".sheet-close").focus({ preventScroll: true });
  }

  function closeSheet(restoreFocus = true) {
    sheet.hidden = true;
    for (const child of phone.children) child.inert = false;
    $("[data-sheet='more']").setAttribute("aria-expanded", "false");
    if (restoreFocus)
      (returnFocus?.isConnected ? returnFocus : heading).focus({
        preventScroll: true,
      });
  }
  $(".sheet-close").addEventListener("click", () => closeSheet());
  $(".sheet-backdrop").addEventListener("click", () => closeSheet());
  sheet.addEventListener("keydown", (event) => {
    if (event.key === "Escape") closeSheet();
    if (event.key === "Tab") {
      const targets = [
        ...sheet.querySelectorAll(
          "button:not([disabled]):not([tabindex='-1']), input, select",
        ),
      ];
      if (event.shiftKey && document.activeElement === targets[0]) {
        event.preventDefault();
        targets.at(-1).focus();
      } else if (!event.shiftKey && document.activeElement === targets.at(-1)) {
        event.preventDefault();
        targets[0].focus();
      }
    }
  });

  function sheetRow(text, subtitle, glyph, action) {
    const row = button("", "sheet-row", action);
    const copy = node("div");
    copy.append(node("strong", "", text));
    if (subtitle) copy.append(node("small", "", subtitle));
    if (glyph) row.append(icon(glyph));
    row.append(copy, icon("chevron-right"));
    return row;
  }

  function openMore() {
    $("[data-sheet='more']").setAttribute("aria-expanded", "true");
    openSheet("More", (content) => {
      const profile = node("div", "sheet-row");
      const copy = node("div");
      copy.append(
        node("strong", "", "Demo user"),
        node("small", "", "Personal workspace"),
      );
      profile.append(node("span", "avatar", "D"), copy);
      content.append(profile);
      for (const [route, description, glyph] of [
        ["planning", "Goals and commitments", "flag"],
        ["reports", "Patterns worth a look", "shield"],
        ["household", "Members and invitations", "people-icon"],
        ["settings", "Currency, theme, privacy", "settings-icon"],
      ]) {
        content.append(
          sheetRow(screenNames[route], description, glyph, () => {
            closeSheet(false);
            showScreen(route);
          }),
        );
      }
    });
  }

  function selectMonth(which, month) {
    if (which === "dashboard-month") {
      dashboardMonth = month;
      chartMonth = month;
      renderDashboard();
    } else {
      transactionMonth = month;
      filter = "all";
      renderTransactions();
    }
  }

  function openMonthPicker(which) {
    const selected =
      which === "dashboard-month" ? dashboardMonth : transactionMonth;
    openSheet(
      which === "dashboard-month" ? "Dashboard month" : "Transaction month",
      (content) => {
        for (const month of [...monthKeys].reverse()) {
          const row = sheetRow(
            monthLabel(month),
            month === selected ? "Selected" : "",
            "calendar",
            () => {
              selectMonth(which, month);
              closeSheet();
            },
          );
          if (month === selected) row.setAttribute("aria-current", "date");
          content.append(row);
        }
      },
    );
  }

  function editTransaction(id) {
    const transaction = transactions.find((row) => row.id === id);
    if (!transaction) return;
    openSheet("Edit transaction", (content) => {
      const form = node("form");
      const nameLabel = node("label", "", "Description");
      const name = node("input");
      name.required = true;
      name.maxLength = 80;
      name.value = transaction.name;
      nameLabel.append(name);
      const amountLabel = node("label", "", "Amount (INR)");
      const amount = node("input");
      amount.type = "number";
      amount.required = true;
      amount.min = 1;
      amount.max = 100000000;
      amount.step = 1;
      amount.value = transaction.amount;
      amountLabel.append(amount);
      const categoryLabel = node("label", "", "Category");
      const category = node("select");
      for (const value of categories.filter((value) =>
        transaction.type === "income" ? value === "Salary" : value !== "Salary",
      ))
        category.append(node("option", "", value));
      category.value = transaction.category;
      categoryLabel.append(category);
      const save = node("button", "save-edit", "Save changes");
      save.type = "submit";
      form.append(
        nameLabel,
        amountLabel,
        categoryLabel,
        save,
        button("Delete transaction", "delete-edit", () => {
          deleteTransaction(id);
          closeSheet(false);
          renderData();
          renderChat();
          heading.focus({ preventScroll: true });
        }),
      );
      form.addEventListener("submit", (event) => {
        event.preventDefault();
        if (!name.value.trim()) {
          name.setCustomValidity("Enter a description");
          name.reportValidity();
          return;
        }
        transaction.name = name.value.trim();
        transaction.amount = Number(amount.value);
        transaction.category = category.value;
        closeSheet(false);
        renderData();
        renderChat();
        heading.focus({ preventScroll: true });
      });
      name.addEventListener("input", () => name.setCustomValidity(""));
      content.append(form);
    });
  }

  for (const control of $$("[data-route]"))
    control.addEventListener("click", () => showScreen(control.dataset.route));
  for (const control of $$("[data-compose]"))
    control.addEventListener("click", () => {
      showScreen("assistant", false);
      input.focus({ preventScroll: true });
    });
  for (const control of $$("[data-filter]"))
    control.addEventListener("click", () => {
      filter = control.dataset.filter;
      renderTransactions();
    });
  for (const control of $$("[data-step]"))
    control.addEventListener("click", () => {
      const month =
        monthKeys[
          monthKeys.indexOf(transactionMonth) + Number(control.dataset.step)
        ];
      if (month) selectMonth("transaction-month", month);
    });
  for (const control of $$("[data-period]"))
    control.addEventListener("click", () => {
      period = Number(control.dataset.period);
      renderCashChart();
    });
  for (const control of $$("[data-sheet]"))
    control.addEventListener("click", () => {
      const kind = control.dataset.sheet;
      if (kind === "more") openMore();
      else if (kind === "household")
        openSheet("Choose household", (content) =>
          content.append(
            sheetRow(
              "Demo workspace",
              "Personal household · Owner",
              "people-icon",
              () => closeSheet(),
            ),
          ),
        );
      else openMonthPicker(kind);
    });

  function renderData() {
    renderDashboard();
    renderTransactions();
  }

  $(".reset").addEventListener("click", () => {
    transactions = seed.map((row) => ({ ...row }));
    messages = [];
    deleted = [];
    nextId = 0;
    pendingCab = false;
    dashboardMonth = currentMonth;
    transactionMonth = currentMonth;
    chartMonth = currentMonth;
    filter = "all";
    period = 6;
    input.value = "";
    $(".voice-note").hidden = true;
    updateComposer();
    renderData();
    renderChat();
    showScreen("assistant");
  });
  renderData();
  renderChat();
  updateComposer();
  showScreen("assistant", false);
  $(".appearance").hidden = false;
  $(".reset").hidden = false;
})();
