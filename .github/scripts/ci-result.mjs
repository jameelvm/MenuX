// The last job of ci.yml, the one check GitHub requires, and of nightly.yml. It fails unless every job succeeded and every test that
// exists was run: the jobs run only parts of the suites, so a test missing in all parts must not go unnoticed.
//   NEEDS='{…}' node .github/scripts/ci-result.mjs <folder with the downloaded reports>
import { appendFileSync, existsSync, readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { stripVTControlCharacters } from 'node:util';

/** Reasons a browser test may skip itself. Backend tests may not skip at all (`--fail-skips`), nor may unit tests. */
const ALLOWED_SKIPS = [
  'Measured once',
  'Safari moves through buttons with Tab only when the person switches that on',
];

/** GitHub counts a skipped job as passed; here that is allowed only when nothing but documents changed. */
export function jobProblems(needs) {
  const onlyDocuments =
    needs.changes?.result === 'success' && needs.changes.outputs?.code === 'false';
  return Object.entries(needs)
    .filter(
      ([name, { result }]) =>
        result !== 'success' && !(onlyDocuments && name !== 'changes' && result === 'skipped'),
    )
    .map(([name, { result }]) => `The job "${name}" ended as: ${result}.`);
}

/** Compares as lists, not as sets: two tests can have the same name. */
export function missingTests(expected, ran) {
  const left = new Map();
  for (const name of ran) {
    left.set(name, (left.get(name) ?? 0) + 1);
  }
  return expected.filter((name) => {
    const count = left.get(name) ?? 0;
    left.set(name, count - 1);
    return count <= 0;
  });
}

/** xUnit's CTRF report. */
export function backendTests(report) {
  return report.results.tests.map(({ name, status, duration, message }) => ({
    name,
    status: status === 'passed' || status === 'skipped' ? status : 'failed',
    seconds: duration / 1000,
    message,
  }));
}

/** Playwright's JSON report, and also its list of tests (`--list`), which has no results yet. */
export function browserTests(report) {
  const found = [];
  const walk = (suite, titles) => {
    for (const spec of suite.specs ?? []) {
      for (const test of spec.tests) {
        const results = test.results ?? [];
        found.push({
          name: `[${test.projectName}] ${[...titles, spec.title].join(' › ')}`,
          status: { expected: 'passed', skipped: 'skipped' }[test.status] ?? 'failed',
          seconds: results.reduce((sum, { duration }) => sum + duration, 0) / 1000,
          message: results.find(({ error }) => error)?.error.message,
          reason: test.annotations?.find(({ type }) => type === 'skip')?.description,
        });
      }
    }
    for (const inner of suite.suites ?? []) {
      walk(inner, [...titles, inner.title]);
    }
  };
  report.suites.forEach((suite) => walk(suite, []));
  return found;
}

/** Vitest's JSON report. */
export function unitTests(report) {
  return report.testResults.flatMap(({ assertionResults }) =>
    assertionResults.map(({ fullName, status, duration, failureMessages }) => ({
      name: fullName,
      status: status === 'passed' || status === 'failed' ? status : 'skipped',
      seconds: (duration ?? 0) / 1000,
      message: failureMessages?.[0],
    })),
  );
}

export function testProblems({ expected, groups }) {
  const problems = [];
  for (const [suite, names] of Object.entries(expected)) {
    const ran = groups
      .filter((group) => group.suite === suite)
      .flatMap(({ tests }) => tests.map(({ name }) => name));
    const missing = missingTests(names, ran);
    if (names.length === 0) {
      problems.push(`The list of ${suite} tests is empty.`);
    }
    if (missing.length > 0) {
      const more = missing.length > 5 ? `, and ${missing.length - 5} more` : '';
      problems.push(
        `${missing.length} ${suite} test(s) did not run: ${missing.slice(0, 5).join('; ')}${more}.`,
      );
    }
  }
  for (const { name, tests } of groups) {
    const failed = tests.filter(({ status }) => status === 'failed').length;
    const skipped = tests.filter(
      ({ status, reason }) => status === 'skipped' && !ALLOWED_SKIPS.includes(reason),
    );
    if (tests.length === 0) {
      problems.push(`${name}: no tests in the report.`);
    }
    if (failed > 0) {
      problems.push(`${name}: ${failed} test(s) failed.`);
    }
    if (skipped.length > 0) {
      problems.push(
        `${name}: ${skipped.length} test(s) skipped without an agreed reason, such as "${skipped[0].name}".`,
      );
    }
  }
  return problems;
}

export function summary(groups, problems) {
  const cell = (text) =>
    stripVTControlCharacters(String(text))
      .replace(/[\r\n|]+/g, ' ')
      .replace(/</g, '&lt;');
  const count = (tests, wanted) => tests.filter(({ status }) => status === wanted).length;
  const lines = [problems.length === 0 ? '## All checks passed' : '## Something is wrong', ''];
  lines.push(...problems.map((problem) => `- ${cell(problem)}`), '');
  if (groups.length > 0) {
    lines.push('| Tests | Passed | Failed | Skipped |', '|---|---|---|---|');
    for (const { name, tests } of groups) {
      lines.push(
        `| ${name} | ${count(tests, 'passed')} | ${count(tests, 'failed')} | ${count(tests, 'skipped')} |`,
      );
    }
    const all = groups.flatMap(({ tests }) => tests);
    lines.push(
      `| **Total** | ${count(all, 'passed')} | ${count(all, 'failed')} | ${count(all, 'skipped')} |`,
      '',
    );
    const failed = all.filter(({ status }) => status === 'failed').slice(0, 20);
    if (failed.length > 0) {
      lines.push(
        '### Failed tests',
        ...failed.map(
          ({ name, message }) => `- **${cell(name)}**: ${cell(message ?? '').slice(0, 300)}`,
        ),
        '',
      );
    }
    const slowest = [...all].sort((a, b) => b.seconds - a.seconds).slice(0, 10);
    lines.push(
      '### Slowest tests',
      ...slowest.map(({ name, seconds }) => `- ${seconds.toFixed(1)} s: ${cell(name)}`),
      '',
    );
  }
  return lines.join('\n');
}

const json = (path) => JSON.parse(readFileSync(path, 'utf8'));

/** Every job uploads `report-<job>` with its reports, and two jobs the lists of all tests. */
export function read(folder) {
  const expected = {};
  const groups = [];
  const readers = { backend: backendTests, browser: browserTests, unit: unitTests };
  for (const artifact of existsSync(folder) ? readdirSync(folder).sort() : []) {
    for (const file of readdirSync(join(folder, artifact), { recursive: true }).sort()) {
      const [, kind, suite, name] =
        /^(list|result)\.(backend|browser|unit)\.(.+)\.json$/.exec(file.split(/[\\/]/).at(-1)) ??
        [];
      const path = join(folder, artifact, file);
      if (kind === 'result') {
        groups.push({ suite, name: `${suite}: ${name}`, tests: readers[suite](json(path)) });
      } else if (kind === 'list') {
        const names =
          suite === 'browser' ? browserTests(json(path)).map((test) => test.name) : json(path);
        expected[suite] = [...(expected[suite] ?? []), ...names];
      }
    }
  }
  return { expected, groups };
}

export function evaluate(needs, folder) {
  const problems = jobProblems(needs);
  if (needs.changes?.outputs?.code === 'false') {
    return { groups: [], problems };
  }
  const { expected, groups } = read(folder);
  for (const suite of ['backend', 'browser']) {
    if (!expected[suite]) {
      problems.push(`The list of ${suite} tests is missing.`);
    }
  }
  if (needs.frontend && !groups.some(({ suite }) => suite === 'unit')) {
    problems.push('The reports of the frontend unit tests are missing.');
  }
  problems.push(...testProblems({ expected, groups }));
  return { groups, problems };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { groups, problems } = evaluate(JSON.parse(process.env.NEEDS), process.argv[2]);
  const text = summary(groups, problems);
  console.log(text);
  if (process.env.GITHUB_STEP_SUMMARY) {
    appendFileSync(process.env.GITHUB_STEP_SUMMARY, text);
  }
  process.exitCode = problems.length === 0 ? 0 : 1;
}
