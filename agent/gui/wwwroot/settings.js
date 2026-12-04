"use strict";
// This dialog moves no state into a second UI model. The existing controls and
// their acknowledgement/save handlers remain the sole editors of settings.
(() => {
    const dialog = document.querySelector("#settings-dialog");
    const open = document.querySelector("#settings-open");
    const close = document.querySelector("#settings-close");

    open.addEventListener("click", () => {
        if (dialog.open) return;
        dialog.showModal();
        void loadFunding();
        void loadLocalProviders();
        dialog.querySelector('[role="tab"][aria-selected="true"]').focus();
    });
    close.addEventListener("click", () => dialog.close());
    dialog.addEventListener("close", () => open.focus({ preventScroll: true }));
    dialog.addEventListener("shown.bs.tab", () => {
        dialog.querySelector(".settings-body").scrollTop = 0;
    });
    async function loadFunding() {
        const list = document.querySelector("#funding-choices");
        const status = document.querySelector("#funding-status");
        status.textContent = "Loading configured funding…";
        list.replaceChildren();
        try {
            const response = await fetch("./peers/choices", {
                credentials: "same-origin", redirect: "error", cache: "no-store",
                headers: { "X-Ensemble-Peers": "1" }, signal: AbortSignal.timeout(10000)
            });
            if (!response.ok) throw new Error("funding unavailable");
            const choices = (await response.json()).funding_choices || [];
            const groups = new Map();
            for (const choice of choices) {
                if (!groups.has(choice.vendor_id)) groups.set(choice.vendor_id, []);
                groups.get(choice.vendor_id).push(choice);
            }
            for (const rows of groups.values()) {
                const label = document.createElement("label");
                label.textContent = rows[0].vendor + " ";
                const select = document.createElement("select");
                select.className = "form-select";
                select.setAttribute("aria-label", rows[0].vendor + " default funding");
                select.add(new Option("Choose default funding", ""));
                for (const [index, row] of rows.entries()) {
                    const option = new Option(row.label, String(index));
                    option.selected = row.selected;
                    select.add(option);
                }
                // A sole available binding already resolves without a saved default.
                if (rows.length === 1 && !rows.some(row => row.selected)) select.value = "0";
                const savedStatus = document.createElement("span");
                savedStatus.setAttribute("role", "status");
                let confirmed = select.value;
                select.onchange = async () => {
                    if (select.value === "") return;
                    select.disabled = true;
                    savedStatus.textContent = " Saving…";
                    try {
                        const response = await fetch("./models/funding", {
                            method: "POST", credentials: "same-origin", redirect: "error", cache: "no-store",
                            headers: { "Content-Type": "application/json", "X-Ensemble-Peers": "1" },
                            body: JSON.stringify({ offering: rows[Number(select.value)].offering }),
                            signal: AbortSignal.timeout(10000)
                        });
                        if (!response.ok) throw new Error("save refused");
                        confirmed = select.value;
                        savedStatus.textContent = " Saved";
                        status.textContent = "Select a model to apply its default funding; running Agents retain their current funding.";
                        document.dispatchEvent(new Event("ensemble-models-changed"));
                    } catch (_) {
                        select.value = confirmed;
                        savedStatus.textContent = " Save was not confirmed. Refresh funding to check, then choose again to retry.";
                    } finally { select.disabled = false; }
                };
                label.append(select, savedStatus); list.append(label);
            }
            status.textContent = choices.length ? "" : "No funding sources are configured for this host.";
        } catch (_) { status.textContent = "Funding settings unavailable. Refresh to retry."; }
    }
    document.querySelector("#funding-refresh").onclick = loadFunding;

    const localSettings = document.querySelector("#local-provider-settings");
    const providerPicker = document.querySelector("#local-provider-choice");
    const providerForm = document.querySelector("#local-provider-form");
    const providerStatus = document.querySelector("#local-provider-status");
    const fields = providerForm.elements;
    let localProviders = [];
    let savingProvider = false;
    const providerRequest = {
        credentials: "same-origin", redirect: "error", cache: "no-store",
        headers: { "X-Ensemble-Peers": "1" }
    };

    function showLocalProvider(id) {
        providerPicker.replaceChildren(new Option("Add a provider", ""));
        for (const { provider } of localProviders) providerPicker.add(new Option(provider.label, provider.id));
        providerPicker.value = id;
        providerForm.reset();
        const row = localProviders.find(entry => entry.provider.id === id);
        if (row) {
            const provider = row.provider;
            fields.label.value = provider.label;
            fields.address.value = provider.address;
            fields.surface.value = provider.surface;
            fields.mac.value = provider.wakeOnLanMac;
            fields.wakeTimeout.value = provider.wakeTimeoutSeconds ?? "";
            fields.concurrency.value = provider.inferenceConcurrency ?? "";
            fields.models.value = provider.models.map(model => model.name).join("\n");
            fields.stream.checked = provider.models.every(model => model.stream);
        }
        providerStatus.textContent = row?.restartRequired ? "Saved changes take effect when Ensemble restarts." : "";
    }

    async function loadLocalProviders() {
        if (savingProvider) return;
        try {
            const response = await fetch("./models/local-providers", { ...providerRequest, signal: AbortSignal.timeout(10000) });
            if (response.status === 404) return;
            localSettings.hidden = false;
            if (!response.ok) throw new Error();
            localProviders = await response.json();
            showLocalProvider(providerPicker.value);
        } catch (_) {
            if (!localSettings.hidden) providerStatus.textContent = "Local provider settings could not be loaded.";
        }
    }

    providerPicker.onchange = () => showLocalProvider(providerPicker.value);
    providerForm.onsubmit = async event => {
        event.preventDefault();
        if (savingProvider) return;
        const provider = {
            id: providerPicker.value, label: fields.label.value.trim(), address: fields.address.value.trim(),
            surface: fields.surface.value, wakeOnLanMac: fields.mac.value.trim(),
            wakeTimeoutSeconds: fields.wakeTimeout.value === "" ? null : fields.wakeTimeout.valueAsNumber,
            inferenceConcurrency: fields.concurrency.value === "" ? null : fields.concurrency.valueAsNumber,
            models: fields.models.value.split(/\r?\n/).map(line => line.trim()).filter(Boolean)
                .map(name => ({ name, stream: fields.stream.checked }))
        };
        savingProvider = true;
        localSettings.disabled = true;
        providerStatus.textContent = "Saving…";
        try {
            const response = await fetch("./models/local-providers", {
                ...providerRequest, method: "POST", signal: AbortSignal.timeout(10000),
                headers: { ...providerRequest.headers, "Content-Type": "application/json" },
                body: JSON.stringify(provider)
            });
            const result = await response.json().catch(() => null);
            if (!response.ok || !result) throw new Error(result?.error || "Save was not confirmed. Reopen Settings to check before retrying.");
            localProviders = localProviders.filter(row => row.provider.id !== result.provider.id).concat(result);
            showLocalProvider(result.provider.id);
            if (!result.restartRequired) {
                providerStatus.textContent = "Saved. Choose a model in the Agent header.";
                document.dispatchEvent(new Event("ensemble-models-changed"));
            }
        } catch (error) {
            providerStatus.textContent = error.message || "Save was not confirmed. Reopen Settings to check before retrying.";
        } finally {
            savingProvider = false;
            localSettings.disabled = false;
        }
    };
})();
