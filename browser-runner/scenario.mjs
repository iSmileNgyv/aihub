import { readFile } from 'node:fs/promises';
import Ajv from 'ajv/dist/2020.js';
import { parseDocument } from 'yaml';

const schema = JSON.parse(await readFile(new URL('../contracts/project/ui-test.schema.json', import.meta.url)));
const validate = new Ajv().compile(schema);

export function parseScenario(source) {
  if (typeof source !== 'string' || Buffer.byteLength(source) > 32768) throw new Error('Scenario exceeds 32 KiB');
  const document = parseDocument(source, { version: '1.2' });
  if (document.errors.length || document.warnings.length) throw new Error('Invalid scenario YAML');
  const scenario = document.toJS({ maxAliasCount: 0 });
  if (!validate(scenario)) throw new Error(`Invalid scenario: ${validate.errors[0].instancePath} ${validate.errors[0].message}`);
  return scenario;
}
