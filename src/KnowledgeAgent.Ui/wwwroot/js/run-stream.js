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

    // Keep these labels and classes in step with UiStatus in Models/UiStatus.cs and the timeline CSS.
    const stepKinds = {
        Thought: { label: "Plan", tone: "badge", css: "step-thought" },
        ToolCall: { label: "Tool call", tone: "badge badge-info", css: "step-toolcall" },
        Observation: { label: "Observation", tone: "badge", css: "step-observation" },
        Answer: { label: "Answer", tone: "badge badge-ok", css: "step-answer" },
        Guardrail: { label: "Guardrail", tone: "badge badge-danger", css: "step-guardrail" },
        Approval: { label: "Approval", tone: "badge badge-warn", css: "step-approval" },
        SubAgent: { label: "Sub-agent", tone: "badge badge-info", css: "step-subagent" },
        ActionOutcome: { label: "Action outcome", tone: "badge badge-ok", css: "step-actionoutcome" }
    };

    function renderStep(step) {
        const body = document.getElementById("steps-body");
        if (!body) {
            return;
        }
        const kind = stepKinds[step.kind] ?? { label: step.kind ?? "Step", tone: "badge", css: "step-observation" };

        const item = document.createElement("li");
        item.className = "timeline-item " + kind.css;

        const marker = document.createElement("div");
        marker.className = "timeline-marker";
        marker.setAttribute("aria-hidden", "true");
        marker.textContent = String(step.sequence ?? "");

        const content = document.createElement("div");
        content.className = "timeline-body";

        const head = document.createElement("div");
        head.className = "timeline-head";

        const badge = document.createElement("span");
        badge.className = kind.tone;
        badge.textContent = kind.label;
        head.appendChild(badge);

        if (step.toolName) {
            const tool = document.createElement("span");
            tool.className = "timeline-tool";
            const code = document.createElement("code");
            code.textContent = step.toolName;
            tool.appendChild(code);
            head.appendChild(tool);
        }

        const time = document.createElement("span");
        time.className = "timeline-time";
        time.textContent = step.createdAt ?? "";
        head.appendChild(time);

        const summary = document.createElement("div");
        summary.className = "timeline-summary";
        const pre = document.createElement("pre");
        pre.textContent = step.summary ?? "";
        summary.appendChild(pre);

        content.appendChild(head);
        content.appendChild(summary);
        item.appendChild(marker);
        item.appendChild(content);
        body.appendChild(item);
    }

    source.addEventListener("step", event => {
        const step = JSON.parse(event.data);
        if (step.sequence <= lastSequence) {
            return;
        }
        lastSequence = step.sequence;
        renderStep(step);
    });

    // Status changes (queued to running, approval pending) and the final state are rendered
    // server-side, so reload when they happen.
    source.addEventListener("status", () => { source.close(); location.reload(); });
    source.addEventListener("end", () => { source.close(); location.reload(); });
})();
