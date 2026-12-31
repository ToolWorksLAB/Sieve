// Draws every Sieve logo file from the pixels below. Run: node Sieve/Design/make-logo.mjs
import fs from "node:fs";
import path from "node:path";
import zlib from "node:zlib";
import { fileURLToPath } from "node:url";

const ROOT = path.join(path.dirname(fileURLToPath(import.meta.url)), "..");
const INK = "#F5F7FA", BLACK = "#0A0D0F", NAVY = "#272A5D", PINK = "#FB50FD";

// An S whose middle bar is the sieve: two openings, and the one chosen pixel (o) has dropped through.
const MARK = [
  "#########",
  "#########",
  "##.......",
  "##.......",
  "##.##.###",
  ".......##",
  "..o....##",
  "#########",
  "#########",
];
const I = Array(7).fill("##");
const E = ["#####", "##...", "##...", "####.", "##...", "##...", "#####"];
const V = ["##..##", "##..##", "##..##", "##..##", "##..##", ".####.", "..##.."];
// Like the T of Tool Works Lab, the first letter stands taller than the rest.
const WORD = MARK.map((row, y) => [I, E, V, E].reduce((line, glyph) => line + "." + (y < 2 ? ".".repeat(glyph[0].length) : glyph[y - 2]), row));

const runs = (rows) => rows.flatMap((row, y) => [...row.matchAll(/#+|o+/g)].map((m) => ({ x: m.index, y, w: m[0].length, chosen: m[0][0] === "o" })));

function svg(rows, ink, { ground = null, pad = 0 } = {}) {
  const w = rows[0].length + pad * 2, h = rows.length + pad * 2;
  const all = runs(rows);
  const d = all.filter((r) => !r.chosen).map((r) => `M${r.x + pad} ${r.y + pad}h${r.w}v1h-${r.w}z`).join("");
  const dot = all.find((r) => r.chosen);
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${w} ${h}" width="${w * 32}" height="${h * 32}" shape-rendering="crispEdges" role="img" aria-label="Sieve">`
    + (ground ? `<path fill="${ground}" d="M0 0h${w}v${h}H0z"/>` : "")
    + `<path fill="${ink}" d="${d}"/><path fill="${PINK}" d="M${dot.x + pad} ${dot.y + pad}h1v1h-1z"/></svg>\n`;
}

const rgba = (hex) => [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16)).concat(255);

/** Whole pixels only, centred, so the blocks stay sharp at every size. */
function raster(rows, width, height, cell, ink, ground) {
  const data = Buffer.alloc(width * height * 4);
  const fill = (x0, y0, w, h, color) => {
    for (let y = y0; y < y0 + h; y += 1) for (let x = x0; x < x0 + w; x += 1) data.set(color, (y * width + x) * 4);
  };
  if (ground) fill(0, 0, width, height, rgba(ground));
  const left = Math.floor((width - rows[0].length * cell) / 2), top = Math.floor((height - rows.length * cell) / 2);
  runs(rows).forEach((r) => fill(left + r.x * cell, top + r.y * cell, r.w * cell, cell, rgba(r.chosen ? PINK : ink)));
  return { width, height, data };
}

function png({ width, height, data }) {
  const chunk = (type, body) => {
    const out = Buffer.alloc(body.length + 12);
    out.writeUInt32BE(body.length, 0);
    out.write(type, 4, "latin1");
    body.copy(out, 8);
    out.writeUInt32BE(crc(out.subarray(4, 8 + body.length)), 8 + body.length);
    return out;
  };
  const head = Buffer.alloc(13);
  head.writeUInt32BE(width, 0);
  head.writeUInt32BE(height, 4);
  head.set([8, 6, 0, 0, 0], 8);
  const lines = Buffer.alloc(height * (width * 4 + 1));
  for (let y = 0; y < height; y += 1) data.copy(lines, y * (width * 4 + 1) + 1, y * width * 4, (y + 1) * width * 4);
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk("IHDR", head), chunk("IDAT", zlib.deflateSync(lines, { level: 9 })), chunk("IEND", Buffer.alloc(0))]);
}
function crc(bytes) {
  let c = ~0;
  for (const b of bytes) {
    c ^= b;
    for (let k = 0; k < 8; k += 1) c = (c >>> 1) ^ (c & 1 ? 0xedb88320 : 0);
  }
  return ~c >>> 0;
}

/** A 32-bit bitmap for an .ico: rows bottom up, BGRA, then an empty mask. */
function bitmap({ width, height, data }) {
  const head = Buffer.alloc(40);
  head.writeUInt32LE(40, 0);
  head.writeInt32LE(width, 4);
  head.writeInt32LE(height * 2, 8);
  head.writeUInt16LE(1, 12);
  head.writeUInt16LE(32, 14);
  const body = Buffer.alloc(width * height * 4);
  for (let y = 0; y < height; y += 1) for (let x = 0; x < width; x += 1) {
    const from = (y * width + x) * 4;
    body.set([data[from + 2], data[from + 1], data[from], data[from + 3]], ((height - 1 - y) * width + x) * 4);
  }
  return Buffer.concat([head, body, Buffer.alloc(Math.ceil(width / 32) * 4 * height)]);
}
function ico(sizes) {
  const images = sizes.map(([size, cell]) => {
    const image = raster(MARK, size, size, cell, INK, NAVY);
    return { size, bytes: size === 256 ? png(image) : bitmap(image) };
  });
  const head = Buffer.alloc(6 + 16 * images.length);
  head.writeUInt16LE(1, 2);
  head.writeUInt16LE(images.length, 4);
  let offset = head.length;
  images.forEach(({ size, bytes }, i) => {
    const at = 6 + i * 16;
    head[at] = head[at + 1] = size % 256;
    head.writeUInt16LE(1, at + 4);
    head.writeUInt16LE(32, at + 6);
    head.writeUInt32LE(bytes.length, at + 8);
    head.writeUInt32LE(offset, at + 12);
    offset += bytes.length;
  });
  return Buffer.concat([head, ...images.map((image) => image.bytes)]);
}

const write = (name, content) => fs.writeFileSync(path.join(ROOT, name), content);
write("Assets/sieve-mark.svg", svg(MARK, INK, { ground: NAVY, pad: 2 }));
write("Assets/sieve-logo-light.svg", svg(WORD, INK));
write("Assets/sieve-logo-dark.svg", svg(WORD, BLACK));
write("Assets/sieve-logo-light.png", png(raster(WORD, WORD[0].length * 40, 360, 40, INK)));
write("Assets/sieve-logo-dark.png", png(raster(WORD, WORD[0].length * 40, 360, 40, BLACK)));
write("Assets/Sieve_Food4RhinoLogo.png", png(raster(MARK, 1080, 1080, 80, INK, NAVY)));
write("EmbeddedResources/plugin-utility.ico", ico([[16, 1], [24, 2], [32, 3], [48, 4], [256, 20]]));
