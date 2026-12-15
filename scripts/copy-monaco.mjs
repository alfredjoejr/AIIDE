import { cp, mkdir, rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import path from "node:path";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

// Copy Monaco editor assets
const monacoSource = path.join(root, "node_modules", "monaco-editor", "min", "vs");
const monacoDest = path.join(root, "src", "AIIDE", "WebAssets", "vs");
await rm(monacoDest, { recursive: true, force: true });
await mkdir(path.dirname(monacoDest), { recursive: true });
await cp(monacoSource, monacoDest, { recursive: true });
console.log(`Copied Monaco assets to ${monacoDest}`);

// Copy xterm.js + FitAddon assets
const xtermDest = path.join(root, "src", "AIIDE", "WebAssets", "xterm");
await rm(xtermDest, { recursive: true, force: true });
await mkdir(xtermDest, { recursive: true });
await cp(
  path.join(root, "node_modules", "@xterm", "xterm", "lib", "xterm.js"),
  path.join(xtermDest, "xterm.js")
);
await cp(
  path.join(root, "node_modules", "@xterm", "xterm", "css", "xterm.css"),
  path.join(xtermDest, "xterm.css")
);
await cp(
  path.join(root, "node_modules", "@xterm", "addon-fit", "lib", "addon-fit.js"),
  path.join(xtermDest, "addon-fit.js")
);
console.log(`Copied xterm assets to ${xtermDest}`);
