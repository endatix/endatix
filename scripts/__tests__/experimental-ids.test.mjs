import { test } from 'node:test';
import assert from 'node:assert/strict';
import { checkIds, parseNextFree, parseProps, parseTable, parseUsed } from '../lib/experimental-ids.mjs';

const agents = (rows, next) =>
  ['  | ID | Feature | Types |', '  | --- | --- | --- |', ...rows.map(([id, f]) => `  | \`${id}\` | ${f} | \`T\` |`), '', `  Next free ID: \`${next}\`.`].join('\n');

const check = ({ rows, next, props, used = [], main = null }) =>
  checkIds({
    table: parseTable(agents(rows, next)),
    nextFree: parseNextFree(agents(rows, next)),
    props: parseProps(`<EndatixExperimentalIds>${props.join(';')}</EndatixExperimentalIds>`),
    used: parseUsed(used.map((id) => `[Experimental("${id}")]`).join('\n')),
    mainTable: main && parseTable(agents(main, 'ENDATIX0099')),
  });

test('agreeing table, props and attributes pass', () => {
  assert.deepEqual(check({ rows: [['ENDATIX0001', 'A']], next: 'ENDATIX0002', props: ['ENDATIX0001'], used: ['ENDATIX0001'] }), []);
});

test('a props ID, a table row or an attribute without its partner fails', () => {
  const errors = check({ rows: [['ENDATIX0001', 'A']], next: 'ENDATIX0003', props: ['ENDATIX0002'], used: ['ENDATIX0004'] });
  assert.equal(errors.length, 3);
  assert.match(errors[0], /ENDATIX0002 is in EndatixExperimentalIds/);
  assert.match(errors[1], /ENDATIX0001 has a row/);
  assert.match(errors[2], /ENDATIX0004 is used/);
});

test('a next free ID the table already holds fails', () => {
  assert.match(check({ rows: [['ENDATIX0007', 'A']], next: 'ENDATIX0007', props: ['ENDATIX0007'] })[0], /next free ID is ENDATIX0007/);
});

test('a feature branch ID that main does not hold fails until main reserves it', () => {
  const branch = { rows: [['ENDATIX0006', 'Required actions']], next: 'ENDATIX0007', props: ['ENDATIX0006'] };
  assert.match(check({ ...branch, main: [] })[0], /ENDATIX0006 \(Required actions\) has no row on main\. Reserve it on main first/);
  assert.deepEqual(check({ ...branch, main: [['ENDATIX0006', 'Required actions']] }), []);
});

test('an ID main took for another feature fails (the ENDATIX0007 collision)', () => {
  const errors = check({
    rows: [['ENDATIX0007', 'Teammate invite eligibility']],
    next: 'ENDATIX0008',
    props: ['ENDATIX0007'],
    main: [['ENDATIX0007', 'Reporting rebuild']],
  });
  assert.match(errors[0], /"Teammate invite eligibility" here but "Reporting rebuild" on main/);
});
