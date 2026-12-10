const fs = require("fs");
const path = require("path");

// Fails the build when a language misses UI keys or uses different placeholders than English.
function readLocale(file) {
    const source = fs.readFileSync(file, "utf8").replace(/^﻿/, "");
    const constants = new Map();
    for (const match of source.matchAll(/const\s+string\s+(\w+)\s*=\s*"((?:[^"\\]|\\.)*)"\s*;/g)) {
        constants.set(match[1], match[2]);
    }
    const entries = new Map();
    const pattern = /\{\s*("(?:[^"\\]|\\.)*"|m_Setting\.[^,]+?\)|\w+)\s*,\s*("(?:[^"\\]|\\.)*"|\w+)\s*\}/g;
    for (const match of source.matchAll(pattern)) {
        const key = match[1].replace(/\s+/g, "");
        const raw = match[2];
        const value = raw.startsWith("\"") ? raw.slice(1, -1) : constants.get(raw);
        if (value === undefined) throw new Error(`${path.basename(file)}: unknown constant ${raw}`);
        if (entries.has(key)) throw new Error(`${path.basename(file)}: duplicate key ${key}`);
        entries.set(key, value);
    }
    return entries;
}

function placeholders(value) {
    return [...value.matchAll(/\{(\w+)\}/g)].map(match => match[1]).sort().join(",");
}

function collectUiKeys(directory, keys) {
    for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
        const file = path.join(directory, entry.name);
        if (entry.isDirectory()) {
            collectUiKeys(file, keys);
            continue;
        }
        if (!/\.tsx?$/.test(entry.name)) continue;
        const source = fs.readFileSync(file, "utf8");
        const patterns = [
            /\btext\(\s*"([A-Za-z0-9_]+)"/g,
            /translate\(\s*`(?:\$\{UI_PREFIX\}|AreaBulldozer\.UI\.)([A-Za-z0-9_]+)`/g,
            /\[\s*"([A-Za-z0-9_]+)"\s*,\s*"[^"]*"\s*\]/g,
        ];
        for (const pattern of patterns) {
            for (const match of source.matchAll(pattern)) keys.add(`"AreaBulldozer.UI.${match[1]}"`);
        }
    }
}

function checkLocales() {
    const root = path.resolve(__dirname, "../..");
    const directory = path.join(root, "Localization");
    const english = readLocale(path.join(directory, "LocaleEN.cs"));
    const errors = [];
    for (const name of fs.readdirSync(directory).filter(file => /^Locale\w+\.cs$/.test(file)).sort()) {
        if (name === "LocaleEN.cs") continue;
        const locale = readLocale(path.join(directory, name));
        for (const [key, value] of english) {
            if (!locale.has(key)) errors.push(`${name}: missing ${key}`);
            else if (placeholders(locale.get(key)) !== placeholders(value)) errors.push(`${name}: placeholders differ in ${key}`);
        }
        for (const key of locale.keys()) {
            if (!english.has(key)) errors.push(`${name}: ${key} is not in LocaleEN.cs`);
        }
    }
    const uiKeys = new Set();
    collectUiKeys(path.resolve(__dirname, "../src"), uiKeys);
    for (const key of uiKeys) {
        if (!english.has(key)) errors.push(`UI uses ${key}, which is missing in LocaleEN.cs`);
    }
    if (errors.length > 0) throw new Error(`Localization check failed:\n  ${errors.join("\n  ")}`);
    return english.size;
}

module.exports = checkLocales;
if (require.main === module) {
    console.log(`[AreaBulldozer] Localization check passed: ${checkLocales()} keys in every language.`);
}
