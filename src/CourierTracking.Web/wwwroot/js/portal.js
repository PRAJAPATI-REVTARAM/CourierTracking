// Small browser helpers for the operations workspace. No data is stored here beyond the theme cookie.
window.ctPortal = {
    // Theme choice: light, dark or system (follow the device). The cookie lets the server render it on the next visit.
    setTheme(choice) {
        const value = ["light", "dark", "system"].includes(choice) ? choice : "light";
        document.cookie = `ct_theme=${value}; path=/; max-age=31536000; SameSite=Lax${location.protocol === "https:" ? "; Secure" : ""}`;
        document.documentElement.dataset.theme = value === "system" ? (this.prefersDark() ? "dark" : "light") : value;
    },
    prefersDark() { return window.matchMedia("(prefers-color-scheme: dark)").matches; },
    // Tells the layout when the device switches between light and dark; returns the current setting.
    watchScheme(component) {
        this.unwatchScheme();
        const query = window.matchMedia("(prefers-color-scheme: dark)");
        const handler = e => {
            document.documentElement.dataset.theme = document.cookie.includes("ct_theme=system") ? (e.matches ? "dark" : "light") : document.documentElement.dataset.theme;
            component.invokeMethodAsync("SchemeChanged", e.matches);
        };
        query.addEventListener("change", handler);
        this.scheme = { query, handler };
        return query.matches;
    },
    unwatchScheme() {
        if (!this.scheme) return;
        this.scheme.query.removeEventListener("change", this.scheme.handler);
        this.scheme = null;
    },
    async download(fileName, contentType, streamRef) {
        const buffer = await streamRef.arrayBuffer();
        const url = URL.createObjectURL(new Blob([buffer], { type: contentType }));
        const a = document.createElement("a");
        a.href = url;
        a.download = fileName;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    },
    print() { window.print(); },
    focus(selector) { document.querySelector(selector)?.focus(); },
    scrollIntoView(id) { document.getElementById(id)?.scrollIntoView({ block: "nearest" }); },

    // City picker keys: arrows, Home/End and Enter are handled by the component (Enter must not submit the form while
    // the list is open); Escape and Tab close the list. Typing itself goes through the normal input event.
    combobox(input, component) {
        if (!input || input.dataset.combobox) return;
        input.dataset.combobox = "1";
        input.addEventListener("keydown", e => {
            const open = input.getAttribute("aria-expanded") === "true";
            const handled = ["ArrowDown", "ArrowUp"].includes(e.key) || (open && ["Enter", "Home", "End", "Escape"].includes(e.key));
            if (handled) e.preventDefault();
            if (handled || e.key === "Tab") component.invokeMethodAsync("Key", e.key);
            if (handled && e.key === "Escape") e.stopPropagation();
        });
        input.addEventListener("focus", () => input.select());
    },

    // Menus and popovers: a pointer press outside the element, or Escape, asks the component to close.
    dismiss: {
        handlers: new Map(),
        next: 1,
        open(element, component) {
            const id = this.next++;
            const onDown = e => { if (element && !element.contains(e.target)) component.invokeMethodAsync("Dismiss", false); };
            const onKey = e => { if (e.key === "Escape") { e.preventDefault(); component.invokeMethodAsync("Dismiss", true); } };
            document.addEventListener("pointerdown", onDown, true);
            document.addEventListener("keydown", onKey, true);
            this.handlers.set(id, { onDown, onKey });
            return id;
        },
        close(id) {
            const h = this.handlers.get(id);
            if (!h) return;
            document.removeEventListener("pointerdown", h.onDown, true);
            document.removeEventListener("keydown", h.onKey, true);
            this.handlers.delete(id);
        }
    },

    // Signature capture on a <canvas>. Strokes are kept only in the page until the agent confirms delivery;
    // the PNG is then streamed to the server, which validates and strips it before private storage.
    signature: {
        pads: new Map(),
        init(id) {
            const canvas = document.getElementById(id);
            if (!canvas || this.pads.get(id)?.canvas === canvas) return; // already set up for this element
            const ctx = canvas.getContext("2d");
            const ratio = Math.max(1, Math.min(window.devicePixelRatio || 1, 2));
            const rect = canvas.getBoundingClientRect();
            canvas.width = Math.round(rect.width * ratio);
            canvas.height = Math.round(rect.height * ratio);
            ctx.scale(ratio, ratio);
            const state = { canvas, ctx, drawing: false, strokes: 0, rect };
            const clear = () => {
                ctx.save();
                ctx.setTransform(1, 0, 0, 1, 0, 0);
                ctx.fillStyle = "#ffffff";
                ctx.fillRect(0, 0, canvas.width, canvas.height);
                ctx.restore();
                state.strokes = 0;
            };
            clear();
            ctx.lineWidth = 2.2; ctx.lineCap = "round"; ctx.lineJoin = "round"; ctx.strokeStyle = "#0f172a";
            const point = e => { const r = canvas.getBoundingClientRect(); return [e.clientX - r.left, e.clientY - r.top]; };
            canvas.addEventListener("pointerdown", e => { canvas.setPointerCapture(e.pointerId); state.drawing = true; ctx.beginPath(); ctx.moveTo(...point(e)); e.preventDefault(); });
            canvas.addEventListener("pointermove", e => { if (!state.drawing) return; ctx.lineTo(...point(e)); ctx.stroke(); e.preventDefault(); });
            const end = () => { if (state.drawing) { state.drawing = false; state.strokes++; } };
            canvas.addEventListener("pointerup", end);
            canvas.addEventListener("pointercancel", end);
            state.clear = clear;
            this.pads.set(id, state);
        },
        clear(id) { this.pads.get(id)?.clear(); },
        isEmpty(id) { return (this.pads.get(id)?.strokes ?? 0) === 0; },
        async png(id) {
            const pad = this.pads.get(id);
            if (!pad || pad.strokes === 0) return null;
            const blob = await new Promise(resolve => pad.canvas.toBlob(resolve, "image/png"));
            return new Uint8Array(await blob.arrayBuffer());
        },
        dispose(id) { this.pads.delete(id); }
    }
};
