// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
//
// Validates every shipped package file against its committed editor schema, in ONE process.
//
// WHY THIS EXISTS AS A SCRIPT. This check used to be a 105-entry GitHub Actions matrix -- one job per
// schema/file pair. Each job averaged 9 seconds of work, but GitHub bills a job a full minute, so the run cost
// ~105 billed minutes to do ~16 minutes of work: more than the entire 10-leg integration matrix. The pairs were
// never the expensive part; the per-job overhead was. Same coverage, one job, no per-pair job names.
//
// The pairs are derived: every committed .json-schemas/*.schema under Demos/ is paired with its package's files through
// the kind map in validate-demo-schemas.json, so a new package is checked without anyone adding it to a list. (A
// hand-kept list once covered 99 of 2,809 schemas.)

import { readFile, readdir } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import path from 'node:path';
import process from 'node:process';
import Ajv from 'ajv';

const repoRoot = path.resolve(import.meta.dirname, '..');
const kindsFile = path.join(import.meta.dirname, 'validate-demo-schemas.json');

/** Turns a glob (**, *) into a RegExp anchored at the repo root. Only the two forms the pair list uses. */
function globToRegExp(glob) {
  let rx = '';
  for (let i = 0; i < glob.length; i++) {
    const c = glob[i];
    if (c === '*' && glob[i + 1] === '*') {
      // `**/` matches any number of directories, including none
      if (glob[i + 2] === '/') { rx += '(?:[^/]+/)*'; i += 2; } else { rx += '.*'; i += 1; }
    } else if (c === '*') {
      rx += '[^/]*';
    } else if ('.+?^${}()|[]\\'.includes(c)) {
      rx += '\\' + c;
    } else {
      rx += c;
    }
  }
  return new RegExp('^' + rx + '$');
}

async function walk(dir, out = []) {
  let entries;
  try {
    entries = await readdir(dir, { withFileTypes: true });
  } catch {
    return out;                     // a directory the pattern names but the repo does not have
  }
  for (const e of entries) {
    const full = path.join(dir, e.name);
    if (e.isDirectory()) await walk(full, out);
    else out.push(full);
  }
  return out;
}

/** The fixed directory prefix of a glob, so a pattern walks its own subtree rather than the whole repo. */
function globRoot(glob) {
  const parts = glob.split('/');
  const fixed = [];
  for (const p of parts) {
    if (p.includes('*')) break;
    fixed.push(p);
  }
  return fixed.join('/');
}

const { kinds } = JSON.parse(await readFile(kindsFile, 'utf8'));
const ajv = new Ajv({ strict: false, allErrors: true });

let checked = 0;
const failures = [];
const pairs = [];
for (const file of await walk(path.join(repoRoot, 'Demos'))) {
  const rel = path.relative(repoRoot, file).split(path.sep).join('/');
  const at = rel.lastIndexOf('/.json-schemas/');
  if (at < 0 || !rel.endsWith('.schema')) continue;
  const pkg = rel.slice(0, at);
  const kind = rel.slice(at + '/.json-schemas/'.length).split('.')[0];
  if (!(kind in kinds)) {
    failures.push(`${rel}: no glob in validate-demo-schemas.json reaches the '${kind}' kind, so its files go unchecked`);
    continue;
  }
  pairs.push({ name: `${pkg}:${kind}`, kind, schema: rel, files: `${pkg}/${kinds[kind]}` });
}
// A package without events has nothing for its events schema to check. A kind whose glob matches nothing in ANY
// package is the silent hole: a folder renamed, a glob mistyped.
const kindsMatched = new Set();

for (const pair of pairs) {
  const schemaPath = path.join(repoRoot, pair.schema);
  if (!existsSync(schemaPath)) {
    failures.push(`${pair.name}: schema not found -- ${pair.schema}`);
    continue;
  }
  let validate;
  try {
    validate = ajv.compile(JSON.parse(await readFile(schemaPath, 'utf8')));
  } catch (err) {
    failures.push(`${pair.name}: schema will not compile -- ${pair.schema}: ${err.message}`);
    continue;
  }

  // Many pairs name a single file (Product.json) rather than a glob; walking a file path finds nothing, which
  // would check zero files and still report success -- the exact silent hole this script has to avoid.
  let candidates;
  if (!pair.files.includes('*')) {
    const literal = path.join(repoRoot, pair.files);
    candidates = existsSync(literal) ? [literal] : [];
  } else {
    const rx = globToRegExp(pair.files);
    const root = path.join(repoRoot, globRoot(pair.files));
    candidates = (await walk(root)).filter(f =>
      rx.test(path.relative(repoRoot, f).split(path.sep).join('/')));
  }

  // A pattern that matches nothing is a silent hole -- the old matrix would report a green job for it too, but
  // here it is at least named.
  if (candidates.length > 0) kindsMatched.add(pair.kind);

  for (const file of candidates) {
    checked++;
    let data;
    try {
      data = JSON.parse(await readFile(file, 'utf8'));
    } catch (err) {
      failures.push(`${path.relative(repoRoot, file)}: not valid JSON -- ${err.message}`);
      continue;
    }
    if (!validate(data)) {
      for (const e of validate.errors) {
        failures.push(`${path.relative(repoRoot, file)} [${pair.name}]: ${e.instancePath || '/'} ${e.message}`);
      }
    }
  }
}

for (const kind of new Set(pairs.map(p => p.kind))) {
  if (!kindsMatched.has(kind)) failures.push(`the '${kind}' glob (${kinds[kind]}) matched no file in any package`);
}
console.log(`validate-demo-schemas: ${pairs.length} schemas, ${checked} files checked`);

if (failures.length > 0) {
  console.error(`\n${failures.length} validation failure(s):`);
  for (const f of failures) console.error(`  ${f}`);
  process.exit(1);
}
console.log('all shipped package files match their committed schemas');
