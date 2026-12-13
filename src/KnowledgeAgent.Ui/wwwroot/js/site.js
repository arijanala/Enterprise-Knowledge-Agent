(() => {
    for (const form of document.querySelectorAll("form[data-signout]")) {
        form.addEventListener("submit", () => {
            const button = form.querySelector("[data-signout-button]");
            if (button) {
                button.disabled = true;
                button.textContent = "Signing out…";
                window.setTimeout(() => {
                    // If the browser blocks or loses the OIDC handoff, let the user retry.
                    if (document.visibilityState === "visible" && button.isConnected) {
                        button.disabled = false;
                        button.textContent = "Sign out";
                    }
                }, 15000);
            }
        });
    }

    // The grouped navigation opens natively; close it when focus or the pointer leaves it so the
    // panel never covers the page while the user works somewhere else.
    for (const group of document.querySelectorAll("details[data-nav-group]")) {
        document.addEventListener("click", event => {
            if (group.open && !group.contains(event.target)) group.open = false;
        });
        document.addEventListener("keydown", event => {
            if (event.key === "Escape" && group.open) {
                group.open = false;
                group.querySelector("summary")?.focus();
            }
        });
        for (const link of group.querySelectorAll("a")) {
            link.addEventListener("click", () => { group.open = false; });
        }
    }

    for (const form of document.querySelectorAll("form[data-confirm]")) {
        form.addEventListener("submit", event => {
            if (!window.confirm(form.dataset.confirm)) {
                event.preventDefault();
            }
        });
    }
})();
