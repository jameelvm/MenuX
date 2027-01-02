// node --test .github/scripts/ci.test.mjs
import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  browserTests,
  evaluate,
  jobProblems,
  missingTests,
  summary,
  testProblems,
} from './ci-result.mjs';
import { npmFindings, nugetFindings } from './known-weaknesses.mjs';
import { onlyDocuments } from './what-changed.mjs';

const code = { result: 'success', outputs: { code: 'true' } };
const documents = { result: 'success', outputs: { code: 'false' } };
const passed = (name) => ({ name, status: 'passed', seconds: 1 });

test('a job that failed, was cancelled or was skipped stops the merge', () => {
  for (const result of ['failure', 'cancelled', 'skipped']) {
    assert.equal(jobProblems({ changes: code, backend: { result } }).length, 1, result);
  }
  assert.deepEqual(jobProblems({ changes: code, backend: { result: 'success' } }), []);
});

test('jobs may be skipped only when nothing but documents changed', () => {
  assert.deepEqual(jobProblems({ changes: documents, backend: { result: 'skipped' } }), []);
  assert.equal(jobProblems({ changes: documents, backend: { result: 'failure' } }).length, 1);
  assert.equal(
    jobProblems({ changes: { result: 'failure' }, backend: { result: 'skipped' } }).length,
    2,
  );
});

test('which files are only documents', () => {
  const exists = () => true;
  assert.equal(onlyDocuments(['docs/README.md', 'progress.md'], exists), true);
  assert.equal(onlyDocuments(['docs/README.md', 'src/backend/a.cs'], exists), false);
  assert.equal(onlyDocuments(['docs/api/openapi.v1.json'], exists), false);
  assert.equal(onlyDocuments(['.github/workflows/ci.yml'], exists), false);
  assert.equal(
    onlyDocuments(['CLAUDE.md'], () => false),
    false,
    'a deleted document',
  );
  assert.equal(onlyDocuments([], exists), false, 'an unknown change');
});

test('a test that did not run is found, also among tests with the same name', () => {
  assert.deepEqual(missingTests(['a', 'b', 'b'], ['b', 'a', 'b']), []);
  assert.deepEqual(missingTests(['a', 'b', 'b'], ['a', 'b']), ['b']);
  const problems = testProblems({
    expected: { backend: ['a', 'b'] },
    groups: [{ suite: 'backend', name: 'x', tests: [passed('a')] }],
  });
  assert.match(problems[0], /1 backend test\(s\) did not run: b/);
});

test('a failed test, an empty report and an unexplained skip stop the merge; an agreed skip does not', () => {
  const problems = (tests) =>
    testProblems({ expected: {}, groups: [{ suite: 'browser', name: 'x', tests }] });
  assert.equal(problems([{ name: 'a', status: 'failed' }]).length, 1);
  assert.equal(problems([]).length, 1);
  assert.equal(problems([{ name: 'a', status: 'skipped' }]).length, 1);
  assert.deepEqual(problems([{ name: 'a', status: 'skipped', reason: 'Measured once' }]), []);
});

test('reports that never arrived stop the merge', () => {
  assert.equal(
    evaluate({ changes: code, frontend: { result: 'success' } }, 'no such folder').problems.length,
    3,
  );
  assert.deepEqual(
    evaluate({ changes: documents, backend: { result: 'skipped' } }, 'no such folder').problems,
    [],
  );
});

test('a flaky browser test counts as failed, and the summary names it', () => {
  const tests = browserTests({
    suites: [
      {
        specs: [
          {
            title: 'opens',
            tests: [
              {
                projectName: 'firefox',
                status: 'flaky',
                results: [{ duration: 5, error: { message: 'too | \u001b[2mslow\u001b[22m' } }],
              },
            ],
          },
        ],
      },
    ],
  });
  assert.equal(tests[0].status, 'failed');
  assert.match(
    summary([{ name: 'browser: firefox', tests }], ['x']),
    /\*\*\[firefox\] opens\*\*: too\s+slow\n/,
  );
});

test('a known weakness is listed once, with where the package is used', () => {
  const weak = {
    id: 'Weak',
    resolvedVersion: '1.0.0',
    vulnerabilities: [{ severity: 'High', advisoryurl: 'x' }],
  };
  const project = { frameworks: [{ transitivePackages: [weak] }] };
  assert.deepEqual(nugetFindings({ projects: [project, project, {}] }), [
    { name: 'Weak 1.0.0', severity: 'high', link: 'x', where: 'backend' },
  ]);
  const tool = { name: 'tool', via: [{ severity: 'low', url: 'y' }] };
  const user = { name: 'user', via: ['tool'] };
  const where = (shipped) =>
    npmFindings({ vulnerabilities: { tool, user } }, { vulnerabilities: shipped }).map(
      (f) => f.where,
    );
  assert.deepEqual(where({}), ['build tools only']);
  assert.deepEqual(where({ tool }), ['apps']);
});

test('a check that could not be made is not taken for a clean one', () => {
  assert.throws(() => nugetFindings({ projects: [] }));
  assert.throws(() => nugetFindings({ projects: [{}], problems: [{ level: 'error' }] }));
  assert.throws(() => npmFindings({ error: {} }, { vulnerabilities: {} }));
});
