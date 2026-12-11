(() => {
    const config = document.getElementById("run-stream");
    if (!config || !window.EventSource) {
        return;
    }

    const runId = config.dataset.runId;
    const after = Number(config.dataset.after || 0);
    const source = new EventSource("/Run?handler=Events&id=" + encodeURIComponent(runId) + "&after=" + after);
    // The stream can replay steps the page already rendered (a reconnect, or a cursor behind the
    // markup), so track the highest sequence seen and ignore anything already shown.
    let lastSequence = after;

    source.addEventListener("step", event => {
        const step = JSON.parse(event.data);
        if (step.sequence <= lastSequence) {
            return;
        }
        lastSequence = step.sequence;
        const body = document.getElementById("steps-body");
        if (!body) {
            return;
        }
        const row = document.createElement("tr");
        const label = step.kind + (step.toolName ? " · " + step.toolName : "");
        const cells = [String(step.sequence), label, step.summary, step.createdAt];
        cells.forEach((value, index) => {
            const cell = document.createElement("td");
            if (index === 2) {
                const pre = document.createElement("pre");
                pre.textContent = value ?? "";
                cell.appendChild(pre);
            } else {
                cell.textContent = value ?? "";
            }
            row.appendChild(cell);
        });
        body.appendChild(row);
        window.scrollTo(0, document.body.scrollHeight);
    });

    // Status changes (queued to running, approval pending) and the final state are rendered
    // server-side, so reload when they happen.
    source.addEventListener("status", () => { source.close(); location.reload(); });
    source.addEventListener("end", () => { source.close(); location.reload(); });
})();
