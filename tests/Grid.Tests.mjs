// Checks the Game Dashboard's best-fit maths. Run: node src/tests/Grid.Tests.mjs
import fs from 'node:fs';
import assert from 'node:assert';
const js = fs.readFileSync(new URL('../RBX Alt Manager/UI/dashboard.js', import.meta.url), 'utf8');
const bestFit = new Function(js.slice(js.indexOf('function bestFit'), js.indexOf('(function () {')) + 'return bestFit;')();
const fit = (n, w, h) => bestFit(n, w, h, 16, 54, 240);
// one game fills the window, limited by its height
assert.deepStrictEqual(fit(1, 1600, 800), { cols: 1, w: Math.floor((800 - 54) * 16 / 9) });
// four games on a wide window: two by two
assert.strictEqual(fit(4, 1400, 800).cols, 2);
// three on a low wide window: one row
assert.strictEqual(fit(3, 1800, 420).cols, 3);
// every answer up to the point of scrolling stays inside the box
for (let n = 1; n <= 12; n++) {
  const { cols, w } = fit(n, 1088, 560), rows = Math.ceil(n / cols);
  assert.ok(w >= 240 && cols * w + (cols - 1) * 16 <= 1088, 'width ' + n);
  if (rows * (w * 9 / 16 + 54) + (rows - 1) * 16 > 560 + 1) assert.ok(w < 240 + 100, 'only a crowded grid scrolls ' + n);
}
// too many to fit: columns of at least 240 px, and the page scrolls
assert.deepStrictEqual(fit(40, 1088, 560), { cols: 4, w: 260 });
console.log('Grid: all checks passed');
