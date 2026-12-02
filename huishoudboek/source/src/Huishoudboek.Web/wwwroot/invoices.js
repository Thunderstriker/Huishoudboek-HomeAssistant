(() => {
    const previewId = "invoice-previews";
    const previews = new Map();

    function clearPreviews() {
        for (const [node, url] of previews) {
            URL.revokeObjectURL(url);
            node.remove();
        }
        previews.clear();
    }

    async function addPreviews(event) {
        const input = event.target;
        if (!(input instanceof HTMLInputElement) || input.dataset.invoicePreview !== previewId) return;
        const target = document.getElementById(previewId);
        if (!target || previews.size + input.files.length > 6) return;
        for (const file of input.files) {
            if (file.size > 8 * 1024 * 1024) continue;
            const head = new Uint8Array(await file.slice(0, 8).arrayBuffer());
            const type = head[0] === 255 && head[1] === 216 ? "image/jpeg" :
                head[0] === 137 && head[1] === 80 && head[2] === 78 && head[3] === 71 ? "image/png" :
                    String.fromCharCode(...head).startsWith("%PDF-") ? "application/pdf" : null;
            if (!type || !target.isConnected) continue;
            const url = URL.createObjectURL(new Blob([file], { type }));
            const item = document.createElement("figure");
            const link = document.createElement("a");
            link.href = url;
            link.target = "_blank";
            link.rel = "noopener noreferrer";
            link.textContent = "Open origineel: " + file.name;
            if (type !== "application/pdf") {
                const image = document.createElement("img");
                image.src = url;
                image.alt = "";
                item.append(image);
            }
            item.append(link);
            previews.set(item, url);
            target.append(item);
        }
    }

    document.addEventListener("change", event => { void addPreviews(event); }, true);
    new MutationObserver(() => {
        for (const [node, url] of previews) {
            if (node.isConnected) continue;
            URL.revokeObjectURL(url);
            previews.delete(node);
        }
    }).observe(document.body, { childList: true, subtree: true });

    async function copy(value) {
        try {
            if (navigator.clipboard) {
                await navigator.clipboard.writeText(value);
                return;
            }
        } catch { /* Older Companion webviews may only support selection-based copying. */ }
        const field = document.createElement("textarea");
        field.value = value;
        field.readOnly = true;
        field.className = "sr-only";
        document.body.append(field);
        try {
            field.focus();
            field.select();
            if (!document.execCommand("copy")) throw new Error("Clipboard unavailable");
        } finally { field.remove(); }
    }

    window.huishoudboekInvoices = { clearPreviews, copy };

    const base = new URL(document.baseURI);
    if (window.parent === window || !base.pathname.startsWith("/api/hassio_ingress/")) return;
    // Modern Home Assistant sends an app route to the iframe after the ingress session is established.
    let lastPath;
    window.addEventListener("message", event => {
        if (event.source !== window.parent || event.origin !== location.origin || event.data?.type !== "home-assistant/properties") return;
        const path = event.data.route?.path;
        if (path === lastPath) return;
        lastPath = path;
        if (typeof path !== "string" || !/^\/facturen(?:\/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})?\/?$/i.test(path)) return;
        const destination = new URL(path.slice(1).replace(/\/$/, ""), base);
        if (destination.pathname !== location.pathname) location.replace(destination);
    });
    window.parent.postMessage({ type: "home-assistant/subscribe-properties" }, location.origin);
})();
