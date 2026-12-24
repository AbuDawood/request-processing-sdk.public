"use strict";

const el = id => document.getElementById(id);
const source = el("source");
const results = el("results");
const preview = el("preview");
const statusLabel = el("status");
let revision = 0;
let article;

function element(tag, text, style) {
    const node = document.createElement(tag);
    if (text !== undefined) node.textContent = text;
    if (style) node.className = style;
    return node;
}

function status(label, style = "") {
    statusLabel.textContent = label;
    statusLabel.className = style;
}

function updateEditor() {
    revision++;
    const lines = source.value.split("\n").length;
    el("numbers").textContent = Array.from({ length: lines }, (_, i) => i + 1).join("\n");
    el("count").textContent = lines + " lines";
    el("numbers").scrollTop = source.scrollTop;
    results.replaceChildren();
    preview.replaceChildren(element("p", "Validate to see the updated graph.", "inside muted"));
    el("compare").disabled = false;
    status("Edited");
}

function showGraph(graph) {
    const meta = element("div", undefined, "meta");
    meta.append(element("strong", graph.releaseId + " @" + graph.releaseVersion),
        element("span", graph.states.length + " states · " + graph.edges.length + " transitions"));
    const nodes = element("div", undefined, "nodes");
    const path = new Set();
    let name = graph.start;
    // One connected path for orientation. The list below includes every branch and cycle.
    while (name && path.size < 3) {
        path.add(name);
        const end = graph.states.find(state => state.name === name).isTerminal;
        const start = name === graph.start;
        const box = element("div", name, "node" + (start ? " start" : end ? " end" : ""));
        box.append(element("small", start && end ? "Start & end" : start ? "Start" : end ? "End" : "State"));
        nodes.append(box);
        const next = graph.edges.find(edge => edge.state === name && !path.has(edge.target));
        if (!next || path.size === 3) break;
        const link = element("div", next.input, "link");
        link.append(element("b"));
        nodes.append(link);
        name = next.target;
    }
    const paths = element("div", undefined, "paths");
    for (const edge of graph.edges) {
        const row = element("div", undefined, "edge");
        row.append(element("span", edge.input, "signal"), element("span", edge.state + " → " + edge.target),
            element("code", edge.path, "path"));
        paths.append(row);
    }
    if (path.size < graph.states.length) {
        paths.prepend(element("p", "Additional states: " + graph.states.filter(x => !path.has(x.name))
            .map(x => x.name + (x.isTerminal ? " (end)" : "")).join(", "), "muted"));
    }
    preview.replaceChildren(meta, nodes, paths);
    status("Valid graph", "ok");
}

function showComparison({ before, after, firstDifference, scenarioDigest }, signals) {
    const valid = before.complete && after.complete;
    const outcome = !valid ? "Incomplete run" : firstDifference === null ? "Matching observations" :
        "First difference at step " + firstDifference;
    const table = element("table");
    const heading = table.createTHead().insertRow();
    heading.append(element("th", "Step"), element("th", "Original · " + before.status), element("th", "Draft · " + after.status));
    const body = table.createTBody();
    const evidence = element("details");
    evidence.append(element("summary", "Checkpoint details"), element("code", "Scenario " + scenarioDigest));
    for (let i = 0; i < Math.max(before.samples.length, after.samples.length); i++) {
        const row = body.insertRow();
        if (i === firstDifference) row.className = "delta";
        row.insertCell().textContent = i + " · " + (i === 0 ? "Start" : signals[i - 1] || "—");
        for (const run of [before, after]) {
            const point = run.samples[i];
            const cell = row.insertCell();
            if (!point) {
                cell.textContent = "—";
                continue;
            }
            const edge = point.fromState ? point.fromState + " → " : "";
            cell.append(element("strong", edge + point.state), element("small", "Visit " + point.visit + " · " + point.disposition));
            const side = run === before ? "Original" : "Draft";
            evidence.append(element("code", [side, i, point.visitId, point.checkpoint, point.sourcePath].join(" · ")));
        }
    }
    results.replaceChildren(element("strong", outcome), table, evidence);
}

async function review(operation) {
    const stamp = ++revision;
    results.replaceChildren();
    const signals = el("signals").value.split(",").map(s => s.trim()).filter(Boolean);
    const compare = operation === "compare";
    if (compare) results.append(element("p", "Running both definitions…", "muted"));
    el("compare").disabled = true;
    status("Checking…");
    try {
        const response = await fetch("/studio/" + operation, {
            method: "POST",
            headers: { "Content-Type": "application/json", "X-Studio": "preview" },
            body: JSON.stringify({ source: source.value, format: el("format").value, signals: compare ? signals : [] })
        });
        if (stamp !== revision) return;
        if (!response.ok) {
            const reasons = { 400: "Use up to 16 signals, each at most 80 characters.", 413: "Reduce the draft size.",
                429: "A comparison is still running. Try again shortly.", 504: "Observation timed out." };
            throw new Error(reasons[response.status] || "Review unavailable. Try again.");
        }
        const report = await response.json();
        if (stamp !== revision) return;
        if (!report.graph) {
            results.replaceChildren();
            status("Check source", "error");
            preview.replaceChildren();
            for (const item of report.diagnostics) {
                const problem = element("div", undefined, "problem");
                problem.append(element("strong", item.code), element("code", item.path + " · line " + item.line +
                    ", column " + item.column), element("p", item.message), element("p", item.suggestion, "muted"));
                preview.append(problem);
            }
            return;
        }
        showGraph(report.graph);
        if (report.comparison) showComparison(report.comparison, signals);
    } catch (error) {
        if (stamp !== revision) return;
        results.replaceChildren();
        status("Unavailable", "error");
        preview.replaceChildren(element("p", error.message, "inside"));
    } finally {
        if (stamp === revision) el("compare").disabled = false;
    }
}

function restore() {
    source.value = article;
    source.scrollTop = 0;
    el("format").value = "json";
    el("signals").value = "submit, accept";
    updateEditor();
    review("validate");
}

source.addEventListener("scroll", () => { el("numbers").scrollTop = source.scrollTop; });
source.addEventListener("input", updateEditor);
el("format").addEventListener("change", updateEditor);
el("signals").addEventListener("input", () => {
    revision++;
    results.replaceChildren();
    el("compare").disabled = false;
    if (statusLabel.textContent === "Checking…") updateEditor();
});
el("check").addEventListener("click", () => review("validate"));
el("compare").addEventListener("click", () => review("compare"));
el("reset").addEventListener("click", restore);
el("reset").disabled = true;
fetch("/studio/article").then(response => {
    if (!response.ok) throw new Error();
    return response.text();
}).then(text => {
    article = text;
    el("reset").disabled = false;
    if (revision === 0) restore();
}).catch(() => status("Example unavailable", "error"));
