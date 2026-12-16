/*!
 * Cities: Skylines II UI Module
 *
 * Id: RandomMap
 * Author: DatIsKlar
 * Version: 1.1.0
 * Dependencies:
 */

/*
 * The map generator panel. When the "Random Map" entry is selected in the new-game screen, CS2's generic
 * placeholder banner is replaced by a compact live 2D topographic map preview + the generator controls
 * (preset, collapsible custom parts, region + description, sliders, base map, seed, shareable map code, roads).
 *
 * MapDetail is wrapped to mark (via a React context) that the selected map is ours; DetailSection is wrapped to
 * hide the generic preview banner and place the generator panel above the map info. Other uses of DetailSection
 * are untouched.
 *
 * State comes from C# (RandomMapUISystem) on "randomMap.panel" (JSON) and "randomMap.preview" (async 2D PNG);
 * changes go back through "randomMap.set"(key, value) and "randomMap.requestPreview"(mode).
 *
 * Plain JS on purpose (no JSX, no bundler): the game exposes React and its APIs on window. An error boundary
 * keeps a failing panel from breaking the new-game screen.
 */

const GENERATOR_ID = "RandomMap.Generator";
const MAP_DETAIL = "game-ui/menu/components/new-game-screen/map-detail/map-detail.tsx";
const MAP_ITEM = "game-ui/menu/components/new-game-screen/map-grid/map-item.tsx";
const DETAIL_SECTION = "game-ui/menu/components/shared/detail-section/detail-section.tsx";

let React;
let API;
let panel$;
let preview$;
let thumb$;
let Field;
let OursContext;

/*
 * Self-test probe (dev builds only: the "randomMap.probe" binding exists there). Rows register their label, shown
 * value and step function while rendering; the probe reports them and clicks the arrows, by a real DOM click when the
 * element can be found, else through the same handler.
 */
let probeRows = {};
let probeMeta = { previewStatus: "idle", hasPreviewImage: false, mapCode: "", preset: "" };
const probeErrors = [];

function slug(label) {
    return String(label).replace(/[^A-Za-z]/g, "");
}

function h(type, props, ...children) {
    return React.createElement(type, props, ...children);
}

function playSound(name) {
    try {
        requestAnimationFrame(() => {
            try {
                API.trigger("audio", "playSound", name, 1);
            } catch (e) {
                /* silent */
            }
        });
    } catch (e) {
        /* silent */
    }
}

function set(key, value) {
    playSound("select-item");
    API.trigger("randomMap", "set", key, String(value));
}

function copyTextToClipboard(text) {
    try {
        if (navigator && navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
            navigator.clipboard.writeText(text);
            return true;
        }
    } catch (e) {
        /* fall through */
    }
    try {
        const ta = document.createElement("textarea");
        ta.value = text;
        ta.style.position = "fixed";
        ta.style.left = "-9999px";
        document.body.appendChild(ta);
        ta.select();
        const ok = document.execCommand && document.execCommand("copy");
        document.body.removeChild(ta);
        return !!ok;
    } catch (e) {
        return false;
    }
}

const styles = {
    panel: { display: "flex", flexDirection: "column", marginBottom: "10rem" },
    previewCard: {
        display: "flex", flexDirection: "row", alignItems: "stretch",
        margin: "8rem 20rem 6rem 20rem", padding: "10rem",
        borderRadius: "6rem", backgroundColor: "rgba(12, 16, 22, 0.58)",
        border: "1rem solid rgba(255, 255, 255, 0.12)",
    },
    previewImgWrap: {
        width: "160rem", height: "160rem", flexShrink: 0, position: "relative",
        borderRadius: "4rem", overflow: "hidden",
        backgroundColor: "rgba(18, 28, 40, 0.90)",
        border: "1rem solid rgba(255, 255, 255, 0.16)",
        display: "flex", alignItems: "center", justifyContent: "center",
    },
    previewImg: { width: "160rem", height: "160rem", display: "block" },
    previewBadge: {
        position: "absolute", left: "6rem", bottom: "6rem",
        padding: "2rem 7rem", borderRadius: "3rem",
        backgroundColor: "rgba(10, 14, 20, 0.78)", color: "#dce6f2", fontSize: "12rem",
    },
    previewInfoCol: {
        flex: 1, marginLeft: "14rem", display: "flex", flexDirection: "column",
        justifyContent: "space-between", minWidth: 0,
    },
    previewTopRow: {
        display: "flex", flexDirection: "row", alignItems: "center", justifyContent: "space-between",
    },
    heading: {
        fontSize: "16rem", textTransform: "uppercase",
        color: "var(--menuTitleNormal)", letterSpacing: "1rem",
    },
    previewRecipe: {
        fontSize: "14rem", color: "#eef2f6", lineHeight: 1.3, marginTop: "4rem",
    },
    previewSummary: {
        fontSize: "13rem", color: "#b8c7d8", lineHeight: 1.35, marginTop: "4rem",
    },
    legend: {
        display: "flex", flexDirection: "row", flexWrap: "wrap", alignItems: "center",
        fontSize: "11rem", color: "#9eb0c4", marginTop: "6rem",
    },
    legendItem: { display: "flex", flexDirection: "row", alignItems: "center", marginRight: "10rem" },
    swatch: { width: "8rem", height: "8rem", borderRadius: "2rem", marginRight: "4rem", display: "inline-block" },
    previewActions: {
        display: "flex", flexDirection: "row", alignItems: "center", marginTop: "8rem",
    },
    info: { margin: "0 24rem 6rem 24rem", fontSize: "13rem", lineHeight: 1.35, opacity: 0.78 },
    customGroup: {
        margin: "2rem 12rem 6rem 12rem", padding: "4rem 0",
        borderRadius: "4rem", backgroundColor: "rgba(255, 255, 255, 0.03)",
        border: "1rem solid rgba(255, 255, 255, 0.07)",
    },
    cycler: { display: "flex", flexDirection: "row", alignItems: "center", justifyContent: "flex-end" },
    arrow: {
        width: "26rem", height: "26rem", display: "flex", alignItems: "center", justifyContent: "center",
        borderRadius: "4rem", backgroundColor: "rgba(255,255,255,0.09)", cursor: "pointer", fontSize: "17rem",
        margin: "0 4rem",
    },
    value: { minWidth: "146rem", textAlign: "center", padding: "0 6rem" },
    dim: { opacity: 0.55 },
    button: {
        padding: "4rem 10rem", margin: "0 0 0 6rem", borderRadius: "4rem",
        backgroundColor: "rgba(255,255,255,0.11)", border: "1rem solid rgba(255,255,255,0.14)",
        color: "#eef2f6", cursor: "pointer", fontSize: "13rem",
    },
    smallBtn: {
        padding: "3rem 9rem", margin: "0 6rem 0 0", borderRadius: "4rem",
        backgroundColor: "rgba(255,255,255,0.11)", border: "1rem solid rgba(255,255,255,0.14)",
        color: "#eef2f6", cursor: "pointer", fontSize: "12rem",
    },
    darkInput: {
        height: "26rem", padding: "2rem 8rem", borderRadius: "4rem",
        backgroundColor: "rgba(14, 18, 24, 0.86)", color: "#eef2f6",
        border: "1rem solid rgba(255, 255, 255, 0.22)", fontSize: "14rem",
    },
    feedback: { fontSize: "12rem", color: "#8ad49c", marginLeft: "6rem" },
    feedbackErr: { fontSize: "12rem", color: "#f08a80", marginLeft: "6rem" },
};

/**
 * The shared body of Cycler and Stepper: "prev | value | next". The ids (rm-<slug>-row, -prev, -value, -next) and the
 * probeRows entry are what the self-test's menu check finds the row by, so they must stay as they are.
 */
function ArrowRow({ step, name, probeLabel, options, symbols, valueStyle, onValueClick }) {
    const id = "rm-" + slug(probeLabel || "");
    if (probeLabel) {
        probeRows[probeLabel] = { value: name, step, options, id };
    }
    return h("div", { style: styles.cycler, id: id + "-row" },
        h("div", { style: styles.arrow, id: id + "-prev", onClick: () => step(-1), onMouseEnter: () => playSound("hover-item") }, symbols[0]),
        h("div", { style: valueStyle, id: id + "-value", onClick: onValueClick }, name),
        h("div", { style: styles.arrow, id: id + "-next", onClick: () => step(1), onMouseEnter: () => playSound("hover-item") }, symbols[1]));
}

/** "‹ value ›": arrows step through options; clicking the value steps forward. */
function Cycler({ options, current, onPick, dim, probeLabel }) {
    const n = options.length;
    const index = n ? Math.max(0, options.findIndex((o) => o.id === current)) : 0;
    const step = (d) => {
        if (!n) return;
        onPick(options[((index + d) % n + n) % n].id);
    };
    const name = n ? options[index].name : current;
    return h(ArrowRow, {
        step, name, probeLabel, options: n, symbols: ["‹", "›"],
        valueStyle: dim ? { ...styles.value, ...styles.dim } : styles.value,
        onValueClick: () => step(1),
    });
}

/** A percentage in 10 % steps between min and max. */
function Stepper({ value, min, max, onPick, probeLabel }) {
    const clamp = (v) => Math.max(min, Math.min(max, v));
    const step = (d) => {
        const next = clamp(value + 10 * d);
        if (next !== value) {
            onPick(next);
        }
    };
    return h(ArrowRow, {
        step, name: value + " %", probeLabel, options: 0, symbols: ["−", "+"], valueStyle: styles.value,
    });
}

function Row(label, control) {
    const tagged = control && (control.type === Cycler || control.type === Stepper)
        ? React.cloneElement(control, { probeLabel: label })
        : control;
    if (!tagged || tagged === control) {
        probeRows[label] = probeRows[label] || { value: null, step: null, options: 0, id: null };
    }
    return h(Field, { label }, tagged);
}

/** Dark-styled seed box: typed seed is committed on blur or Enter. */
function SeedBox({ seed }) {
    const [text, setText] = React.useState(String(seed));
    const [editing, setEditing] = React.useState(false);
    React.useEffect(() => {
        if (!editing) {
            setText(String(seed));
        }
    }, [seed, editing]);
    const commit = () => {
        setEditing(false);
        const trimmed = text.trim();
        const num = /^[0-9]+$/.test(trimmed) ? Number(trimmed) : 0;
        if (num > 0 && num <= 2147483647 && num !== seed) {
            setText(String(num));
            set("seed", String(num));
        } else {
            setText(String(seed));
        }
    };
    return h("input", {
        type: "text",
        id: "rm-seed-input",
        value: text,
        maxLength: 10,
        style: { ...styles.darkInput, width: "124rem", textAlign: "right" },
        onFocus: () => setEditing(true),
        onChange: (e) => setText(e.target.value),
        onBlur: commit,
        onKeyDown: (e) => {
            if (e.keyCode === 13) {
                if (e.currentTarget && typeof e.currentTarget.blur === "function") {
                    e.currentTarget.blur();
                } else {
                    commit();
                }
            }
        },
    });
}

/** Dark-styled shareable map code box with Copy button & paste-to-apply. */
function CodeBox({ code, feedback, feedbackSeq }) {
    const [text, setText] = React.useState(code || "");
    const [editing, setEditing] = React.useState(false);
    const [copied, setCopied] = React.useState(false);
    const [shownFb, setShownFb] = React.useState("");
    const inputRef = React.useRef(null);

    React.useEffect(() => {
        if (!editing) {
            setText(code || "");
        }
    }, [code, editing]);

    React.useEffect(() => {
        if (!feedbackSeq || !feedback) {
            return;
        }
        setShownFb(feedback);
        const t = setTimeout(() => setShownFb(""), 2600);
        return () => clearTimeout(t);
    }, [feedback, feedbackSeq]);

    React.useEffect(() => {
        if (!copied) {
            return;
        }
        const t = setTimeout(() => setCopied(false), 1600);
        return () => clearTimeout(t);
    }, [copied]);

    const commit = () => {
        setEditing(false);
        const trimmed = text.trim();
        if (trimmed && trimmed !== code) {
            set("code", trimmed);
        } else {
            setText(code || "");
        }
    };

    const onCopy = () => {
        playSound("select-item");
        copyTextToClipboard(code || "");
        if (inputRef.current && typeof inputRef.current.select === "function") {
            inputRef.current.select();
        }
        setCopied(true);
    };

    return h("div", { style: { display: "flex", flexDirection: "column", alignItems: "flex-end" } },
        h("div", { style: styles.cycler },
            h("input", {
                ref: inputRef,
                type: "text",
                id: "rm-code-input",
                value: text,
                maxLength: 80,
                style: { ...styles.darkInput, width: "228rem", fontSize: "11.5rem", textAlign: "left" },
                onFocus: () => setEditing(true),
                onChange: (e) => setText(e.target.value),
                onBlur: commit,
                onKeyDown: (e) => {
                    if (e.keyCode === 13) {
                        if (e.currentTarget && typeof e.currentTarget.blur === "function") {
                            e.currentTarget.blur();
                        } else {
                            commit();
                        }
                    }
                },
            }),
            h("div", {
                id: "rm-code-copy",
                style: styles.button,
                onClick: onCopy,
                onMouseEnter: () => playSound("hover-item"),
            }, copied ? "Copied" : "Copy")),
        shownFb
            ? h("div", { style: shownFb.indexOf("Invalid") >= 0 ? styles.feedbackErr : styles.feedback }, shownFb)
            : null);
}

/** Compact live 2D shaded-relief map preview banner (replaces CS2's giant generic placeholder). */
function PreviewBanner({ s, preview }) {
    const stale = !preview || preview.key !== s.previewKey;
    const hasImg = !!(preview && preview.image);
    const loadingText = !hasImg ? "Generating preview..." : "Updating...";

    return h("div", { style: styles.previewCard, id: "rm-preview-card" },
        h("div", { style: styles.previewImgWrap },
            hasImg
                ? h("img", { src: preview.image, style: styles.previewImg, id: "rm-preview-img" })
                : h("div", { style: { fontSize: "12rem", color: "#9eb0c4", textAlign: "center", padding: "12rem" } }, "Rendering map..."),
            stale ? h("div", { style: styles.previewBadge }, loadingText) : null),
        h("div", { style: styles.previewInfoCol },
            h("div", null,
                h("div", { style: styles.previewTopRow },
                    h("div", { style: styles.heading }, "Map generator"),
                    h("div", {
                        id: "rm-reset-btn",
                        style: { ...styles.smallBtn, margin: 0 },
                        onClick: () => set("reset", ""),
                        onMouseEnter: () => playSound("hover-item"),
                    }, "Reset")),
                h("div", { style: styles.previewRecipe },
                    preview && preview.recipe ? preview.recipe : s.preset),
                h("div", { style: styles.previewSummary },
                    preview && preview.summary ? preview.summary : "Preview matches the upcoming seed #" + s.seed),
                h("div", { style: styles.legend },
                    h("span", { style: styles.legendItem }, h("span", { style: { ...styles.swatch, backgroundColor: "#ec4e48" } }), "Start"),
                    h("span", { style: styles.legendItem }, h("span", { style: { ...styles.swatch, backgroundColor: "#f6cc44" } }), "Highway"),
                    h("span", { style: styles.legendItem }, h("span", { style: { ...styles.swatch, backgroundColor: "#e0e4ee" } }), "Rail"))),
            h("div", { style: styles.previewActions },
                h("div", {
                    id: "rm-preview-btn",
                    style: styles.smallBtn,
                    onClick: () => {
                        playSound("select-item");
                        API.trigger("randomMap", "requestPreview", "force");
                    },
                    onMouseEnter: () => playSound("hover-item"),
                }, "Refresh"),
                h("div", {
                    id: "rm-roll-top",
                    style: styles.smallBtn,
                    onClick: () => set("dice", ""),
                    onMouseEnter: () => playSound("hover-item"),
                }, "New seed"))));
}

function GeneratorPanel() {
    probeRows = {};
    const json = API.useValue(panel$);
    const previewJson = API.useValue(preview$);
    let s = null;
    try {
        s = json ? JSON.parse(json) : null;
    } catch (e) {
        s = null;
    }
    let preview = null;
    try {
        preview = previewJson ? JSON.parse(previewJson) : null;
    } catch (e) {
        preview = null;
    }

    const previewKey = s ? s.previewKey : "";
    React.useEffect(() => {
        if (!previewKey) return;
        const timer = setTimeout(() => {
            try {
                API.trigger("randomMap", "requestPreview", "auto");
            } catch (e) {
                /* silent */
            }
        }, 380);
        return () => clearTimeout(timer);
    }, [previewKey]);

    if (!s) {
        return null;
    }

    probeMeta = {
        previewStatus: preview && preview.status ? preview.status : "pending",
        hasPreviewImage: !!(preview && preview.image && preview.image.indexOf("data:image/png;base64,") === 0),
        previewKeyMatches: !!(preview && preview.key === s.previewKey),
        mapCode: s.mapCode || "",
        preset: s.preset || "",
    };

    const custom = s.preset === "Custom";

    return h("div", { style: styles.panel, id: "rm-panel" },
        h(PreviewBanner, { s, preview }),
        Row("Preset", h(Cycler, { options: s.presets, current: s.preset, onPick: (v) => set("preset", v) })),
        h("div", { style: styles.info }, s.presetInfo),
        custom
            ? h("div", { style: styles.customGroup, id: "rm-custom-group" },
                Row("Sea", h(Cycler, { options: s.seas, current: s.sea, onPick: (v) => set("sea", v) })),
                Row("Land", h(Cycler, { options: s.lands, current: s.land, onPick: (v) => set("land", v) })),
                Row("River", h(Cycler, { options: s.rivers, current: s.river, onPick: (v) => set("river", v) })),
                Row("Lakes", h(Cycler, { options: s.lakeOptions, current: s.lakes, onPick: (v) => set("lakes", v) })))
            : null,
        Row("Region", h(Cycler, { options: s.regions, current: s.region, onPick: (v) => set("region", v) })),
        s.regionInfo ? h("div", { style: styles.info }, s.regionInfo) : null,
        Row("Streams", h(Cycler, { options: s.streamOptions, current: s.streams, onPick: (v) => set("streams", v) })),
        Row("Hills and mountains", h(Stepper, { value: s.hills, min: 50, max: 200, onPick: (v) => set("hills", v) })),
        Row("Water", h(Stepper, { value: s.water, min: 50, max: 200, onPick: (v) => set("water", v) })),
        Row("Natural resources", h(Stepper, { value: s.resources, min: 50, max: 200, onPick: (v) => set("resources", v) })),
        Row("Forest", h(Stepper, { value: s.forest, min: 0, max: 150, onPick: (v) => set("forest", v) })),
        Row(s.region === "BaseMap" ? "Climate (base map)" : "Base map", h(Cycler, { options: s.baseMaps, current: s.baseMap, onPick: (v) => set("baseMap", v) })),
        Row("Seed", h("div", { style: styles.cycler },
            h(SeedBox, { seed: s.seed }),
            h("div", { style: styles.button, onClick: () => set("dice", ""), onMouseEnter: () => playSound("hover-item"), title: "New random seed" }, "Roll"))),
        Row("Map code", h(CodeBox, { code: s.mapCode, feedback: s.codeFeedback, feedbackSeq: s.codeFeedbackSeq })),
        Row("Next map", h(Cycler, {
            options: [{ id: "new", name: "New seed" }, { id: "same", name: "Same seed" }],
            current: s.fixedSeed ? "same" : "new",
            onPick: (v) => set("seedMode", v),
        })),
        s.lastSeed > 0 && s.seed !== s.lastSeed
            ? h("div", { style: { ...styles.info, textAlign: "right" } },
                h("span", { style: styles.button, onClick: () => set("seed", "last") }, "Repeat last map (#" + s.lastSeed + ")"))
            : null,
        Row("Roads and rail", h(Cycler, {
            options: [{ id: "true", name: "Build new" }, { id: "false", name: "Keep base map's" }],
            current: s.own ? "true" : "false",
            onPick: (v) => set("own", v),
        })));
}

/** Keeps a failure in the panel from taking the new-game screen down with it. */
function makeBoundary() {
    return class PanelBoundary extends React.Component {
        constructor(props) {
            super(props);
            this.state = { failed: false };
        }

        static getDerivedStateFromError() {
            return { failed: true };
        }

        componentDidCatch(error) {
            probeErrors.push("panel failed: " + error);
            console.log("RandomMap: map generator panel failed: " + error);
        }

        render() {
            return this.state.failed ? null : this.props.children;
        }
    };
}

export default (registry) => {
    React = window.React;
    API = window["cs2/api"];
    panel$ = API.bindValue("randomMap", "panel", "");
    preview$ = API.bindValue("randomMap", "preview", "{}");
    thumb$ = API.bindValue("randomMap", "thumbnail", "");
    try {
        Field = registry.get(DETAIL_SECTION, "Field");
        if (typeof Field !== "function" && typeof Field !== "object") {
            throw new Error("no Field");
        }
    } catch (e) {
        // A plain label-and-value row if the game's own one has moved.
        Field = ({ label, children }) => h("div", { style: { display: "flex", flexDirection: "row", alignItems: "center", justifyContent: "space-between", padding: "0 24rem", minHeight: "34rem" } },
            h("div", { style: { textTransform: "uppercase", color: "var(--menuTitleNormal)" } }, label), children);
    }
    OursContext = React.createContext(false);
    const Boundary = makeBoundary();

    registry.extend(MAP_ITEM, "MapItem", (Original) => (props) => {
        if (!props.map || props.map.id !== GENERATOR_ID) {
            return h(Original, props);
        }
        const thumb = API.useValue(thumb$);
        const map = thumb ? { ...props.map, thumbnail: thumb } : props.map;
        return h(Original, { ...props, map });
    });

    registry.extend(MAP_DETAIL, "MapDetail", (Original) => (props) => {
        const ours = props.selectedMap != null && props.selectedMap.id === GENERATOR_ID;
        return h(OursContext.Provider, { value: ours }, h(Original, props));
    });

    registry.extend(DETAIL_SECTION, "DetailSection", (Original) => (props) => {
        const ours = React.useContext(OursContext);
        if (!ours) {
            return h(Original, props);
        }
        const content = h(React.Fragment, null, h(Boundary, null, h(GeneratorPanel, null)), props.content);
        const cls = (props.className ? props.className + " " : "") + "rm-detail-section";
        // Hide CS2's generic coastal placeholder banner: GeneratorPanel renders our live 2D topographic preview.
        return h(Original, { ...props, className: cls, preview: null, autoScroll: false, content });
    });

    if (typeof document !== "undefined" && !document.getElementById("rm-panel-style")) {
        const st = document.createElement("style");
        st.id = "rm-panel-style";
        // DetailSection's scrollable-content uses justify-content:flex-end, which pushes tall panels upward off-screen.
        st.textContent = ".rm-detail-section [class*=\"scrollable-content\"] { justify-content: flex-start !important; }";
        (document.head || document.documentElement).appendChild(st);
    }

    maybeStartProbe(panel$);
    console.log("RandomMap: map generator panel ready.");
};

// ---------------------------------------------------------------------------------------------------- self-test probe

function rectOf(el) {
    if (!el || !el.getBoundingClientRect) {
        return null;
    }
    const r = el.getBoundingClientRect();
    return { x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height) };
}

/** Clicks an element the way a player would; returns how ("click", "event") or null if it could not. */
function domClick(el) {
    if (!el) {
        return null;
    }
    try {
        if (typeof el.click === "function") {
            el.click();
            return "click";
        }
    } catch (e) {
        probeErrors.push("el.click failed: " + e);
    }
    try {
        for (const type of ["mousedown", "mouseup", "click"]) {
            el.dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true, button: 0 }));
        }
        return "event";
    } catch (e) {
        probeErrors.push("dispatchEvent failed: " + e);
    }
    return null;
}

/** Leaf elements whose text is exactly `text` (case ignored). */
function findByText(text) {
    const out = [];
    const want = text.toLowerCase();
    const all = document.getElementsByTagName("*");
    for (let i = 0; i < all.length; i++) {
        const el = all[i];
        if (el.childElementCount === 0 && el.textContent && el.textContent.trim().toLowerCase() === want) {
            out.push(el);
        }
    }
    return out;
}

function runProbe(command) {
    const bar = command.indexOf("|");
    if (bar < 0) {
        return;
    }
    const seq = command.substring(0, bar);
    const parts = command.substring(bar + 1).split(":");
    const report = { verb: parts[0] };
    try {
        switch (parts[0]) {
            case "select": {
                const hits = findByText("Random Map");
                report.found = hits.length;
                if (hits.length) {
                    report.method = domClick(hits[0]);
                } else {
                    const modes = findByText("Select mode");
                    report.modes = modes.length;
                    if (modes.length) {
                        report.modeMethod = domClick(modes[modes.length - 1]);
                    }
                }
                break;
            }
            case "dump": {
                const panel = document.getElementById("rm-panel");
                const img = document.getElementById("rm-preview-img");
                report.panel = !!panel;
                report.panelRect = rectOf(panel);
                report.screen = { w: window.innerWidth, h: window.innerHeight };
                report.preview = {
                    status: probeMeta.previewStatus,
                    hasImage: probeMeta.hasPreviewImage,
                    matchesKey: probeMeta.previewKeyMatches,
                    imgRect: rectOf(img),
                };
                report.mapCode = probeMeta.mapCode;
                report.preset = probeMeta.preset;
                report.rows = Object.keys(probeRows).map((label) => {
                    const r = probeRows[label];
                    const row = r.id ? document.getElementById(r.id + "-row") : null;
                    return { label, value: r.value, options: r.options, rect: rectOf(row) };
                });
                break;
            }
            case "click": {
                const label = parts[1];
                const d = Number(parts[2] || "1");
                const r = probeRows[label];
                report.label = label;
                if (!r) {
                    report.error = "no row";
                    break;
                }
                const el = r.id ? document.getElementById(r.id + (d < 0 ? "-prev" : "-next")) : null;
                report.method = domClick(el);
                if (!report.method && r.step) {
                    r.step(d);
                    report.method = "handler";
                }
                break;
            }
            case "set": {
                const key = parts[1];
                const val = parts.slice(2).join(":");
                set(key, val);
                report.key = key;
                report.val = val;
                break;
            }
            default:
                report.error = "unknown verb";
        }
    } catch (e) {
        report.error = String(e);
    }
    report.busy = findByText("Please wait").length > 0;
    report.errors = probeErrors.slice();
    API.trigger("randomMap", "probeReport", seq + "|" + JSON.stringify(report));
}

let probeStarted = false;

function maybeStartProbe(panelBinding) {
    if (!panelBinding) return;
    const checkDev = (raw) => {
        if (probeStarted || !raw) return;
        try {
            const parsed = JSON.parse(raw);
            if (parsed && parsed.devBuild) {
                probeStarted = true;
                startProbe();
            }
        } catch (e) {
            /* ignore */
        }
    };
    checkDev(panelBinding.value);
    try {
        panelBinding.subscribe(checkDev);
    } catch (e) {
        /* ignore */
    }
}

function startProbe() {
    let probe$;
    try {
        probe$ = API.bindValue("randomMap", "probe", "");
    } catch (e) {
        return;
    }
    let last = "";
    const check = (v) => {
        if (typeof v === "string" && v !== last && v.indexOf("|") > 0) {
            last = v;
            runProbe(v);
        }
    };
    let sub = null;
    try {
        sub = probe$.subscribe(check);
    } catch (e) {
        sub = null;
    }
    const timer = setInterval(() => check(sub && sub.value !== undefined ? sub.value : probe$.value), 250);
    const onError = (e) => {
        if (probeErrors.length < 200) {
            probeErrors.push("window error: " + (e && e.message));
        }
    };
    window.addEventListener("error", onError);
    // The probe lives as long as the page; stop it when the page goes away.
    window.addEventListener("pagehide", () => {
        clearInterval(timer);
        window.removeEventListener("error", onError);
        try {
            if (sub && typeof sub.unsubscribe === "function") sub.unsubscribe();
        } catch (e) {
            /* ignore */
        }
    }, { once: true });
}
