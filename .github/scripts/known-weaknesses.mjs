// Lists the packages with publicly known weaknesses, for security.yml. Ends with an error if there are any.
//   node .github/scripts/known-weaknesses.mjs <nuget.json> <npm.json> <npm-shipped.json>
import { appendFileSync, readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

/** `dotnet list package --vulnerable --include-transitive --format json`: one line per package, not per project. */
export function nugetFindings(report) {
  if (!report.projects?.length || report.problems?.some(({ level }) => level === 'error')) {
    throw new Error('The .NET packages could not be checked.');
  }
  const found = new Map();
  for (const { frameworks = [] } of report.projects) {
    for (const { topLevelPackages = [], transitivePackages = [] } of frameworks) {
      for (const { id, resolvedVersion, vulnerabilities = [] } of [
        ...topLevelPackages,
        ...transitivePackages,
      ]) {
        for (const { severity, advisoryurl } of vulnerabilities) {
          const finding = {
            name: `${id} ${resolvedVersion}`,
            severity: severity.toLowerCase(),
            link: advisoryurl,
          };
          found.set(finding.name + finding.link, { ...finding, where: 'backend' });
        }
      }
    }
  }
  return [...found.values()];
}

/** `npm audit --json`, and the same with `--omit=dev`: what is only used to build and test never reaches a browser. */
export function npmFindings(all, shipped) {
  if (!all.vulnerabilities || !shipped.vulnerabilities) {
    throw new Error('The npm packages could not be checked.');
  }
  return Object.values(all.vulnerabilities).flatMap(({ name, via }) =>
    via
      .filter((cause) => typeof cause === 'object') // a text only names another package of this list
      .map(({ severity, url }) => ({
        name,
        severity,
        link: url,
        where: shipped.vulnerabilities[name] ? 'apps' : 'build tools only',
      })),
  );
}

export function summary(findings) {
  if (findings.length === 0) {
    return '## No package with a known weakness\n';
  }
  const order = ['critical', 'high', 'moderate', 'low'];
  const rows = [...findings]
    .sort((a, b) => order.indexOf(a.severity) - order.indexOf(b.severity))
    .map(({ name, severity, where, link }) => `| ${name} | ${severity} | ${where} | ${link} |`);
  return [
    `## Known weaknesses: ${findings.length}`,
    '',
    '| Package | Severity | Used in | Details |',
    '|---|---|---|---|',
    ...rows,
    '',
  ].join('\n');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [nuget, npm, shipped] = process.argv
    .slice(2)
    .map((path) => JSON.parse(readFileSync(path, 'utf8')));
  const findings = [...nugetFindings(nuget), ...npmFindings(npm, shipped)];
  console.log(summary(findings));
  if (process.env.GITHUB_STEP_SUMMARY) {
    appendFileSync(process.env.GITHUB_STEP_SUMMARY, summary(findings));
  }
  process.exitCode = findings.length === 0 ? 0 : 1;
}
