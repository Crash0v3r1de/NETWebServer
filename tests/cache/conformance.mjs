// Judges the results of the public tests for HTTP caches. Only conformance.sh calls this.
import fs from 'node:fs'
import path from 'node:path'
import { pathToFileURL } from 'node:url'

const [suite, file] = process.argv.slice(2)
const load = name => import(pathToFileURL(path.join(suite, name)))
const { determineTestResult } = await load('test-engine/lib/results.mjs')
const { default: groups } = await load('tests/index.mjs')

const cdn = 'CDN-Cache-Control is for caches that somebody runs for the owner of the site; this one belongs to the owner'
const EXPECTED = {
  'headers-store-Set-Cookie2': 'a cookie is for one client, also in this obsolete form',
  'cdn-private': cdn,
  'cdn-no-cache': cdn,
  'cdn-no-store-cc-fresh': cdn,
  'cdn-fresh-cc-nostore': cdn,
  'interim-not-cached': 'responses before the real one, such as 103, are not passed on'
}

const { _traces, ...results } = JSON.parse(fs.readFileSync(file))
const counts = {}
let problems = 0
for (const test of groups.flatMap(g => g.tests).filter(t => !t.browser_only)) {
  const result = determineTestResult(groups, test.id, results)[3]
  counts[result] = (counts[result] ?? 0) + 1
  const failed = result === 'conformance test failed'
  if (failed && EXPECTED[test.id]) {
    console.log(`[intended] ${test.id}: ${EXPECTED[test.id]}`)
  } else if (failed || EXPECTED[test.id] || /harness|retried|not tested/.test(result)) {
    problems++
    console.log(`[${failed ? 'FAILED' : result}] ${test.id}: ${test.name}`)
  }
}

console.log(Object.entries(counts).map(([name, count]) => `${name}: ${count}`).join(', '))
console.log(`${problems} problems`)
process.exit(problems === 0 ? 0 : 1)
