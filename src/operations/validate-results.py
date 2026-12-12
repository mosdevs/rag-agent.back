#!/usr/bin/env python3
"""Check discovered test assemblies, TRX counters, and every result outcome."""
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

expected = {
    'CRA.AuthService.Tests', 'CRA.ChatService.Tests', 'CRA.FileService.Tests',
    'CRA.RagService.Tests', 'CRA.ApiGateway.Tests', 'CRA.Shared.Observability.Tests',
    'CRA.IntegrationTests',
}


def require(condition, message):
    if not condition:
        raise SystemExit(message)


ns = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
reports = list(Path(sys.argv[1]).glob('*.trx'))
seen = set()
total = 0
for report in reports:
    root = ET.parse(report).getroot()
    counters = root.find('t:ResultSummary/t:Counters', ns)
    require(counters is not None, f'{report}: missing counters')
    counts = {key: int(value) for key, value in counters.attrib.items()}
    results = root.findall('t:Results/t:UnitTestResult', ns)
    require(counts.get('total', 0) > 0, f'{report}: no tests')
    require(counts['total'] == counts.get('executed') == counts.get('passed') == len(results),
            f'{report}: inconsistent or unsuccessful counters: {counts}')
    require(all(result.attrib.get('outcome') == 'Passed' for result in results),
            f'{report}: unsuccessful individual result')
    definitions = root.findall('t:TestDefinitions/t:UnitTest/t:TestMethod', ns)
    assemblies = {Path(item.attrib['codeBase']).stem for item in definitions}
    require(len(assemblies) == 1, f'{report}: unexpected assemblies {assemblies}')
    assembly = assemblies.pop()
    require(assembly not in seen, f'{report}: duplicate report for {assembly}')
    seen.add(assembly)
    total += len(results)
    print(f'{assembly}: {len(results)} passed')
require(seen == expected, f'Missing/unexpected suites: missing={expected-seen}, extra={seen-expected}')
print(f'Validated {total} individual passed results across {len(seen)} suites; zero failed/skipped.')
