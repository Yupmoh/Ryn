#!/usr/bin/env node
// Scans the Ryn source for [RynCommand("prefix.name")] attributes and generates the
// per-plugin capability reference pages under website/commands/.
//
// The generated pages are build artifacts: always produced by website/tools/build.sh,
// never committed, so they can never drift from the attributes they document.
//
// Requires Node.js >= 18 and nothing outside the Node standard library.
// Run from anywhere: node website/tools/scan-commands.mjs
//
// The scanner reads C# source text, so it first blanks out comments and every kind of
// string and char literal (regular, verbatim, interpolated, raw). An attribute that only
// appears inside a literal, such as the app commands `ryn new` writes into new projects,
// is therefore never mistaken for a framework command. Any [RynCommand] it cannot read
// exactly fails the build instead of being silently skipped.

import { readdirSync, readFileSync, mkdirSync, writeFileSync, rmSync } from "node:fs";
import { join, relative, sep } from "node:path";
import { fileURLToPath } from "node:url";

const websiteDir = fileURLToPath(new URL("..", import.meta.url));
const repoRoot = fileURLToPath(new URL("../..", import.meta.url));
const srcDir = join(repoRoot, "src");
const outDir = join(websiteDir, "commands");

// Build output and package folders never hold hand-written commands.
const skippedDirectories = new Set(["bin", "obj", "node_modules"]);

const ordinal = (a, b) => (a < b ? -1 : a > b ? 1 : 0);

function* csFiles(dir) {
  const entries = readdirSync(dir, { withFileTypes: true }).sort((a, b) => ordinal(a.name, b.name));
  for (const entry of entries) {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) {
      if (!skippedDirectories.has(entry.name)) yield* csFiles(path);
    } else if (entry.name.endsWith(".cs")) {
      yield path;
    }
  }
}

// Returns `text` with comments and string/char literal contents replaced by spaces.
// Offsets and line breaks are preserved, so positions found in the result index the
// original text directly.
function codeOnly(text) {
  const out = text.split("");
  const n = text.length;
  const blank = (from, to) => {
    for (let j = from; j < to && j < n; j++) {
      if (out[j] !== "\n" && out[j] !== "\r") out[j] = " ";
    }
  };

  // Describes the string literal starting at i, or null when none starts there.
  function stringAt(i) {
    let j = i;
    let dollars = 0;
    while (text[j] === "$") {
      dollars++;
      j++;
    }
    let verbatim = false;
    if (text[j] === "@") {
      verbatim = true;
      j++;
      if (dollars === 0) {
        while (text[j] === "$") {
          dollars++;
          j++;
        }
      }
    }
    if (text[j] !== '"') return null;
    let quotes = 0;
    while (text[j + quotes] === '"') quotes++;
    if (!verbatim && quotes >= 3) return { raw: true, quotes, contentStart: j + quotes };
    return { raw: false, verbatim, interpolated: dollars > 0, contentStart: j + 1 };
  }

  // Index just past the string literal described by `literal`.
  function stringEnd(literal) {
    if (literal.raw) {
      const close = text.indexOf('"'.repeat(literal.quotes), literal.contentStart);
      if (close < 0) return n;
      let end = close + literal.quotes;
      while (text[end] === '"') end++;
      return end;
    }
    let k = literal.contentStart;
    while (k < n) {
      const c = text[k];
      if (c === '"') {
        if (literal.verbatim && text[k + 1] === '"') {
          k += 2;
          continue;
        }
        return k + 1;
      }
      if (!literal.verbatim && c === "\\") {
        k += 2;
        continue;
      }
      if (!literal.verbatim && c === "\n") return k; // unterminated; the compiler reports it
      if (literal.interpolated && c === "{") {
        if (text[k + 1] === "{") {
          k += 2;
          continue;
        }
        k = scan(k + 1, true) + 1;
        continue;
      }
      k++;
    }
    return n;
  }

  function charEnd(i) {
    let k = i + 1;
    if (text[k] === "\\") k++;
    k++;
    while (k < n && text[k] !== "'" && text[k] !== "\n") k++;
    return k + 1;
  }

  // Walks code from i, blanking comments and literals. With untilBrace, stops at the
  // `}` that closes an interpolation hole and returns its index.
  function scan(i, untilBrace) {
    let depth = 0;
    while (i < n) {
      const c = text[i];
      const next = text[i + 1];
      if (c === "/" && next === "/") {
        let end = text.indexOf("\n", i);
        if (end < 0) end = n;
        blank(i, end);
        i = end;
        continue;
      }
      if (c === "/" && next === "*") {
        const close = text.indexOf("*/", i + 2);
        const end = close < 0 ? n : close + 2;
        blank(i, end);
        i = end;
        continue;
      }
      if (c === "'") {
        const end = charEnd(i);
        blank(i, end);
        i = end;
        continue;
      }
      if (c === '"' || c === "$" || c === "@") {
        const literal = stringAt(i);
        if (literal) {
          const end = stringEnd(literal);
          blank(i, end);
          i = end;
          continue;
        }
      }
      if (untilBrace) {
        if (c === "{") depth++;
        else if (c === "}") {
          if (depth === 0) return i;
          depth--;
        }
      }
      i++;
    }
    return n;
  }

  scan(0, false);
  return out.join("");
}

// Index of the bracket that closes the one at `open`, tracking (), [], {} nesting.
function matchingClose(code, open) {
  const pairs = { "(": ")", "[": "]", "{": "}" };
  const stack = [];
  for (let i = open; i < code.length; i++) {
    const c = code[i];
    if (pairs[c]) stack.push(pairs[c]);
    else if (c === ")" || c === "]" || c === "}") {
      if (stack.pop() !== c) return -1;
      if (stack.length === 0) return i;
    }
  }
  return -1;
}

// Splits on commas that are not nested inside (), [], {} or <>.
function splitTopLevel(text) {
  const parts = [];
  let depth = 0;
  let start = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if ("([{<".includes(c)) depth++;
    else if (")]}>".includes(c)) depth = Math.max(0, depth - 1);
    else if (c === "," && depth === 0) {
      parts.push(text.slice(start, i));
      start = i + 1;
    }
  }
  parts.push(text.slice(start));
  return parts.map((p) => p.trim()).filter(Boolean);
}

function skipWhitespace(code, i) {
  while (i < code.length && /\s/.test(code[i])) i++;
  return i;
}

// Drops leading attribute sections ([...]) from a parameter or member.
function stripLeadingAttributes(code) {
  let rest = code.trimStart();
  while (rest.startsWith("[")) {
    const close = matchingClose(rest, 0);
    if (close < 0) return null;
    rest = rest.slice(close + 1).trimStart();
  }
  return rest;
}

const modifiers = new Set([
  "public", "private", "protected", "internal", "static", "async", "virtual", "override",
  "sealed", "abstract", "extern", "unsafe", "new", "partial", "readonly", "required",
]);
const parameterModifiers = new Set(["this", "params", "ref", "in", "out", "scoped", "readonly"]);
// Parameters the generated router supplies itself; they are never part of the JS payload.
const injectedParameterTypes = new Set(["CancellationToken", "IRynWindow", "IRynWebView", "IServiceProvider"]);

function simpleTypeName(type) {
  return type.replace(/\?$/, "").replace(/^global::/, "").split(".").pop();
}

// The JS-visible result type: Task<T>/ValueTask<T> resolve with T; void, Task and
// ValueTask resolve with null.
function jsReturnType(returnType) {
  const task = returnType.match(/^(?:global::)?(?:System\.Threading\.Tasks\.)?(?:Value)?Task(?:<(.+)>)?$/);
  if (task) return task[1] ?? null;
  return returnType === "void" ? null : returnType;
}

// Parses the method declaration that starts at `start` (after the attribute sections).
function parseMethod(code, start) {
  const open = code.indexOf("(", start);
  if (open < 0) return null;
  const header = code.slice(start, open).replace(/\s+/g, " ").trim();
  if (/[;{}=]/.test(header)) return null;
  const close = matchingClose(code, open);
  if (close < 0) return null;

  const nameMatch = header.match(/(@?[A-Za-z_]\w*)\s*(?:<[^<>]*>)?$/);
  if (!nameMatch) return null;
  const tokens = header.slice(0, nameMatch.index).trim().split(" ").filter(Boolean);
  while (tokens.length > 0 && modifiers.has(tokens[0])) tokens.shift();
  const returnType = tokens.join(" ");
  if (!returnType) return null;

  const args = [];
  for (const raw of splitTopLevel(code.slice(open + 1, close))) {
    const parameter = stripLeadingAttributes(raw);
    if (parameter === null) return null;
    const [withoutDefault, ...defaultValue] = parameter.split("=");
    const words = withoutDefault.trim().split(/\s+/).filter((w) => !parameterModifiers.has(w));
    const name = words.pop();
    const type = words.join(" ");
    if (!name || !type || !/^@?[A-Za-z_]\w*$/.test(name)) return null;
    if (injectedParameterTypes.has(simpleTypeName(type))) continue;
    // Mirrors the generated router: the JSON key is the camelCased parameter name, and a missing
    // argument is accepted when the parameter has a default or a nullable type.
    const bare = name.replace(/^@/, "");
    args.push({
      name: bare[0].toLowerCase() + bare.slice(1),
      optional: defaultValue.length > 0 || type.endsWith("?"),
    });
  }

  return { name: nameMatch[1], returnType: jsReturnType(returnType), args };
}

// Collects the /// <summary> above a member, skipping other attribute lines in between.
function summaryAbove(lines, codeLines, lineIndex) {
  let i = lineIndex - 1;
  while (i >= 0 && /^\s*\[.*\]\s*$/.test(codeLines[i])) i--;
  const parts = [];
  for (; i >= 0; i--) {
    const match = lines[i].match(/^\s*\/\/\/(.*)$/);
    if (!match) break;
    parts.unshift(match[1].trim());
  }
  const summary = parts.join(" ").match(/<summary>([\s\S]*?)<\/summary>/);
  if (!summary) return null;
  const text = summary[1]
    .replace(/<c>([\s\S]*?)<\/c>/g, "`$1`")
    .replace(/<see\s+cref="(?:\w:)?([^"]+)"\s*\/>/g, (_, ref) => `\`${ref.replace(/\(.*$/, "").split(".").pop()}\``)
    .replace(/<see\s+href="([^"]+)"\s*\/>/g, "$1")
    .replace(/<see\s+langword="([^"]+)"\s*\/>/g, "`$1`")
    .replace(/<(?:paramref|typeparamref)\s+name="([^"]+)"\s*\/>/g, "`$1`")
    .replace(/<[^>]+>/g, " ")
    .replace(/\s+/g, " ")
    .trim();
  return text || null;
}

const commands = [];
const problems = [];
const attributeRe = /(?<![\w.])(?:global::)?(?:[A-Za-z_]\w*\.)*RynCommand(?:Attribute)?\b/g;

for (const file of csFiles(srcDir)) {
  const text = readFileSync(file, "utf8");
  const code = codeOnly(text);
  const lines = text.split(/\r?\n/);
  const codeLines = code.split(/\r?\n/);
  const where = (offset) => `${relative(repoRoot, file).split(sep).join("/")}:${text.slice(0, offset).split("\n").length}`;

  for (const match of code.matchAll(attributeRe)) {
    // Only attribute usages count: the name must follow `[`, `,` or a `method:` target inside an
    // attribute section (`class RynCommandAttribute`, `typeof(RynCommandAttribute)` and the like are skipped).
    let before = match.index - 1;
    while (before >= 0 && /\s/.test(code[before])) before--;
    const isTarget = code[before] === ":" && /\[\s*\w+\s*$/.test(code.slice(0, before));
    if (code[before] !== "[" && code[before] !== "," && !isTarget) continue;

    const afterName = skipWhitespace(code, match.index + match[0].length);
    if (code[afterName] !== "(") {
      problems.push(`${where(match.index)}: [RynCommand] needs an explicit "prefix.name" argument to be documented`);
      continue;
    }
    const argsClose = matchingClose(code, afterName);
    const argument = argsClose < 0 ? "" : text.slice(afterName + 1, argsClose).trim();
    const literal = argument.match(/^"([^"\\]+)"$/);
    if (!literal) {
      problems.push(`${where(match.index)}: unsupported [RynCommand(${argument})]; use a plain "prefix.name" string literal`);
      continue;
    }
    const command = literal[1];

    // Find the start of the attribute section holding the match, then step over it and
    // any further sections to reach the method declaration.
    let sectionOpen = before;
    while (sectionOpen >= 0 && code[sectionOpen] !== "[") sectionOpen--;
    let cursor = sectionOpen;
    while (code[cursor] === "[") {
      const sectionClose = matchingClose(code, cursor);
      if (sectionClose < 0) break;
      cursor = skipWhitespace(code, sectionClose + 1);
    }
    const method = parseMethod(code, cursor);
    if (!method) {
      problems.push(`${where(match.index)}: could not parse the method after [RynCommand("${command}")]`);
      continue;
    }
    if (!command.includes(".")) {
      problems.push(`${where(match.index)}: command "${command}" has no "prefix." and cannot be granted in ryn.json`);
      continue;
    }

    const lineIndex = text.slice(0, sectionOpen).split("\n").length - 1;
    commands.push({
      command,
      prefix: command.slice(0, command.indexOf(".")),
      returnType: method.returnType,
      args: method.args,
      summary: summaryAbove(lines, codeLines, lineIndex),
      file: relative(repoRoot, file).split(sep).join("/"),
      line: lineIndex + 1,
    });
  }
}

const seen = new Map();
for (const c of commands) {
  if (seen.has(c.command)) problems.push(`${c.file}:${c.line}: duplicate command "${c.command}" (also ${seen.get(c.command)})`);
  else seen.set(c.command, `${c.file}:${c.line}`);
}

if (problems.length > 0) {
  for (const problem of problems) console.error(`scan-commands: ${problem}`);
  console.error(`scan-commands: ${problems.length} [RynCommand] problem(s); fix them so the capability reference stays complete.`);
  process.exit(1);
}

if (commands.length === 0) {
  console.error("scan-commands: no [RynCommand] attributes found under src/; is the source layout intact?");
  process.exit(1);
}

// Well-known prefixes get a stable ordering; unknown prefixes follow in ordinal order.
const knownPrefixOrder = [
  "window",
  "fs",
  "store",
  "http",
  "dialog",
  "clipboard",
  "shell",
  "terminal",
  "notification",
  "audio",
  "tray",
  "menubar",
  "badge",
  "globalShortcut",
  "autostart",
  "webviewPane",
  "updater",
];

// Commands within a plugin keep their declared order; that reads better than
// alphabetical because related commands stay together.
const byPrefix = new Map();
for (const command of commands) {
  // The "__ryn" prefix is the framework's internal channel (__ryn.console); it bypasses
  // capabilities by design, so it never appears in the grant-oriented capability reference.
  if (command.prefix.startsWith("__")) continue;
  if (!byPrefix.has(command.prefix)) byPrefix.set(command.prefix, []);
  byPrefix.get(command.prefix).push(command);
}
for (const list of byPrefix.values()) {
  list.sort((a, b) => ordinal(a.file, b.file) || a.line - b.line);
}

const prefixes = [
  ...knownPrefixOrder.filter((p) => byPrefix.has(p)),
  ...[...byPrefix.keys()].filter((p) => !knownPrefixOrder.includes(p)).sort(ordinal),
];

const escapeCell = (text) => text.replaceAll("|", "\\|");

function pageFor(prefix, list) {
  const rows = list
    .map((c) => {
      const args = c.args.length > 0 ? c.args.map((a) => `\`${a.name}${a.optional ? "?" : ""}\``).join(", ") : "&mdash;";
      const returns = c.returnType ? `\`${escapeCell(c.returnType)}\`` : "`null`";
      const description = c.summary ? escapeCell(c.summary) : "";
      return `| [\`${c.command}\`](https://github.com/Yupmoh/Ryn/blob/main/${c.file}#L${c.line}) | ${args} | ${returns} | ${description} |`;
    })
    .join("\n");
  return `# <code>${prefix}</code> commands

> [!NOTE]
> Generated at build time from the \`[RynCommand]\` attributes in the Ryn source
> (see <https://github.com/Yupmoh/Ryn/blob/main/website/tools/scan-commands.mjs>).
> Do not edit by hand. Invoke these from JavaScript with
> \`window.__ryn.invoke("...", args)\`, where \`args\` is an object keyed by the argument
> names below (\`?\` marks an argument you may omit); the promise resolves with the JSON form
> of the listed C# type (\`null\` for commands that return nothing). Grant them by adding the
> \`${prefix}\` capability to your
> app's \`ryn.json\` (see the
> [capabilities guide](../../docs/capabilities.md)).

| Command | Arguments | Resolves with | Description |
|---------|-----------|---------------|-------------|
${rows}
`;
}

rmSync(outDir, { recursive: true, force: true });
mkdirSync(outDir, { recursive: true });

const indexRows = prefixes
  .map((prefix) => `| [\`${prefix}\`](./${prefix}.md) | ${byPrefix.get(prefix).length} |`)
  .join("\n");
writeFileSync(
  join(outDir, "index.md"),
  `# Plugin commands

Every JS-callable \`[RynCommand]\` in the Ryn framework, grouped by the capability
prefix that grants it in \`ryn.json\`. These pages are generated at build time from
the attributes in the Ryn source (see
<https://github.com/Yupmoh/Ryn/blob/main/website/tools/scan-commands.mjs>). Do
not edit them by hand. How to grant each prefix is covered in the
[capabilities guide](../../docs/capabilities.md).

| Prefix | Commands |
|--------|----------|
${indexRows}
`
);

const toc = prefixes.map((prefix) => `- name: ${prefix}\n  href: ${prefix}.md\n`).join("");
writeFileSync(join(outDir, "toc.yml"), `- name: Overview\n  href: index.md\n${toc}`);

let count = 0;
for (const prefix of prefixes) {
  writeFileSync(join(outDir, `${prefix}.md`), pageFor(prefix, byPrefix.get(prefix)));
  count += byPrefix.get(prefix).length;
}

console.log(`scan-commands: generated ${prefixes.length} plugin pages (${count} commands) in ${relative(repoRoot, outDir)}`);
