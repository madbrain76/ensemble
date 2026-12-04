const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../gui/wwwroot/app.js'), 'utf8');
const start = source.indexOf('function seconds(value)');
const end = source.indexOf('function renderTurnTiming()');
assert(start >= 0 && end > start, 'the timing formatter must ship in the page');
const { turnTimingText } = vm.runInNewContext(source.slice(start, end) + '\n({ turnTimingText })');

assert.equal(turnTimingText(null), '');
assert.equal(turnTimingText({ total_ms: 11900, model_ms: 10900, tool_ms: 1000, tool_count: 1 }),
    'Total 11.9s · Model 10.9s · Tools (1) 1.0s');
assert.equal(turnTimingText({ total_ms: 120000, model_ms: 71000, tool_ms: 40000, tool_count: 2 }),
    'Total 2m 00s · Model 1m 11s · Tools (2) 40.0s · Other 9.0s');
console.log('PASS turn timing formats recorded durations and shows significant remaining time');
