import { strict as assert } from 'node:assert';
import { test } from 'node:test';
import { parseScenario } from '../scenario.mjs';

const head = 'name: Smoke\nstart: /\nsteps:\n';
test('parses role, text and CSS selectors with typed values', () => {
  const scenario = parseScenario(head + '  - action: click\n    selector: {role: button, name: Save}\n  - action: expect_count\n    selector: {css: .row}\n    count: 2\n  - action: expect_visible\n    selector: {text: Saved}\n');
  assert.equal(scenario.steps[1].count, 2);
});
test('rejects ambiguous selectors, unsafe navigation, unknown actions and aliases', () => {
  for (const source of [
    head + '  - action: click\n    selector: {role: button, css: button}\n',
    head + '  - action: goto\n    path: //other.example/\n',
    head + '  - action: execute\n',
    head + '  - action: click\n    selector: &sel {text: Save}\n  - action: click\n    selector: *sel\n',
    head + '  - action: expect_count\n    selector: {text: Save}\n    count: -1\n',
  ]) assert.throws(() => parseScenario(source));
});
