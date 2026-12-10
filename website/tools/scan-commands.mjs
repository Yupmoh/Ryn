#!/usr/bin/env node
// Scans the Ryn source for [RynCommand("prefix.name")] attributes and generates the
// per-plugin capability reference pages under website/commands/.
//
// The generated pages are build artifacts: always produced by website/tools/build.sh,
// never committed, so they can never drift from the attributes they document.
//
// Run from anywhere: node website/tools/scan-commands.mjs

import { readdirSync, readFileSync, mkdirSync, writeFileSync, rmSync } from "node:fs";
import { join, relative, dirname, normalize, sep } from "node:path";
import { fileURLToPath } from "node:url";

const websiteDir = fileURLToPath(new URL("..", import.meta.url));
const repoRoot = fileURLToPath(new URL("../..", import.meta.url));
const srcDir = join(repoRoot, "src");
const outDir = join(websiteDir, "commands");

// The Ryn.Cli sources embed scaffold template code containing [RynCommand("app.*")]
// literals that are emitted into NEW user apps, not framework commands; skip that tree.
// Everything else under src/ is scanned so a command defined outside a *Commands.cs
// file is still picked up.
function* csFiles(dir) {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) {
      if (normalize(path).endsWith(join("src", "Ryn.Cli"))) continue;
      yield* csFiles(path);
    } else if (entry.name.endsWith(".cs")) {
      yield path;
    }
  }
}

// Well-known prefixes get a stable ordering; unknown prefixes (third-party style or
// app commands) follow alphabetically.
const knownPrefixOrder = [
  "window",
  "fs",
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
  "webviewPane",
  "updater",
];

const attributeRe = /^\s*\[RynCommand\(\s*"([^"]+)"\s*\)\]\s*$/;
const docCommentRe = /^\s*\/\/\/(.*)$/;

// Collects the contiguous /// doc comment block immediately above a line, collapsing
// it to the <summary> text when one is present.
function summaryAbove(lines, index) {
  const parts = [];
  for (let i = index - 1; i >= 0; i--) {
    const match = lines[i].match(docCommentRe);
    if (!match) break;
    parts.unshift(match[1].trim());
  }
  if (parts.length === 0) return null;
  const text = parts.join(" ");
  const summary = text.match(/<summary>([\s\S]*?)<\/summary>/);
  if (!summary) return null;
  return summary[1]
    .replace(/<[^>]+>/g, " ")
    .replace(/\s+/g, " ")
    .trim() || null;
}

function signatureBelow(lines, index) {
  let buffer = "";
  for (let i = index + 1; i < Math.min(index + 48, lines.length); i++) {
    buffer += (buffer ? " " : "") + lines[i].trim();
    const open = buffer.indexOf("(");
    if (open === -1) continue;
    if (!buffer.includes(")")) continue;
    const before = buffer.slice(0, open).trim();
    const params = buffer.slice(open + 1, buffer.indexOf(")")).trim();
    const nameMatch = before.match(/(\w+)$/);
    if (!nameMatch) return null;
    const returnType = before
      .slice(0, before.length - nameMatch[1].length)
      .trim()
      .replace(/^(?:public|private|protected|internal|static|sealed|override|virtual|async)\s+/, "")
      .trim();
    return {
      name: nameMatch[1],
      returnType,
      params: params
        ? params.split(",").map((p) => p.trim()).filter(Boolean)
        : [],
    };
  }
  return null;
}

// Extracts the JS-visible argument names. The default value is dropped, and
// CancellationToken is never part of the JS payload (the dispatcher wires it).
function argNames(params) {
  const names = [];
  for (const param of params) {
    const stripped = param.replace(/=\s*[^,=]+$/, "").trim();
    const nameMatch = stripped.match(/(\w+)$/);
    if (!nameMatch) continue;
    if (/CancellationToken$/i.test(stripped.replace(nameMatch[1], ""))) continue;
    if (nameMatch[1] === "cancellationToken") continue;
    names.push(nameMatch[1]);
  }
  return names;
}

const commands = [];
let unparsed = 0;

for (const file of csFiles(srcDir)) {
  const text = readFileSync(file, "utf8");
  const lines = text.split(/\r?\n/);
  for (let i = 0; i < lines.length; i++) {
    const match = lines[i].match(attributeRe);
    if (!match) continue;
    const command = match[1];
    const signature = signatureBelow(lines, i);
    if (!signature) {
      console.error(`scan-commands: could not parse method after [RynCommand("${command}")] at ${relative(repoRoot, file)}:${i + 1}`);
      unparsed++;
      continue;
    }
    const prefix = command.includes(".") ? command.slice(0, command.indexOf(".")) : command;
    commands.push({
      command,
      prefix,
      method: signature.name,
      returnType: signature.returnType,
      args: argNames(signature.params),
      summary: summaryAbove(lines, i),
      file: relative(repoRoot, file).split(sep).join("/"),
      line: i + 1,
    });
  }
}

if (unparsed > 0) {
  console.error(`scan-commands: ${unparsed} [RynCommand] attribute(s) could not be parsed; fix the generator before shipping.`);
  process.exit(1);
}

if (commands.length === 0) {
  console.error("scan-commands: no [RynCommand] attributes found under src/; is the source layout intact?");
  process.exit(1);
}

// Commands within a plugin must keep their declared order; that reads better than
// alphabetical because related commands stay together.
const byPrefix = new Map();
for (const command of commands) {
  // The "__ryn" prefix is the framework's internal channel (__ryn.console et al.); it bypasses
  // capabilities by design, so it never appears in the grant-oriented capability reference.
  if (command.prefix.startsWith("__")) continue;
  if (!byPrefix.has(command.prefix)) byPrefix.set(command.prefix, []);
  byPrefix.get(command.prefix).push(command);
}
for (const list of byPrefix.values()) {
  list.sort((a, b) => a.file.localeCompare(b.file) || a.line - b.line);
}

const prefixes = [
  ...knownPrefixOrder.filter((p) => byPrefix.has(p)),
  ...[...byPrefix.keys()].filter((p) => !knownPrefixOrder.includes(p)).sort(),
];

function escapeCell(text) {
  return text.replaceAll("|", "\\|").replaceAll("`", "'");
}

function pageFor(prefix, list) {
  const rows = list
    .map((c) => {
      const args = c.args.length > 0 ? c.args.map((a) => `\`${a}\``).join(", ") : "&mdash;";
      const returns = c.returnType ? `\`${escapeCell(c.returnType)}\`` : "&mdash;";
      const description = c.summary ? escapeCell(c.summary) : "";
      return `| [\`${c.command}\`](https://github.com/Yupmoh/Ryn/blob/main/${c.file}#L${c.line}) | ${args} | ${returns} | ${description} |`;
    })
    .join("\n");
  return `# <code>${prefix}</code> commands

> [!NOTE]
> Generated at build time from the \`[RynCommand]\` attributes in the Ryn source
> (see <https://github.com/Yupmoh/Ryn/blob/main/website/tools/scan-commands.mjs>).
> Do not edit by hand. Invoke these from JavaScript with
> \`window.__ryn.invoke("...", args)\`; grant them by adding the \`${prefix}\`
> capability to your app's \`ryn.json\` (see the
> [capabilities guide](../../docs/capabilities.md)).

| Command | Arguments | Returns | Description |
|---------|-----------|---------|-------------|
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
<https://github.com/Yupmoh/Ryn/blob/main/website/tools/scan-commands.mjs>) do
not edit by hand. How to grant each prefix is covered in the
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
