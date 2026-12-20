/*!
 * Cities: Skylines II UI Module
 *
 * Id: RandomMap
 * Author: DatIsKlar
 * Version: 1.2.0
 * Dependencies:
 */

/*
 * The map generator panel (CS2-native Option 3 design). When the "Random Map" entry is selected in the new-game
 * screen, CS2's generic placeholder banner is replaced by a crisp live 2D topographic map preview + two-tab
 * generator controls (Terrain & Region | Sliders & Advanced), using CS2's native Overpass typography, official
 * CSS variables, and official Media/Glyphs/Dice.svg glyph.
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

const REGION_ACCENTS = {
    Random: "#afb9c4",
    BaseMap: "#919ca8",
    Alpine: "#c0e0f6",
    Fjords: "#5eb8e0",
    Subarctic: "#92c4d6",
    Boreal: "#569472",
    Highlands: "#7e9862",
    Continental: "#72a85c",
    Prairie: "#b8ae60",
    Mediterranean: "#c2a662",
    Subtropical: "#48a876",
    Tropical: "#34b886",
    DryHills: "#c08e56",
    Desert: "#d8a660",
    Australian: "#c4744e",
};

const REGION_SHORT = {
    Random: "Random",
    BaseMap: "Base map",
    Boreal: "Boreal",
    Highlands: "Highlands",
    Mediterranean: "Mediter.",
    Subtropical: "Subtrop.",
    DryHills: "Dry hills",
    Australian: "Australian",
};

let React;
let API;
let panel$;
let preview$;
let thumb$;
let OursContext;

/*
 * Self-test probe (dev builds only: the "randomMap.probe" binding exists there). Controls register their label,
 * shown value, step function, and DOM ids while rendering; the probe inspects layout and triggers real DOM clicks.
 */
let probeRows = {};
let probeMeta = { previewStatus: "idle", hasPreviewImage: false, mapCode: "", preset: "", tab: 0 };
let probeSetTab = null;
const probeErrors = [];
let probeActive = false;

function slug(label) {
    return String(label).replace(/[^A-Za-z0-9]/g, "");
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

function findOptionName(options, id, fallback) {
    if (!options || !options.length) return fallback || id || "";
    const hit = options.find((o) => o.id === id);
    return hit ? hit.name : (fallback || id || "");
}

const styles = {
    panel: {
        display: "flex",
        flexDirection: "column",
        padding: "8rem 20rem 2rem 20rem",
        position: "relative",
        color: "rgba(255, 255, 255, 0.88)",
    },
    // Top hero overview (Option B structure + Option 3 pure typography)
    hero: {
        display: "flex",
        flexDirection: "row",
        alignItems: "stretch",
        marginBottom: "11rem",
    },
    previewWrap: {
        width: "172rem",
        height: "172rem",
        flexShrink: 0,
        position: "relative",
        overflow: "hidden",
        backgroundColor: "rgba(12, 22, 36, 0.90)",
        border: "1rem solid rgba(255, 255, 255, 0.28)",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        cursor: "pointer",
    },
    previewImg: {
        width: "172rem",
        height: "172rem",
        display: "block",
    },
    previewBadge: {
        position: "absolute",
        left: "6rem",
        bottom: "6rem",
        padding: "2rem 7rem",
        borderRadius: "2rem",
        backgroundColor: "rgba(0, 0, 0, 0.78)",
        color: "rgba(255, 255, 255, 0.92)",
        fontSize: "11rem",
    },
    heroRight: {
        flex: 1,
        marginLeft: "16rem",
        display: "flex",
        flexDirection: "column",
        justifyContent: "space-between",
        minWidth: 0,
    },
    heroTitle: {
        fontSize: "15rem",
        fontWeight: 700,
        color: "#ffffff",
        textTransform: "uppercase",
        letterSpacing: "0.45rem",
        lineHeight: 1.2,
        whiteSpace: "nowrap",
        overflow: "hidden",
        textOverflow: "ellipsis",
    },
    heroSub: {
        fontSize: "12.5rem",
        color: "rgba(255, 255, 255, 0.66)",
        marginTop: "2rem",
        lineHeight: 1.25,
        whiteSpace: "nowrap",
        overflow: "hidden",
        textOverflow: "ellipsis",
    },
    statList: {
        display: "flex",
        flexDirection: "column",
        marginTop: "6rem",
    },
    statRow: {
        display: "flex",
        flexDirection: "row",
        justifyContent: "space-between",
        alignItems: "center",
        height: "17rem",
    },
    statKey: {
        fontSize: "11rem",
        color: "rgba(255, 255, 255, 0.62)",
        letterSpacing: "0.5rem",
        textTransform: "uppercase",
    },
    statVal: {
        fontSize: "12rem",
        fontWeight: 700,
        color: "#ffffff",
    },
    heroActions: {
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        marginTop: "6rem",
    },
    btnPrimary: {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
        width: 0,
        minWidth: 0,
        height: "30rem",
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(75, 195, 241, 0.20)",
        border: "1rem solid rgba(75, 195, 241, 0.78)",
        color: "#ffffff",
        fontSize: "12rem",
        fontWeight: 700,
        letterSpacing: "0.45rem",
        textTransform: "uppercase",
        cursor: "pointer",
        boxSizing: "border-box",
    },
    diceIcon: {
        width: "16rem",
        height: "16rem",
        marginRight: "7rem",
        display: "block",
    },
    btnNeutral: {
        width: "76rem",
        height: "30rem",
        marginLeft: "6rem",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(255, 255, 255, 0.12)",
        border: "1rem solid rgba(255, 255, 255, 0.22)",
        color: "rgba(255, 255, 255, 0.88)",
        fontSize: "11.5rem",
        letterSpacing: "0.35rem",
        textTransform: "uppercase",
        cursor: "pointer",
        flexShrink: 0,
    },
    seedRow: {
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        marginTop: "5rem",
    },
    seedWrap: {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
        width: 0,
        height: "27rem",
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        padding: "0 9rem",
        borderRadius: "3rem",
        backgroundColor: "rgba(0, 0, 0, 0.56)",
        border: "1rem solid rgba(255, 255, 255, 0.22)",
        minWidth: 0,
        boxSizing: "border-box",
    },
    seedTag: {
        fontSize: "10.5rem",
        color: "rgba(255, 255, 255, 0.62)",
        letterSpacing: "0.45rem",
        textTransform: "uppercase",
        marginRight: "8rem",
        flexShrink: 0,
    },
    seedInput: {
        flex: 1,
        minWidth: 0,
        height: "23rem",
        backgroundColor: "transparent",
        border: "none",
        color: "#ffffff",
        fontSize: "13rem",
        fontWeight: 700,
        outline: "none",
    },
    btnCopy: {
        width: "76rem",
        height: "27rem",
        marginLeft: "6rem",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(255, 255, 255, 0.12)",
        border: "1rem solid rgba(255, 255, 255, 0.22)",
        color: "rgba(255, 255, 255, 0.88)",
        fontSize: "11.5rem",
        letterSpacing: "0.35rem",
        textTransform: "uppercase",
        cursor: "pointer",
        flexShrink: 0,
    },
    legend: {
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        marginTop: "5rem",
        fontSize: "11rem",
        color: "rgba(255, 255, 255, 0.64)",
    },
    legendItem: {
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        marginRight: "14rem",
    },
    swatch: {
        width: "8rem",
        height: "8rem",
        borderRadius: "1rem",
        marginRight: "5rem",
        display: "inline-block",
    },

    // Native CS2 2-tab switcher
    tabBar: {
        display: "flex",
        flexDirection: "row",
        height: "32rem",
        borderRadius: "3rem",
        backgroundColor: "rgba(0, 0, 0, 0.34)",
        border: "1rem solid rgba(255, 255, 255, 0.20)",
        overflow: "hidden",
        marginBottom: "11rem",
    },
    tabBtn: {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
        width: 0,
        minWidth: 0,
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        fontSize: "12rem",
        letterSpacing: "0.55rem",
        textTransform: "uppercase",
        color: "rgba(255, 255, 255, 0.66)",
        cursor: "pointer",
        position: "relative",
        borderBottom: "2rem solid transparent",
        boxSizing: "border-box",
    },
    tabBtnActive: {
        backgroundColor: "rgba(255, 255, 255, 0.17)",
        color: "#ffffff",
        fontWeight: 700,
        borderBottom: "2rem solid #4bc3f1",
    },
    tabDivider: {
        width: "1rem",
        margin: "4rem 0",
        backgroundColor: "rgba(255, 255, 255, 0.16)",
    },

    // Tab 1 sections
    section: {
        display: "flex",
        flexDirection: "column",
        marginBottom: "9rem",
    },
    sectionLabel: {
        fontSize: "11rem",
        letterSpacing: "0.55rem",
        textTransform: "uppercase",
        color: "rgba(255, 255, 255, 0.66)",
        marginBottom: "5rem",
    },
    pillTrack: {
        display: "flex",
        flexDirection: "row",
        height: "29rem",
        borderRadius: "3rem",
        backgroundColor: "rgba(0, 0, 0, 0.30)",
        border: "1rem solid rgba(255, 255, 255, 0.13)",
        overflow: "hidden",
    },
    pillOpt: {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
        width: 0,
        minWidth: 0,
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        fontSize: "12rem",
        color: "rgba(255, 255, 255, 0.86)",
        cursor: "pointer",
        borderLeft: "1rem solid rgba(255, 255, 255, 0.10)",
        whiteSpace: "nowrap",
        padding: "0 4rem",
        boxSizing: "border-box",
    },
    pillOptFirst: {
        borderLeft: "none",
    },
    pillOptActive: {
        backgroundColor: "rgba(75, 195, 241, 0.20)",
        color: "#ffffff",
        fontWeight: 700,
        border: "1rem solid rgba(75, 195, 241, 0.78)",
    },

    // River 3x2 grid
    gridRow: {
        display: "flex",
        flexDirection: "row",
        marginBottom: "4rem",
    },
    gridCard: {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
        width: 0,
        minWidth: 0,
        height: "28rem",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(0, 0, 0, 0.30)",
        border: "1rem solid rgba(255, 255, 255, 0.13)",
        color: "rgba(255, 255, 255, 0.86)",
        fontSize: "12rem",
        cursor: "pointer",
        whiteSpace: "nowrap",
        marginRight: "5rem",
        boxSizing: "border-box",
    },
    gridCardLast: {
        marginRight: 0,
    },
    gridCardActive: {
        backgroundColor: "rgba(75, 195, 241, 0.20)",
        border: "1rem solid rgba(75, 195, 241, 0.78)",
        color: "#ffffff",
        fontWeight: 700,
    },

    // Paired 2-column row (Streams + Lakes)
    twoCol: {
        display: "flex",
        flexDirection: "row",
        marginBottom: "9rem",
    },
    colHalfLeft: {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
        width: 0,
        marginRight: "7rem",
        minWidth: 0,
    },
    colHalfRight: {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
        width: 0,
        marginLeft: "7rem",
        minWidth: 0,
    },

    // Region 5x3 grid with biome accent ticks
    regionCard: {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
        width: 0,
        height: "27rem",
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(0, 0, 0, 0.30)",
        border: "1rem solid rgba(255, 255, 255, 0.13)",
        color: "rgba(255, 255, 255, 0.86)",
        fontSize: "11.5rem",
        cursor: "pointer",
        marginRight: "4rem",
        overflow: "hidden",
        minWidth: 0,
        boxSizing: "border-box",
    },
    regionCardActive: {
        backgroundColor: "rgba(75, 195, 241, 0.20)",
        border: "1rem solid rgba(75, 195, 241, 0.78)",
        color: "#ffffff",
        fontWeight: 700,
    },
    regionTick: {
        width: "3rem",
        height: "15rem",
        marginLeft: "2rem",
        borderRadius: "1rem",
        flexShrink: 0,
    },
    regionTickActive: {
        height: "21rem",
    },
    regionLabel: {
        flex: 1,
        textAlign: "center",
        whiteSpace: "nowrap",
        overflow: "hidden",
        textOverflow: "ellipsis",
        padding: "0 3rem",
    },

    // Tab 2: Sliders & Advanced
    sliderRow: {
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        height: "38rem",
    },
    sliderLabel: {
        width: "180rem",
        flexShrink: 0,
        fontSize: "12rem",
        letterSpacing: "0.45rem",
        textTransform: "uppercase",
        color: "rgba(255, 255, 255, 0.86)",
    },
    sliderTrackHit: {
        flex: 1,
        height: "26rem",
        display: "flex",
        alignItems: "center",
        cursor: "pointer",
        position: "relative",
    },
    sliderTrack: {
        width: "100%",
        height: "6rem",
        borderRadius: "2rem",
        backgroundColor: "rgba(0, 0, 0, 0.50)",
        border: "1rem solid rgba(255, 255, 255, 0.18)",
        position: "relative",
    },
    sliderFill: {
        position: "absolute",
        left: 0,
        top: 0,
        height: "6rem",
        borderRadius: "2rem",
        backgroundColor: "#4bc3f1",
    },
    sliderThumb: {
        position: "absolute",
        top: "-5rem",
        width: "6rem",
        height: "14rem",
        marginLeft: "-3rem",
        borderRadius: "2rem",
        backgroundColor: "#ffffff",
    },
    sliderVal: {
        width: "56rem",
        flexShrink: 0,
        textAlign: "right",
        fontSize: "12.5rem",
        fontWeight: 700,
        color: "#ffffff",
    },
    divider: {
        height: "1rem",
        backgroundColor: "rgba(255, 255, 255, 0.14)",
        margin: "12rem 0 15rem 0",
    },
    advRow: {
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        marginBottom: "11rem",
        minHeight: "31rem",
    },
    advLabel: {
        width: "126rem",
        flexShrink: 0,
        fontSize: "12rem",
        letterSpacing: "0.45rem",
        textTransform: "uppercase",
        color: "rgba(255, 255, 255, 0.86)",
    },
    advControl: {
        flex: 1,
        display: "flex",
        flexDirection: "row",
        alignItems: "center",
        minWidth: 0,
    },
    codeInput: {
        flex: 1,
        minWidth: 0,
        height: "31rem",
        padding: "0 10rem",
        borderRadius: "3rem",
        backgroundColor: "rgba(0, 0, 0, 0.56)",
        border: "1rem solid rgba(255, 255, 255, 0.22)",
        color: "rgba(255, 255, 255, 0.90)",
        fontSize: "11.5rem",
        outline: "none",
    },
    applyBtn: {
        width: "74rem",
        height: "31rem",
        marginLeft: "6rem",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(255, 255, 255, 0.12)",
        border: "1rem solid rgba(255, 255, 255, 0.22)",
        color: "#ffffff",
        fontSize: "11.5rem",
        letterSpacing: "0.35rem",
        textTransform: "uppercase",
        cursor: "pointer",
        flexShrink: 0,
    },
    cyclerArrow: {
        width: "31rem",
        height: "31rem",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(255, 255, 255, 0.12)",
        border: "1rem solid rgba(255, 255, 255, 0.16)",
        color: "#ffffff",
        fontSize: "15rem",
        fontWeight: 700,
        cursor: "pointer",
        flexShrink: 0,
    },
    cyclerVal: {
        flex: 1,
        height: "31rem",
        margin: "0 4rem",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(0, 0, 0, 0.30)",
        border: "1rem solid rgba(255, 255, 255, 0.14)",
        color: "#ffffff",
        fontSize: "12.5rem",
        cursor: "pointer",
        whiteSpace: "nowrap",
        overflow: "hidden",
        textOverflow: "ellipsis",
        padding: "0 8rem",
    },
    repeatBtn: {
        flex: 1,
        height: "31rem",
        display: "flex",
        alignItems: "center",
        justifyContent: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(255, 255, 255, 0.12)",
        border: "1rem solid rgba(255, 255, 255, 0.20)",
        color: "rgba(255, 255, 255, 0.88)",
        fontSize: "12rem",
        cursor: "pointer",
    },
    feedbackOk: {
        fontSize: "11.5rem",
        color: "#8ad49c",
        marginTop: "-6rem",
        marginBottom: "8rem",
        marginLeft: "126rem",
    },
    feedbackErr: {
        fontSize: "11.5rem",
        color: "#f08a80",
        marginTop: "-6rem",
        marginBottom: "8rem",
        marginLeft: "126rem",
    },

    // Dedicated non-overlapping hover tooltip slot below the controls (zero layout shift, blank when idle)
    tooltipSlot: {
        height: "24rem",
        marginTop: "6rem",
        display: "flex",
        alignItems: "center",
    },
    tooltipBar: {
        width: "100%",
        height: "24rem",
        padding: "0 10rem",
        display: "flex",
        alignItems: "center",
        borderRadius: "3rem",
        backgroundColor: "rgba(10, 12, 14, 0.88)",
        border: "1rem solid rgba(255, 255, 255, 0.22)",
        color: "rgba(255, 255, 255, 0.92)",
        fontSize: "11rem",
        whiteSpace: "nowrap",
        overflow: "hidden",
        textOverflow: "ellipsis",
        pointerEvents: "none",
        boxSizing: "border-box",
    },
};

function buildProbeEntry(label, options, currentId, onPick, prevElId, nextElId) {
    const id = "rm-" + slug(label);
    const n = options ? options.length : 0;
    const idx = n ? Math.max(0, options.findIndex((o) => o.id === currentId)) : 0;
    const name = n ? options[idx].name : String(currentId || "");
    const step = (d) => {
        if (!n) return;
        const nextIdx = ((idx + d) % n + n) % n;
        onPick(options[nextIdx].id);
    };
    const nextIdx = n ? (idx + 1) % n : 0;
    const prevIdx = n ? (idx - 1 + n) % n : 0;
    return {
        value: name,
        step,
        options: n,
        id,
        nextElId: nextElId || (n ? id + "-opt-" + slug(options[nextIdx].id) : null),
        prevElId: prevElId || (n ? id + "-opt-" + slug(options[prevIdx].id) : null),
    };
}

function buildProbeSlider(label, value, min, max, onPick) {
    return {
        value: value + " %",
        step: (d) => {
            const next = Math.max(min, Math.min(max, value + 10 * d));
            if (next !== value) onPick(next);
        },
        options: 0,
        id: "rm-" + slug(label),
        nextElId: null,
        prevElId: null,
    };
}

/** Inline editable seed field inside the Hero block. */
function SeedInput({ seed }) {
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
    return h("div", { style: styles.seedWrap, id: "rm-Seed-row" },
        h("span", { style: styles.seedTag }, "Seed"),
        h("input", {
            type: "text",
            id: "rm-seed-input",
            value: text,
            maxLength: 10,
            style: styles.seedInput,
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
        }));
}

/** Hero top block: 1:1 live map preview on left + stats, New Seed (Dice.svg), Reset, Seed + Copy on right. */
function HeroOverview({ s, preview, onHover }) {
    const [copied, setCopied] = React.useState(false);
    React.useEffect(() => {
        if (!copied) return;
        const t = setTimeout(() => setCopied(false), 1600);
        return () => clearTimeout(t);
    }, [copied]);

    const stale = !preview || preview.key !== s.previewKey;
    const isErr = !stale && preview && preview.status === "error";
    const hasImg = !!(preview && preview.image);
    const loadingText = !hasImg ? "Generating preview..." : "Updating...";

    const seaName = findOptionName(s.seas, s.sea, s.sea);
    const landName = findOptionName(s.lands, s.land, s.land);
    const riverName = findOptionName(s.rivers, s.river, s.river);
    const regionName = findOptionName(s.regions, s.region, s.region);

    let titleText;
    if (s.sea === "Random" && s.land === "Random") {
        titleText = "Surprise Map";
    } else if (s.sea === "Random") {
        titleText = "Any Coast  ·  " + landName;
    } else if (s.land === "Random") {
        titleText = seaName + "  ·  Any Terrain";
    } else {
        titleText = seaName + "  ·  " + landName;
    }

    const subText = s.river === "Random"
        ? (preview && preview.recipe ? preview.recipe : regionName + " · Random river")
        : regionName + " · " + (s.river === "None" ? "No river" : "River: " + riverName.toLowerCase());

    const landStat = preview && typeof preview.landPct === "number" ? preview.landPct + "%" : "—";
    const lakesStat = preview && typeof preview.lakeCount === "number" ? String(preview.lakeCount) : "—";
    const climateStat = (preview && preview.biomeName) ? preview.biomeName : regionName;

    const onCopy = () => {
        playSound("select-item");
        copyTextToClipboard(s.mapCode || "");
        setCopied(true);
    };

    return h("div", { style: styles.hero, id: "rm-preview-card" },
        h("div", {
            style: styles.previewWrap,
            id: "rm-preview-btn",
            onClick: () => {
                playSound("select-item");
                API.trigger("randomMap", "requestPreview", "force");
            },
            onMouseEnter: () => onHover("Click map preview to force a refresh."),
            onMouseLeave: () => onHover(""),
        },
            hasImg
                ? h("img", { src: preview.image, style: styles.previewImg, id: "rm-preview-img" })
                : h("div", { style: { fontSize: "12rem", color: isErr ? "#f08a80" : "rgba(255, 255, 255, 0.65)", textAlign: "center", padding: "12rem" } },
                    isErr ? "Preview failed — click to retry" : "Rendering map..."),
            stale ? h("div", { style: styles.previewBadge }, loadingText) : null),
        h("div", { style: styles.heroRight },
            h("div", null,
                h("div", { style: styles.heroTitle }, titleText),
                h("div", { style: styles.heroSub }, subText),
                h("div", { style: styles.statList },
                    h("div", { style: styles.statRow },
                        h("span", { style: styles.statKey }, "Land"),
                        h("span", { style: styles.statVal }, landStat)),
                    h("div", { style: styles.statRow },
                        h("span", { style: styles.statKey }, "Lakes"),
                        h("span", { style: styles.statVal }, lakesStat)),
                    h("div", { style: styles.statRow },
                        h("span", { style: styles.statKey }, "Climate"),
                        h("span", { style: styles.statVal }, climateStat)))),
            h("div", null,
                h("div", { style: styles.heroActions },
                    h("div", {
                        id: "rm-roll-top",
                        className: "rm-btn-primary",
                        style: styles.btnPrimary,
                        onClick: () => set("dice", ""),
                        onMouseEnter: () => playSound("hover-item"),
                    },
                        h("img", { src: "Media/Glyphs/Dice.svg", style: styles.diceIcon }),
                        "New Seed"),
                    h("div", {
                        id: "rm-reset-btn",
                        className: "rm-btn",
                        style: styles.btnNeutral,
                        onClick: () => set("reset", ""),
                        onMouseEnter: () => playSound("hover-item"),
                    }, "Reset")),
                h("div", { style: styles.seedRow },
                    h(SeedInput, { seed: s.seed }),
                    h("div", {
                        id: "rm-code-copy",
                        className: "rm-btn",
                        style: styles.btnCopy,
                        onClick: onCopy,
                        onMouseEnter: () => {
                            playSound("hover-item");
                            onHover("Copy shareable map code: " + (s.mapCode || ""));
                        },
                        onMouseLeave: () => onHover(""),
                    }, copied ? "Copied" : "Copy")),
                h("div", { style: styles.legend },
                    h("span", { style: styles.legendItem }, h("span", { style: { ...styles.swatch, backgroundColor: "#ec4e48" } }), "Start"),
                    h("span", { style: styles.legendItem }, h("span", { style: { ...styles.swatch, backgroundColor: "#f6cc44" } }), "Highway"),
                    h("span", { style: styles.legendItem }, h("span", { style: { ...styles.swatch, backgroundColor: "#e0e4ee" } }), "Rail")))));
}

/** Flat CS2 segmented strip (Coastline, Terrain, Streams, Lakes, Next map). */
function PillStrip({ label, probeLabel, options, current, onPick, compact, onHover }) {
    const pLabel = probeLabel || label;
    const id = "rm-" + slug(pLabel);
    return h("div", { style: compact ? null : styles.section },
        label ? h("div", { style: styles.sectionLabel }, label) : null,
        h("div", { style: compact ? { ...styles.pillTrack, height: "28rem" } : styles.pillTrack, id: id + "-row" },
            (options || []).map((opt, i) => {
                const active = opt.id === current;
                const optStyle = {
                    ...styles.pillOpt,
                    ...(i === 0 ? styles.pillOptFirst : null),
                    ...(active ? styles.pillOptActive : null),
                    ...(compact ? { fontSize: "11.5rem" } : null),
                };
                return h("div", {
                    key: opt.id,
                    id: id + "-opt-" + slug(opt.id),
                    className: active ? "rm-opt-active" : "rm-opt",
                    style: optStyle,
                    onClick: () => onPick(opt.id),
                    onMouseEnter: () => {
                        playSound("hover-item");
                        if (onHover && opt.info) onHover(opt.name + " — " + opt.info);
                    },
                    onMouseLeave: () => { if (onHover && opt.info) onHover(""); },
                }, opt.name);
            })));
}

/** 3x2 self-explanatory River grid with hover descriptions. */
function RiverGrid({ options, current, onPick, onHover }) {
    const id = "rm-River";
    const rows = [options.slice(0, 3), options.slice(3, 6)];
    return h("div", { style: styles.section, id: id + "-row" },
        h("div", { style: styles.sectionLabel }, "River"),
        rows.map((row, ri) =>
            h("div", { key: ri, style: ri === rows.length - 1 ? { ...styles.gridRow, marginBottom: 0 } : styles.gridRow },
                row.map((opt, ci) => {
                    const active = opt.id === current;
                    const st = {
                        ...styles.gridCard,
                        ...(ci === row.length - 1 ? styles.gridCardLast : null),
                        ...(active ? styles.gridCardActive : null),
                    };
                    return h("div", {
                        key: opt.id,
                        id: id + "-opt-" + slug(opt.id),
                        className: active ? "rm-opt-active" : "rm-opt",
                        style: st,
                        onClick: () => onPick(opt.id),
                        onMouseEnter: () => {
                            playSound("hover-item");
                            if (opt.info) onHover(opt.name + " — " + opt.info);
                        },
                        onMouseLeave: () => onHover(""),
                    }, opt.name);
                }))));
}

/** 5x3 Region biome grid with subtle biome color accent ticks and hover descriptions. */
function RegionGrid({ options, current, onPick, onHover }) {
    const id = "rm-Region";
    const rows = [];
    for (let i = 0; i < options.length; i += 5) {
        rows.push(options.slice(i, i + 5));
    }
    return h("div", { style: { ...styles.section, marginBottom: 0 }, id: id + "-row" },
        h("div", { style: styles.sectionLabel }, "Region & Climate"),
        rows.map((row, ri) =>
            h("div", { key: ri, style: ri === rows.length - 1 ? { ...styles.gridRow, marginBottom: 0 } : styles.gridRow },
                row.map((opt, ci) => {
                    const active = opt.id === current;
                    const tickCol = REGION_ACCENTS[opt.id] || "#9eb0c4";
                    const st = {
                        ...styles.regionCard,
                        ...(ci === row.length - 1 ? styles.gridCardLast : null),
                        ...(active ? styles.regionCardActive : null),
                    };
                    const shortName = REGION_SHORT[opt.id] || opt.name;
                    return h("div", {
                        key: opt.id,
                        id: id + "-opt-" + slug(opt.id),
                        className: active ? "rm-opt-active" : "rm-opt",
                        style: st,
                        onClick: () => onPick(opt.id),
                        onMouseEnter: () => {
                            playSound("hover-item");
                            if (opt.info) onHover(opt.name + " — " + opt.info);
                        },
                        onMouseLeave: () => onHover(""),
                    },
                        h("span", {
                            style: {
                                ...styles.regionTick,
                                ...(active ? styles.regionTickActive : null),
                                backgroundColor: tickCol,
                                opacity: active ? 1 : 0.78,
                            },
                        }),
                        h("span", { style: styles.regionLabel }, shortName));
                }))));
}

/** Interactive CS2-native sky-blue slider (click or drag in 10% steps). */
function SliderRow({ label, value, min, max, onPick }) {
    const trackRef = React.useRef(null);
    const [dragVal, setDragVal] = React.useState(null);
    const draggingRef = React.useRef(false);
    const latestValRef = React.useRef(value);

    const shown = dragVal !== null ? dragVal : value;
    const frac = max > min ? Math.max(0, Math.min(1, (shown - min) / (max - min))) : 0;

    const valFromClientX = (clientX) => {
        const el = trackRef.current;
        if (!el) return value;
        const r = el.getBoundingClientRect();
        if (!r || r.width <= 0) return value;
        const t = Math.max(0, Math.min(1, (clientX - r.left) / r.width));
        const raw = min + t * (max - min);
        return Math.max(min, Math.min(max, Math.round(raw / 10) * 10));
    };

    React.useEffect(() => {
        const onMove = (e) => {
            if (!draggingRef.current) return;
            const next = valFromClientX(e.clientX);
            latestValRef.current = next;
            setDragVal(next);
        };
        const onUp = () => {
            if (!draggingRef.current) return;
            draggingRef.current = false;
            const finalVal = latestValRef.current;
            setDragVal(null);
            if (finalVal !== value) {
                onPick(finalVal);
            }
        };
        window.addEventListener("mousemove", onMove);
        window.addEventListener("mouseup", onUp);
        return () => {
            window.removeEventListener("mousemove", onMove);
            window.removeEventListener("mouseup", onUp);
        };
    }, [value, min, max, onPick]);

    const id = "rm-" + slug(label);

    return h("div", { style: styles.sliderRow, id: id + "-row" },
        h("div", { style: styles.sliderLabel }, label),
        h("div", {
            ref: trackRef,
            id: id + "-track",
            style: styles.sliderTrackHit,
            onMouseDown: (e) => {
                draggingRef.current = true;
                const next = valFromClientX(e.clientX);
                latestValRef.current = next;
                setDragVal(next);
            },
            onMouseEnter: () => playSound("hover-item"),
        },
            h("div", { style: styles.sliderTrack },
                h("div", { style: { ...styles.sliderFill, width: (frac * 100) + "%" } }),
                h("div", { style: { ...styles.sliderThumb, left: (frac * 100) + "%" } }))),
        h("div", { style: styles.sliderVal, id: id + "-value" }, shown + "%"));
}

/** Shareable map code paste & apply row on Tab 2. */
function CodeApplyRow({ code, feedback, feedbackSeq }) {
    const [text, setText] = React.useState(code || "");
    const [editing, setEditing] = React.useState(false);
    const [shownFb, setShownFb] = React.useState("");

    React.useEffect(() => {
        if (!editing) setText(code || "");
    }, [code, editing]);

    React.useEffect(() => {
        if (!feedbackSeq || !feedback) return;
        setShownFb(feedback);
        const t = setTimeout(() => setShownFb(""), 2600);
        return () => clearTimeout(t);
    }, [feedback, feedbackSeq]);

    const apply = () => {
        setEditing(false);
        const trimmed = text.trim();
        if (trimmed && trimmed !== code) {
            set("code", trimmed);
        } else {
            setText(code || "");
        }
    };

    return h(React.Fragment, null,
        h("div", { style: styles.advRow, id: "rm-Mapcode-row" },
            h("div", { style: styles.advLabel }, "Map code"),
            h("div", { style: styles.advControl },
                h("input", {
                    type: "text",
                    id: "rm-code-input",
                    value: text,
                    maxLength: 80,
                    style: styles.codeInput,
                    onFocus: () => setEditing(true),
                    onChange: (e) => setText(e.target.value),
                    onBlur: () => setEditing(false),
                    onKeyDown: (e) => {
                        if (e.keyCode === 13) apply();
                    },
                }),
                h("div", {
                    id: "rm-code-apply",
                    className: "rm-btn",
                    style: styles.applyBtn,
                    onClick: apply,
                    onMouseEnter: () => playSound("hover-item"),
                }, "Apply"))),
        shownFb
            ? h("div", { style: shownFb.indexOf("Invalid") >= 0 ? styles.feedbackErr : styles.feedbackOk }, shownFb)
            : null);
}

/** Compact "< value >" cycler for Base Map on Tab 2. */
function BaseMapRow({ label, options, current, onPick }) {
    const id = "rm-" + slug(label);
    const n = options ? options.length : 0;
    const idx = n ? Math.max(0, options.findIndex((o) => o.id === current)) : 0;
    const name = n ? options[idx].name : current;
    const step = (d) => {
        if (!n) return;
        onPick(options[((idx + d) % n + n) % n].id);
    };
    return h("div", { style: styles.advRow, id: id + "-row" },
        h("div", { style: styles.advLabel }, label),
        h("div", { style: styles.advControl },
            h("div", { id: id + "-prev", className: "rm-btn", style: styles.cyclerArrow, onClick: () => step(-1), onMouseEnter: () => playSound("hover-item") }, "‹"),
            h("div", { id: id + "-value", className: "rm-opt", style: styles.cyclerVal, onClick: () => step(1) }, name),
            h("div", { id: id + "-next", className: "rm-btn", style: styles.cyclerArrow, onClick: () => step(1), onMouseEnter: () => playSound("hover-item") }, "›")));
}

function GeneratorPanel() {
    const [tab, setTab] = React.useState(0);
    const [hoverTip, setHoverTip] = React.useState("");
    const json = API.useValue(panel$);
    const previewJson = API.useValue(preview$);

    probeSetTab = setTab;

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

    const baseLabel = s.region === "BaseMap" ? "Climate (base map)" : "Base map";
    const nextMapOpts = [{ id: "new", name: "New seed" }, { id: "same", name: "Same seed" }];

    if (probeActive) {
        probeMeta = {
            previewStatus: preview && preview.status ? preview.status : "pending",
            hasPreviewImage: !!(preview && preview.image && preview.image.indexOf("data:image/png;base64,") === 0),
            previewKeyMatches: !!(preview && preview.key === s.previewKey),
            mapCode: s.mapCode || "",
            preset: s.preset || "",
            tab,
        };
        const rows = {
            Seed: { value: String(s.seed), step: null, options: 0, id: "rm-Seed" },
        };
        if (tab === 0) {
            rows["Coastline"] = buildProbeEntry("Coastline", s.seas, s.sea, (v) => set("sea", v));
            rows["Terrain"] = buildProbeEntry("Terrain", s.lands, s.land, (v) => set("land", v));
            rows["River"] = buildProbeEntry("River", s.rivers, s.river, (v) => set("river", v));
            rows["Streams"] = buildProbeEntry("Streams", s.streamOptions, s.streams, (v) => set("streams", v));
            rows["Lakes"] = buildProbeEntry("Lakes", s.lakeOptions, s.lakes, (v) => set("lakes", v));
            rows["Region"] = buildProbeEntry("Region", s.regions, s.region, (v) => set("region", v));
        } else {
            rows["Hills and mountains"] = buildProbeSlider("Hills and mountains", s.hills, 50, 200, (v) => set("hills", v));
            rows["Water"] = buildProbeSlider("Water", s.water, 50, 200, (v) => set("water", v));
            rows["Natural resources"] = buildProbeSlider("Natural resources", s.resources, 50, 200, (v) => set("resources", v));
            rows["Forest"] = buildProbeSlider("Forest", s.forest, 0, 150, (v) => set("forest", v));
            rows["Map code"] = { value: s.mapCode || "", step: null, options: 0, id: "rm-Mapcode" };
            const bmId = "rm-" + slug(baseLabel);
            rows[baseLabel] = buildProbeEntry(baseLabel, s.baseMaps, s.baseMap, (v) => set("baseMap", v), bmId + "-prev", bmId + "-next");
            rows["Next map"] = buildProbeEntry("Next map", nextMapOpts, s.fixedSeed ? "same" : "new", (v) => set("seedMode", v));
        }
        probeRows = rows;
    }

    return h("div", { style: styles.panel, id: "rm-panel" },
        h(HeroOverview, { s, preview, onHover: setHoverTip }),

        // Native CS2 2-tab switcher
        h("div", { style: styles.tabBar, id: "rm-tabs" },
            h("div", {
                id: "rm-tab-0",
                className: tab === 0 ? "rm-tab-active" : "rm-tab",
                style: tab === 0 ? { ...styles.tabBtn, ...styles.tabBtnActive } : styles.tabBtn,
                onClick: () => { playSound("select-item"); if (hoverTip) setHoverTip(""); setTab(0); },
                onMouseEnter: () => playSound("hover-item"),
            }, "Terrain & Region"),
            h("div", { style: styles.tabDivider }),
            h("div", {
                id: "rm-tab-1",
                className: tab === 1 ? "rm-tab-active" : "rm-tab",
                style: tab === 1 ? { ...styles.tabBtn, ...styles.tabBtnActive } : styles.tabBtn,
                onClick: () => { playSound("select-item"); if (hoverTip) setHoverTip(""); setTab(1); },
                onMouseEnter: () => playSound("hover-item"),
            }, "Sliders & Advanced")),

        tab === 0
            ? h("div", { id: "rm-tab-terrain" },
                h(PillStrip, { label: "Coastline", options: s.seas, current: s.sea, onPick: (v) => set("sea", v), onHover: setHoverTip }),
                h(PillStrip, { label: "Terrain", options: s.lands, current: s.land, onPick: (v) => set("land", v), onHover: setHoverTip }),
                h(RiverGrid, { options: s.rivers, current: s.river, onPick: (v) => set("river", v), onHover: setHoverTip }),
                h("div", { style: styles.twoCol },
                    h("div", { style: styles.colHalfLeft },
                        h(PillStrip, { label: "Streams", options: s.streamOptions, current: s.streams, onPick: (v) => set("streams", v), compact: true, onHover: setHoverTip })),
                    h("div", { style: styles.colHalfRight },
                        h(PillStrip, { label: "Lakes", options: s.lakeOptions, current: s.lakes, onPick: (v) => set("lakes", v), compact: true, onHover: setHoverTip }))),
                h(RegionGrid, { options: s.regions, current: s.region, onPick: (v) => set("region", v), onHover: setHoverTip }))
            : h("div", { id: "rm-tab-advanced" },
                h(SliderRow, { label: "Hills and mountains", value: s.hills, min: 50, max: 200, onPick: (v) => set("hills", v) }),
                h(SliderRow, { label: "Water", value: s.water, min: 50, max: 200, onPick: (v) => set("water", v) }),
                h(SliderRow, { label: "Natural resources", value: s.resources, min: 50, max: 200, onPick: (v) => set("resources", v) }),
                h(SliderRow, { label: "Forest", value: s.forest, min: 0, max: 150, onPick: (v) => set("forest", v) }),
                h("div", { style: styles.divider }),
                h(CodeApplyRow, { code: s.mapCode, feedback: s.codeFeedback, feedbackSeq: s.codeFeedbackSeq }),
                h(BaseMapRow, { label: baseLabel, options: s.baseMaps, current: s.baseMap, onPick: (v) => set("baseMap", v) }),
                h("div", { style: styles.advRow },
                    h("div", { style: styles.advLabel }, "Next map"),
                    h("div", { style: styles.advControl },
                        h("div", { style: { flex: 1 } },
                            h(PillStrip, {
                                label: "",
                                probeLabel: "Next map",
                                options: nextMapOpts,
                                current: s.fixedSeed ? "same" : "new",
                                onPick: (v) => set("seedMode", v),
                                compact: true,
                            })))),
                s.lastSeed > 0 && s.seed !== s.lastSeed
                    ? h("div", { style: { ...styles.advRow, marginBottom: 0 } },
                        h("div", { style: { ...styles.advLabel, color: "rgba(255, 255, 255, 0.62)" } }, "Last played"),
                        h("div", { style: styles.advControl },
                            h("div", {
                                id: "rm-repeat-last",
                                className: "rm-btn",
                                style: styles.repeatBtn,
                                onClick: () => set("seed", "last"),
                                onMouseEnter: () => playSound("hover-item"),
                            }, "Repeat last map (#" + s.lastSeed + ")")))
                    : null),

        h("div", { style: styles.tooltipSlot },
            hoverTip ? h("div", { style: styles.tooltipBar, id: "rm-hover-tip" }, hoverTip) : null));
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

    OursContext = React.createContext(false);
    const Boundary = makeBoundary();

    registry.extend(MAP_ITEM, "MapItem", (Original) => (props) => {
        // Unconditional hook call (Rules of Hooks): MapItem fibers may be reused across filter switches.
        const thumb = API.useValue(thumb$);
        if (!props.map || props.map.id !== GENERATOR_ID) {
            return h(Original, props);
        }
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
        st.textContent = [
            '.rm-detail-section [class*="scrollable-content"] { justify-content: flex-start !important; }',
            '.rm-opt:hover { background-color: rgba(255, 255, 255, 0.12) !important; color: #ffffff !important; }',
            '.rm-btn:hover { background-color: rgba(255, 255, 255, 0.19) !important; color: #ffffff !important; }',
            '.rm-btn-primary:hover { background-color: rgba(75, 195, 241, 0.30) !important; }',
            '.rm-tab:hover { background-color: rgba(255, 255, 255, 0.08) !important; color: rgba(255, 255, 255, 0.90) !important; }',
        ].join("\n");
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
            case "tab": {
                const idx = Number(parts[1] || "0");
                const el = document.getElementById("rm-tab-" + idx);
                report.tab = idx;
                report.method = domClick(el);
                if (!report.method && typeof probeSetTab === "function") {
                    probeSetTab(idx);
                    report.method = "handler";
                }
                break;
            }
            case "dump": {
                const panel = document.getElementById("rm-panel");
                const img = document.getElementById("rm-preview-img");
                report.panel = !!panel;
                report.panelRect = rectOf(panel);
                report.screen = { w: window.innerWidth, h: window.innerHeight };
                report.tab = probeMeta.tab;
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
                const targetId = d < 0 ? r.prevElId : r.nextElId;
                const el = targetId ? document.getElementById(targetId) : null;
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

function maybeStartProbe(panelBinding) {
    if (!panelBinding) return;
    let checked = false;
    let sub = null;
    const checkDev = (raw) => {
        if (checked || !raw) return;
        try {
            const parsed = JSON.parse(raw);
            if (parsed) {
                checked = true;
                if (sub && typeof sub.unsubscribe === "function") {
                    try { sub.unsubscribe(); } catch (e) { /* ignore */ }
                    sub = null;
                }
                if (parsed.devBuild) {
                    probeActive = true;
                    startProbe();
                }
            }
        } catch (e) {
            /* ignore */
        }
    };
    checkDev(panelBinding.value);
    if (!checked) {
        try {
            sub = panelBinding.subscribe(checkDev);
        } catch (e) {
            /* ignore */
        }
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
