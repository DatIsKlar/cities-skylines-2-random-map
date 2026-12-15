/*!
 * Cities: Skylines II UI Module
 *
 * Id: RandomMap
 * Author: DatIsKlar
 * Version: 1.0.0
 * Dependencies:
 */

/*
 * The map generator panel. When the "Random Map" entry is selected in the new-game screen, the generator's
 * choices (preset, sea/land/river/lakes, sliders, base map, seed, roads) appear at the top of its detail column.
 *
 * MapDetail is wrapped to mark (via a React context) that the selected map is ours; DetailSection is wrapped to
 * put the panel above its content when that mark is set. Other uses of DetailSection are untouched.
 *
 * State comes from C# (RandomMapUISystem) as one JSON string, "randomMap.panel"; changes go back through
 * "randomMap.set"(key, value), which saves the mod's settings (the same ones as on its options page).
 *
 * Plain JS on purpose (no JSX, no bundler): the game exposes React and its APIs on window. An error boundary
 * keeps a failing panel from breaking the new-game screen.
 */

const GENERATOR_ID = "RandomMap.Generator";
const MAP_DETAIL = "game-ui/menu/components/new-game-screen/map-detail/map-detail.tsx";
const DETAIL_SECTION = "game-ui/menu/components/shared/detail-section/detail-section.tsx";

const TEXT_INPUT = "game-ui/common/input/text/text-input.tsx";

let React;
let API;
let panel$;
let Field;
let TextInput;
let OursContext;

/*
 * Self-test probe (dev builds only: the "randomMap.probe" binding exists there). Rows register their label, shown
 * value and step function while rendering; the probe reports them and clicks the arrows, by a real DOM click when the
 * element can be found, else through the same handler.
 */
let probeRows = {};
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

const styles = {
    panel: { display: "flex", flexDirection: "column", marginBottom: "12rem" },
    heading: {
        margin: "16rem 24rem 6rem 24rem", fontSize: "18rem", textTransform: "uppercase",
        color: "var(--menuTitleNormal)", letterSpacing: "1rem",
    },
    info: { margin: "0 24rem 10rem 24rem", fontSize: "14rem", lineHeight: 1.4, opacity: 0.8 },
    cycler: { display: "flex", flexDirection: "row", alignItems: "center", justifyContent: "flex-end" },
    arrow: {
        width: "28rem", height: "28rem", display: "flex", alignItems: "center", justifyContent: "center",
        borderRadius: "4rem", backgroundColor: "rgba(255,255,255,0.08)", cursor: "pointer", fontSize: "18rem",
        margin: "0 4rem",
    },
    value: { minWidth: "150rem", textAlign: "center", padding: "0 6rem" },
    dim: { opacity: 0.55 },
    button: {
        padding: "3rem 10rem", margin: "0 0 0 6rem", borderRadius: "4rem", backgroundColor: "rgba(255,255,255,0.10)",
        cursor: "pointer", fontSize: "14rem",
    },
};

/** "‹ value ›": arrows step through options; clicking the value steps forward. */
function Cycler({ options, current, onPick, dim, probeLabel }) {
    const n = options.length;
    const index = n ? Math.max(0, options.findIndex((o) => o.id === current)) : 0;
    const step = (d) => {
        if (!n) return;
        onPick(options[((index + d) % n + n) % n].id);
    };
    const name = n ? options[index].name : current;
    const id = "rm-" + slug(probeLabel || "");
    if (probeLabel) {
        probeRows[probeLabel] = { value: name, step, options: n, id };
    }
    return h("div", { style: styles.cycler, id: id + "-row" },
        h("div", { style: styles.arrow, id: id + "-prev", onClick: () => step(-1), onMouseEnter: () => playSound("hover-item") }, "‹"),
        h("div", { style: dim ? { ...styles.value, ...styles.dim } : styles.value, id: id + "-value", onClick: () => step(1) }, name),
        h("div", { style: styles.arrow, id: id + "-next", onClick: () => step(1), onMouseEnter: () => playSound("hover-item") }, "›"));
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
    const id = "rm-" + slug(probeLabel || "");
    if (probeLabel) {
        probeRows[probeLabel] = { value: value + " %", step, options: 0, id };
    }
    return h("div", { style: styles.cycler, id: id + "-row" },
        h("div", { style: styles.arrow, id: id + "-prev", onClick: () => step(-1), onMouseEnter: () => playSound("hover-item") }, "−"),
        h("div", { style: styles.value, id: id + "-value" }, value + " %"),
        h("div", { style: styles.arrow, id: id + "-next", onClick: () => step(1), onMouseEnter: () => playSound("hover-item") }, "+"));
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

/**
 * The seed: a box showing the seed the next map will use (typed, or rolled in advance), a dice for a new
 * one, and whether it stays for every map or changes after each. A typed seed is taken when the box loses
 * focus or Enter is pressed; anything that is not a positive number puts the shown seed back.
 */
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
    const props = {
        value: text,
        maxLength: 10,
        style: { width: "130rem", textAlign: "right" },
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
    };
    return TextInput ? h(TextInput, props) : h("input", { ...props, type: "text" });
}

function GeneratorPanel() {
    probeRows = {};
    const json = API.useValue(panel$);
    let s = null;
    try {
        s = json ? JSON.parse(json) : null;
    } catch (e) {
        s = null;
    }
    if (!s) {
        return null;
    }
    const custom = s.preset === "Custom";

    return h("div", { style: styles.panel, id: "rm-panel" },
        h("div", { style: styles.heading }, "Map generator"),
        Row("Preset", h(Cycler, { options: s.presets, current: s.preset, onPick: (v) => set("preset", v) })),
        h("div", { style: styles.info }, s.presetInfo),
        Row("Sea", h(Cycler, { options: s.seas, current: s.sea, dim: !custom, onPick: (v) => set("sea", v) })),
        Row("Land", h(Cycler, { options: s.lands, current: s.land, dim: !custom, onPick: (v) => set("land", v) })),
        Row("River", h(Cycler, { options: s.rivers, current: s.river, dim: !custom, onPick: (v) => set("river", v) })),
        Row("Lakes", h(Cycler, { options: s.lakeOptions, current: s.lakes, dim: !custom, onPick: (v) => set("lakes", v) })),
        Row("Streams", h(Cycler, { options: s.streamOptions, current: s.streams, onPick: (v) => set("streams", v) })),
        Row("Hills and mountains", h(Stepper, { value: s.hills, min: 50, max: 200, onPick: (v) => set("hills", v) })),
        Row("Water", h(Stepper, { value: s.water, min: 50, max: 200, onPick: (v) => set("water", v) })),
        Row("Natural resources", h(Stepper, { value: s.resources, min: 50, max: 200, onPick: (v) => set("resources", v) })),
        Row("Forest", h(Stepper, { value: s.forest, min: 0, max: 150, onPick: (v) => set("forest", v) })),
        Row("Region", h(Cycler, { options: s.regions, current: s.region, onPick: (v) => set("region", v) })),
        Row(s.region === "BaseMap" ? "Climate (base map)" : "Base map", h(Cycler, { options: s.baseMaps, current: s.baseMap, onPick: (v) => set("baseMap", v) })),
        Row("Seed", h("div", { style: styles.cycler },
            h(SeedBox, { seed: s.seed }),
            h("div", { style: styles.button, onClick: () => set("dice", ""), title: "New random seed" }, "Roll"))),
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
    try {
        TextInput = registry.get(TEXT_INPUT, "TextInput");
    } catch (e) {
        TextInput = null;
    }
    try {
        Field = registry.get(DETAIL_SECTION, "Field");
        if (typeof Field !== "function" && typeof Field !== "object") {
            throw new Error("no Field");
        }
    } catch (e) {
        // A plain label-and-value row if the game's own one has moved.
        Field = ({ label, children }) => h("div", { style: { display: "flex", flexDirection: "row", alignItems: "center", justifyContent: "space-between", padding: "0 24rem", minHeight: "36rem" } },
            h("div", { style: { textTransform: "uppercase", color: "var(--menuTitleNormal)" } }, label), children);
    }
    OursContext = React.createContext(false);
    const Boundary = makeBoundary();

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
        return h(Original, { ...props, content });
    });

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
                // The "Random Map" entry in the map list; the click bubbles up to the entry's own handler.
                // Since the 2026-12 update a Game Mode screen (Easy / Normal) comes first: pick the last mode offered
                // (Normal), then the next "select" finds the map list.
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
                report.panel = !!panel;
                report.panelRect = rectOf(panel);
                report.screen = { w: window.innerWidth, h: window.innerHeight };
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
            default:
                report.error = "unknown verb";
        }
    } catch (e) {
        report.error = String(e);
    }
    // A modal in front of the screen ("Loading playset content..." since the 2026-12 update): the player cannot
    // click yet and screenshots show only the dialog.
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
    // Polling as well, in case the subscription's listener is not called for values set before it existed.
    setInterval(() => check(sub && sub.value !== undefined ? sub.value : probe$.value), 250);
    window.addEventListener("error", (e) => {
        if (probeErrors.length < 200) {
            probeErrors.push("window error: " + (e && e.message));
        }
    });
}
