#!/usr/bin/env node
// Refreshes docs/.vitepress/data/ai-skills-covers.json, the vendored copy of the Critter Stack AI Skills'
// covers.json (JasperFx/ai-skills#540): which skill covers which exception type or diagnostic id. The
// <AiSkillCallout> component on the error-reference pages reads it at build time (jasperfx#1341, marten#6223).
//
//   npm run ai-skills:covers                     # from https://ai-skills.jasperfx.net/covers.json
//   npm run ai-skills:covers -- <url-or-path>    # from another URL, or a local ai-skills checkout's
//                                                # docs/public/covers.json
//
// Vendored rather than fetched during the docs build, so a build never depends on the network and a
// change to the callouts shows up in a diff. Run it after an AI Skills release, and commit the result.

import { readFile, writeFile } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const source = process.argv[2] ?? 'https://ai-skills.jasperfx.net/covers.json';
const target = join(dirname(fileURLToPath(import.meta.url)), 'data', 'ai-skills-covers.json');

async function load(from) {
  if (/^https?:\/\//.test(from)) {
    const response = await fetch(from);
    if (!response.ok) throw new Error(`GET ${from} answered ${response.status} ${response.statusText}`);
    return response.json();
  }
  return JSON.parse(await readFile(from, 'utf8'));
}

const covers = await load(source);

// The shape the component relies on: { "<exception or id>": ["<skill-name>", ...] }.
const problems = [];
if (covers === null || typeof covers !== 'object' || Array.isArray(covers)) {
  problems.push('the document is not a JSON object');
} else {
  for (const [key, skills] of Object.entries(covers)) {
    if (!Array.isArray(skills) || skills.length === 0 || skills.some((s) => typeof s !== 'string' || !/^[a-z0-9]+(-[a-z0-9]+)*$/.test(s))) {
      problems.push(`'${key}' does not map to a list of skill names`);
    }
  }
}
if (problems.length) {
  console.error(`${source} is not a covers.json:`);
  for (const p of problems) console.error(`  - ${p}`);
  process.exit(1);
}

const sorted = {};
for (const key of Object.keys(covers).sort()) sorted[key] = [...covers[key]].sort();
await writeFile(target, JSON.stringify(sorted, null, 2) + '\n');
console.log(`Wrote ${Object.keys(sorted).length} entries from ${source} to docs/.vitepress/data/ai-skills-covers.json`);
