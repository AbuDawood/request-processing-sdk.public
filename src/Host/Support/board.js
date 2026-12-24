"use strict";

// The fragment keeps the list state local, including the reader's opaque continuation.
const view = document.querySelector("#view");
const health = document.querySelector("#health");
const filters = ["definition", "release", "node", "waitKind", "statusLongerThanSeconds", "waitLongerThanSeconds", "code"];
const clearDetail = { run: null, visit: null, operation: null, issue: null };
const pageSize = 6;
let pending;

function element(tag, text, css) {
  const node = document.createElement(tag);
  if (text != null) node.textContent = text;
  if (css) node.className = css;
  return node;
}

function path(state, changes) {
  const next = new URLSearchParams(state);
  for (const [key, value] of Object.entries(changes)) {
    if (value) next.set(key, value);
    else next.delete(key);
  }
  return "#" + next.toString();
}

function link(text, url, selected = false) {
  const node = element("a", text);
  node.href = url;
  if (selected) node.setAttribute("aria-current", "page");
  return node;
}

function table(headings, rows) {
  const grid = element("table");
  const header = grid.createTHead().insertRow();
  for (const heading of headings) {
    const cell = element("th", heading);
    cell.scope = "col";
    header.append(cell);
  }
  const body = grid.createTBody();
  for (const cells of rows) {
    const row = body.insertRow();
    cells.forEach((content, i) => {
      const cell = row.insertCell();
      cell.dataset.label = headings[i];
      cell.append(content ?? "—");
    });
  }
  return grid;
}

function facts(entries) {
  const list = element("dl", null, "facts");
  for (const [label, value] of entries) {
    if (value == null) continue;
    const pair = element("div");
    pair.append(element("dt", label), element("dd", value));
    list.append(pair);
  }
  return list;
}

const time = value => value ? value.slice(11, 19) : "—";
const title = value => value.charAt(0).toUpperCase() + value.slice(1);
const badge = status => element("span", title(status), "pill " + status);
function age(then, now) {
  if (!then) return "—";
  const seconds = Math.max(0, Math.floor((Date.parse(now) - Date.parse(then)) / 1000));
  return seconds < 60 ? seconds + "s" : Math.floor(seconds / 60) + "m " + (seconds % 60) + "s";
}

function coverage(c) {
  const labels = [];
  if (!c.available) labels.push("Unavailable");
  if (c.partial) labels.push("Partial coverage");
  if (c.stale) labels.push("Stale");
  health.classList.toggle("warn", labels.length > 0);
  health.replaceChildren(
    element("strong", labels.join(" · ") || "Full coverage"),
    element("span", "As of " + time(c.asOfUtc)),
    element("span", "Observed " + time(c.observedUtc)),
    element("span", "Projection lag " + (c.health.projectionLag ?? "unknown")));
  if (c.partial && c.available) health.append(element("span", "Counts cover verified records only."));
}

function message(title, description, links) {
  const panel = element("section", null, "panel blank");
  const actions = element("div", null, "links");
  actions.append(...links);
  panel.append(element("h2", title), element("p", description), actions);
  return panel;
}

function reader(state, signal) {
  return async (query, params) => {
    const response = await fetch("/inspection/" + query + "?" + new URLSearchParams(params), {
      signal, cache: "no-store", credentials: "omit", redirect: "error",
      headers: { "X-Sample-Cut": state.get("cut") === "later" ? "later" : "initial" }
    });
    if (!response.ok) throw response.status;
    const data = await response.json();
    signal.throwIfAborted();
    data.limited = response.headers.get("X-Sample-Access") === "limited";
    return data;
  };
}

function queryFrom(state) {
  const query = {};
  for (const key of [...filters, "cursor"]) {
    if (state.get(key)) query[key] = state.get(key);
  }
  if (state.get("status") === "open") query.hasOpenIssue = "true";
  else if (state.get("status")) query.status = state.get("status");
  if (state.get("ref")) query[state.get("by") === "correlationId" ? "correlationId" : "runId"] = state.get("ref");
  return query;
}

function bindFilters(panel, state, limited) {
  const form = panel.querySelector("form");
  const more = form.querySelector("#more");
  const area = form.querySelector("#filters");
  function expand(show) {
    more.setAttribute("aria-expanded", String(show));
    area.hidden = !show;
  }
  if (limited) {
    form.elements.by.querySelector('[value="correlationId"]').remove();
    form.elements.code.closest("label").remove();
  }
  for (const input of form.elements) {
    if (input.name && state.has(input.name)) input.value = state.get(input.name);
  }
  expand(filters.some(key => state.has(key)));
  more.onclick = () => expand(area.hidden);
  form.elements.status.onchange = () => form.requestSubmit();
  form.onsubmit = event => {
    event.preventDefault();
    const options = Object.fromEntries([...new FormData(form)].map(([key, value]) => [key, value.trim()]));
    if (!options.ref || options.by === "runId") delete options.by;
    location.hash = path({}, { ...options, cut: state.get("cut") });
  };
}

function runRow(state, summary, now) {
  const name = element("div");
  name.append(link(summary.runId, path(state, { run: summary.runId })), element("small", summary.release));
  const status = element("div");
  status.append(badge(summary.status));
  if (summary.stale || summary.partial) status.append(element("small", "Last verified", "due"));
  const node = element("div", summary.node ?? (summary.visit ? "Withheld" : "Intake"));
  if (summary.visit) node.append(element("small", "Visit " + summary.visit));
  const wait = element("div", summary.waitKind ? title(summary.waitKind) + " · " + age(summary.waitSinceUtc, now) : null);
  if (summary.dueUtc) {
    const label = summary.status === "retrying" ? "Retry " : "Due ";
    wait.append(element("small", label + time(summary.dueUtc)));
  }
  if (summary.overdue) wait.append(element("small", "Overdue", "due"));
  const issues = element("div", summary.openIssues ? summary.openIssues + " open" : "—");
  if (summary.latestCode) issues.append(element("small", summary.latestCode));
  return [name, status, node, age(summary.statusSinceUtc, now), wait.hasChildNodes() ? wait : "—", issues];
}

async function overview(state, read) {
  const root = document.querySelector("#overview").content.cloneNode(true);
  const cards = [...root.querySelectorAll(".cards a")];
  const query = queryFrom(state);
  const base = state.get("cut") === "later" ? { cut: "later" } : {};
  const page = await read("runs", { ...query, limit: pageSize });
  if (!page.coverage.available) {
    coverage(page.coverage);
    return message("Source unavailable", "No current count or workflow status can be confirmed.", []);
  }
  const totals = await Promise.all(cards.map(card => read("runs", { status: card.className, limit: 1 })));
  cards.forEach((card, i) => {
    const status = card.className;
    card.href = path(base, { status });
    if (state.get("status") === status && Object.keys(query).every(key => key === "status" || key === "cursor")) {
      card.setAttribute("aria-current", "page");
    }
    card.querySelector("strong").textContent = totals[i].total;
  });
  bindFilters(root, state, page.limited);
  root.querySelector("#runs span").textContent = "(" + page.total + ")";
  const results = root.querySelector("#results");
  if (page.items.length) {
    results.append(table(["Run / release", "Status", "Current node", "Status age ↓", "Wait / next due", "Issues"],
      page.items.map(item => runRow(state, item, page.coverage.asOfUtc))));
  } else {
    results.append(element("p", page.coverage.partial ? "No matches in the verified records." : "No matching runs in this view.", "blank"));
  }
  const nav = element("nav", null, "spread");
  nav.setAttribute("aria-label", "Run pages");
  const pages = element("div", null, "links");
  if (Object.keys(query).length) pages.append(link("Clear filters", path(base, {})));
  if (query.cursor) pages.append(link("First page", path(state, { cursor: null })));
  if (page.next) pages.append(link("Next page →", path(state, { cursor: page.next })));
  nav.append(element("span", "Oldest status first · " + page.items.length + " of " + page.total, "muted"), pages);
  results.append(nav);
  coverage(page.coverage);
  return root;
}

function obligations(rows, coverage, attempts) {
  const content = element("div", null, "section");
  if (!rows.length) {
    content.append(element("p", "No outstanding obligations in this view.", "muted"));
  }
  for (const row of rows) {
    const related = attempts.filter(a => row.operationId && a.operationId === row.operationId);
    const last = related.at(-1);
    const probe = last?.stage === "probe" && last.code === "receipt-query";
    const name = probe ? "Receipt probe " + last.probe : row.waitKind ? title(row.waitKind) + " wait" : title(row.status);
    const late = row.dueUtc && Date.parse(row.dueUtc) < Date.parse(coverage.asOfUtc);
    const when = row.status === "retrying" ? "Retry at " : "Due ";
    const line = element("div", null, "links");
    line.append(element("strong", name), element("span", (row.required ? "Required" : "Optional") +
      " · since " + time(row.sinceUtc) + " · " + age(row.sinceUtc, coverage.asOfUtc), "muted"));
    if (row.dueUtc) line.append(element("strong", (late ? "Overdue · " : "") + when + time(row.dueUtc), late ? "due" : ""));
    else if (row.waitKind) line.append(element("span", "No deadline", "muted"));
    content.append(line);
  }
  return content;
}

function operationPanel(operation, page) {
  const stages = {
    reserved: "Invocation reserved", decision: "Policy decision", redelivery: "Transport redelivery",
    probe: "Receipt probe", resolved: "Owner evidence", wake: "Provider wake", applied: "Provider application",
    conflict: "Disputed evidence"
  };
  const panel = element("section", null, "panel");
  const ids = new Set(page.items.filter(a => a.stage === "reserved").map(a => a.attemptId));
  panel.append(element("h3", operation + " · " + ids.size + (ids.size === 1 ? " invocation" : " invocations")));
  const rows = page.items.map(a => {
    const what = element("div", stages[a.stage] ?? "Observation", a.stage === "conflict" ? "due" : "");
    if (a.code) what.append(element("small", a.code));
    const attempt = element("div", a.attemptId + " · " + a.number + " of " + a.limit);
    attempt.append(element("small", a.policy));
    if (a.stage === "probe") what.append(element("small", "Probe " + a.probe));
    return [time(a.atUtc), what, attempt, a.receipt ?? (a.dueUtc ? "Retry " + time(a.dueUtc) : "—")];
  });
  panel.append(table(["Time UTC", "Evidence", "Attempt / policy", "Reference"], rows));
  return panel;
}

function incidentPanel(issue) {
  const panel = element("section", null, "panel");
  panel.append(element("h3", issue.id + (issue.resolvedUtc ? " · Resolved " + time(issue.resolvedUtc) : " · Open")));
  const content = element("div", null, "section");
  if (issue.resolvedUtc) {
    const resolution = issue.history.find(entry => entry.event === "resolved")?.resolution;
    content.append(element("strong", "Resolution · " + (resolution ?? "Verified")));
  }
  content.append(element("strong", issue.code),
    element("p", (issue.resolvedUtc ? "Original report · " : "") + issue.safeMessage),
    element("span", issue.severity + " · " + issue.count + (issue.count === 1 ? " report" : " reports") +
      (issue.operationId ? " · " + issue.operationId : ""), "muted"));
  panel.append(content, table(["Time UTC", "Event", "Code", "Resolution"],
    issue.history.map(h => [time(h.atUtc), title(h.event), h.code, h.resolution])));
  return panel;
}

async function detail(state, read) {
  const runId = state.get("run");
  const run = await read("run", { runId });
  const s = run.summary;
  const root = element("div");
  root.append(link("← Back to runs", path(state, clearDetail)));
  const heading = element("div", null, "title");
  heading.append(element("h2", s.runId), badge(s.status), element("span", s.release, "muted"));
  const summary = element("section", null, "panel");
  const now = run.coverage.asOfUtc;
  summary.append(facts([
    ["Current node", s.node ?? (s.visit ? "Withheld" : "Intake")], ["Machine", s.machine],
    ["Revision / sequence", s.revision + " / " + s.sequence], ["Visits closed", s.completedVisits + " of " + s.visit],
    ["Started", time(s.startedUtc)], ["Status since", time(s.statusSinceUtc)],
    ["Last progress", time(s.lastProgressUtc) + " · " + age(s.lastProgressUtc, now) + " ago"],
    ["Completed", s.completedUtc && time(s.completedUtc)], ["Correlation", s.correlationId],
    ["Open issues", s.openIssues]
  ]));
  root.append(heading, summary);
  if (!run.visits.length) {
    coverage(run.coverage);
    return root;
  }
  const visitId = state.get("visit") || run.visits.at(-1).visitId;
  if (!run.visits.some(visit => visit.visitId === visitId)) {
    coverage(run.coverage);
    root.append(message("Visit unavailable at this observation", "Choose a different observation or open the current visit.",
      [link("Current visit", path(state, { visit: null, operation: null, issue: null }))]));
    return root;
  }
  const item = await read("visit", { runId, visitId });
  const v = item.visit;
  const columns = element("div", null, "columns");
  const timeline = element("nav", null, "panel");
  timeline.setAttribute("aria-label", "Visit timeline");
  timeline.append(element("h3", "Visit timeline"));
  for (const visit of run.visits) {
    const step = link("Visit " + visit.visit + " · " + (visit.node ?? "Withheld"),
      path(state, { visit: visit.visitId, operation: null, issue: null }), visit.visitId === visitId);
    step.className = "step";
    step.append(element("small", time(visit.enteredUtc) + " · " + title(visit.status)));
    if (visit.issues.length) step.append(element("small", "Issues · " + visit.issues.join(", ")));
    timeline.append(step);
  }

  const stack = element("div");
  const overview = element("section", null, "panel");
  overview.append(element("h3", "Visit " + v.visit + " · " + (v.node ?? "Withheld") + " · " + title(v.status)));
  const info = element("div", null, "section");
  info.append(element("p", "Entered " + time(v.enteredUtc) +
    (v.exitedUtc ? " · Exited " + time(v.exitedUtc) + " (" + v.exitReason + ")" : " · Current visit") +
    (v.taskId ? " · Task " + v.taskId : ""), "muted"));
  if (v.operations.length || item.issues.length) {
    const links = element("div", null, "links");
    for (const op of v.operations) {
      links.append(link("Operation " + op, path(state, { visit: visitId, operation: op, issue: null }),
        op === state.get("operation")));
    }
    for (const issue of item.issues) {
      links.append(link(issue.id + (issue.resolvedUtc ? " · Resolved" : " · Open"),
        path(state, { visit: visitId, issue: issue.id, operation: null }), issue.id === state.get("issue")));
    }
    info.append(links);
  }
  overview.append(info);
  if (v.visit === s.visit) overview.append(obligations(run.obligations, run.coverage, item.attempts));
  else overview.append(element("p", "Earlier visit · Current progress is shown above.", "section muted"));
  stack.append(overview);

  if (state.has("issue")) {
    const issueId = state.get("issue");
    const result = await read("issues", { runId, visitId, issueId });
    if (!result.items.length) throw result.coverage.partial ? 503 : 404;
    stack.append(incidentPanel(result.items[0]));
  }
  if (state.has("operation")) {
    const operationId = state.get("operation");
    if (!v.operations.includes(operationId)) throw run.limited ? 403 : run.coverage.partial ? 503 : 404;
    const page = await read("attempts", { runId, operationId, limit: 100 });
    if (page.next) throw 503;
    if (page.items.length) stack.append(operationPanel(operationId, page));
    else stack.append(message("No attempts recorded", "The operation has no verified attempts in this view.", []));
  }
  // Keep an initially implicit selection stable when moving between observations.
  state.set("visit", visitId);
  columns.append(timeline, stack);
  root.append(columns);
  coverage(run.coverage);
  return root;
}

function linkObservations(state, cut) {
  for (const tab of document.querySelectorAll(".cut a")) {
    const selected = tab.id === cut;
    tab.href = path(state, { cut: tab.id === "later" ? "later" : null, cursor: selected ? state.get("cursor") : null });
    if (selected) tab.setAttribute("aria-current", "page");
    else tab.removeAttribute("aria-current");
  }
}

async function render() {
  pending?.abort();
  pending = new AbortController();
  const signal = pending.signal;
  const state = new URLSearchParams(location.hash.slice(1));
  const cut = state.get("cut") === "later" ? "later" : "initial";
  linkObservations(state, cut);
  view.setAttribute("aria-busy", "true");
  const read = reader(state, signal);
  try {
    const content = state.has("run") ? await detail(state, read) : await overview(state, read);
    signal.throwIfAborted();
    linkObservations(state, cut);
    view.replaceChildren(content);
  } catch (status) {
    if (signal.aborted) return;
    health.replaceChildren();
    const explanation = {
      400: "Check the filters and reference format.",
      403: "This view does not allow that lookup.",
      404: "This record is missing or outside the permitted scope.",
      409: "The page has expired. Restart this list to get a current count.",
      503: "Current evidence cannot be verified. Coverage may be incomplete."
    };
    const actions = [link("All runs", path({}, { cut }))];
    if (state.has("run")) actions.unshift(link("Back to runs", path(state, clearDetail)));
    if (status === 409) actions.unshift(link("Restart list", path(state, { cursor: null })));
    view.replaceChildren(message(status === 409 ? "Restart this page" : "View unavailable",
      explanation[status] ?? "The local inspection service did not return a usable response.", actions));
  } finally {
    if (!signal.aborted) {
      view.removeAttribute("aria-busy");
      view.focus({ preventScroll: true });
      window.scrollTo(0, 0);
    }
  }
}

window.addEventListener("hashchange", render);
render();
