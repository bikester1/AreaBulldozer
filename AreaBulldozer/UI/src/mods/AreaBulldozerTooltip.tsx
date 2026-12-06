import React, { useEffect, useRef } from "react";
import styles from "./AreaBulldozerTooltip.module.scss";

// One persistent tooltip element; adding and removing one per hover caused frame drops in Gameface.
const SHOW_DELAY_MS = 150;
const MAX_MEASURE_FRAMES = 6;

let host: HTMLDivElement | null = null;
let titleElement: HTMLDivElement | null = null;
let descriptionElement: HTMLDivElement | null = null;
let activeOwner: object | null = null;
let showTimer: ReturnType<typeof setTimeout> | null = null;
let measureFrame: number | null = null;
let listening = false;

function ensureHost(): HTMLDivElement | null {
    // parentNode instead of isConnected: Gameface may not implement the newer property.
    if (host && host.parentNode) {
        return host;
    }

    if (!document.body) {
        return null;
    }

    host = document.createElement("div");
    host.className = styles.tooltip;
    host.setAttribute("role", "tooltip");
    host.style.visibility = "hidden";
    host.style.left = "-10000px";
    host.style.top = "-10000px";

    titleElement = document.createElement("div");
    titleElement.className = styles.title;
    descriptionElement = document.createElement("div");
    descriptionElement.className = styles.description;

    host.appendChild(titleElement);
    document.body.appendChild(host);
    return host;
}

function cancelPending() {
    if (showTimer !== null) {
        clearTimeout(showTimer);
        showTimer = null;
    }

    if (measureFrame !== null) {
        cancelAnimationFrame(measureFrame);
        measureFrame = null;
    }
}

function hideNow() {
    cancelPending();
    activeOwner = null;
    if (host) {
        host.style.visibility = "hidden";
    }

    setGlobalListeners(false);
}

function setGlobalListeners(enabled: boolean) {
    if (enabled === listening) {
        return;
    }

    listening = enabled;
    if (enabled) {
        window.addEventListener("blur", hideNow);
        window.addEventListener("resize", hideNow);
        document.addEventListener("scroll", hideNow, true);
        document.addEventListener("mousedown", hideNow, true);
    } else {
        window.removeEventListener("blur", hideNow);
        window.removeEventListener("resize", hideNow);
        document.removeEventListener("scroll", hideNow, true);
        document.removeEventListener("mousedown", hideNow, true);
    }
}

function setText(title: string, description?: string) {
    if (!host || !titleElement || !descriptionElement) {
        return;
    }

    if (titleElement.textContent !== title) {
        titleElement.textContent = title;
    }

    const text = description ?? "";
    if (descriptionElement.textContent !== text) {
        descriptionElement.textContent = text;
    }

    // Children are display:block, so the description is attached only when needed.
    const attached = descriptionElement.parentNode === host;
    if (text && !attached) {
        host.appendChild(descriptionElement);
    } else if (!text && attached) {
        host.removeChild(descriptionElement);
    }
}

// Measured a frame later, after Gameface's layout pass (no forced layout).
function placeWhenMeasured(owner: object, x: number, y: number, attempt: number) {
    measureFrame = requestAnimationFrame(() => {
        measureFrame = null;
        if (activeOwner !== owner || !host) {
            return;
        }

        const width = host.offsetWidth;
        const height = host.offsetHeight;
        if ((width <= 0 || height <= 0) && attempt < MAX_MEASURE_FRAMES) {
            placeWhenMeasured(owner, x, y, attempt + 1);
            return;
        }

        const viewWidth = window.innerWidth || document.documentElement.clientWidth;
        const viewHeight = window.innerHeight || document.documentElement.clientHeight;
        const left = x + 14 + width <= viewWidth - 8 ? x + 14 : x - width - 14;
        const top = y + 18 + height <= viewHeight - 8 ? y + 18 : y - height - 14;
        host.style.left = `${Math.max(8, Math.min(left, viewWidth - width - 8))}px`;
        host.style.top = `${Math.max(8, Math.min(top, viewHeight - height - 8))}px`;
        host.style.visibility = "visible";
    });
}

function requestShow(owner: object, title: string, description: string | undefined, x: number, y: number) {
    cancelPending();
    if (activeOwner !== null && activeOwner !== owner && host) {
        host.style.visibility = "hidden";
    }

    activeOwner = owner;
    showTimer = setTimeout(() => {
        showTimer = null;
        if (activeOwner !== owner || !ensureHost() || !host) {
            return;
        }

        host.style.visibility = "hidden";
        setText(title, description);
        setGlobalListeners(true);
        placeWhenMeasured(owner, x, y, 0);
    }, SHOW_DELAY_MS);
}

function requestHide(owner: object) {
    if (activeOwner === owner) {
        hideNow();
    }
}

// Clones the control so buttons keep their flex layout and hit area.
export function AreaBulldozerTooltip({ title, description, children }: {
    title: string; description?: string; children: React.ReactElement;
}) {
    const owner = useRef<object>({});
    const content = useRef({ title, description });
    content.current = { title, description };

    useEffect(() => () => requestHide(owner.current), []);

    // A visible tooltip follows text changes of its control (e.g. live counters).
    useEffect(() => {
        if (activeOwner === owner.current && showTimer === null) {
            setText(title, description);
        }
    }, [title, description]);

    const show = (x: number, y: number) =>
        requestShow(owner.current, content.current.title, content.current.description, x, y);
    const hide = () => requestHide(owner.current);

    return React.cloneElement(children, {
        title: undefined,
        "aria-label": children.props["aria-label"] ?? title,
        onMouseEnter: (event: React.MouseEvent<HTMLElement>) => {
            children.props.onMouseEnter?.(event);
            show(event.clientX, event.clientY);
        },
        onMouseLeave: (event: React.MouseEvent<HTMLElement>) => {
            children.props.onMouseLeave?.(event);
            hide();
        },
        onMouseDown: (event: React.MouseEvent<HTMLElement>) => {
            children.props.onMouseDown?.(event);
            hide();
        },
        onFocus: (event: React.FocusEvent<HTMLElement>) => {
            children.props.onFocus?.(event);
            const rect = event.currentTarget.getBoundingClientRect();
            show(rect.right, rect.top);
        },
        onBlur: (event: React.FocusEvent<HTMLElement>) => {
            children.props.onBlur?.(event);
            hide();
        },
    });
}
