# Windows integration fixes: validation on December 13, 2026

Starting revision: `51eaeea`. Verification ran on this Linux host with .NET SDK 10.0.405 and disposable Docker PostgreSQL/MongoDB stores. Native Windows/Visual Studio/PowerShell execution was not available here.

## Final verification

~~~sh
bash operations/verify.sh TestResults/windows-health/final
~~~

Exit code: **0**. Restore, solution build (zero warnings/errors), formatting, Python suites, all seven .NET suites, TRX validation and diff checks passed. Scratch storage used the workspace volume.

| .NET suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Auth | 98 | 0 | 0 |
| Chat | 133 | 0 | 0 |
| RAG | 68 | 0 | 0 |
| File | 152 | 0 | 0 |
| Gateway | 58 | 0 | 0 |
| Shared observability | 38 | 0 | 0 |
| Cross-service acceptance | 3 | 0 | 0 |
| **Total** | **550** | **0** | **0** |

The final run also passed 33 deterministic bridge tests and 11 Windows configuration/launcher tests. Seven TRX reports under `src/TestResults/windows-health/final` were parsed by `operations/validate-results.py`; it validated every individual result and discovered suite, with no failures or skips. Reports are intentionally ignored by Git.

Additional completed checks:

- `PATH=/tmp/cra-phase8-tools:$PATH bash ci/verify.sh`: 16 delivery/Kubernetes contract tests, bridge/helper tests, shell/workflow lint and staging/production manifest validation passed. Existing local kubectl/actionlint tools were used.
- Standalone `windows-dev/KeyGenerator/KeyGenerator.csproj` restore/build and formatting passed. Functional checks verified a matching RSA pair, output anchored outside an arbitrary working directory, private-file permissions on POSIX, and refusal to replace an existing or partial pair.
- Independent review found no introduced blocking defect in the Windows guide, launcher, diagnostics or verification script. The PowerShell script was reviewed but not executed: this host has no PowerShell runtime.

## Requirement coverage

| Changed behavior | Evidence |
| --- | --- |
| Browser SignalR negotiation accepts standard client headers | `Browser_signalr_negotiation_preflight_allows_client_headers` |
| Unlisted origins and headers remain unavailable to the browser | `Browser_signalr_preflight_rejects_unlisted_origins`; `Browser_signalr_preflight_does_not_allow_unlisted_headers`; existing foreign hub origin tests |
| Python inherits essential Windows runtime/temp variables | `Python_process_preserves_Windows_runtime_and_temporary_directory_environment` |
| Auth/database/File/broker secrets remain excluded from Python | `Requests_are_written_as_JSON_stdin_and_service_environment_is_not_inherited` |
| Interpreter/path selection is portable | Updated process and hub tests use `PythonTestRuntime`; `Python_configuration_requires_absolute_paths` uses native absolute paths |
| Frontend origin is validated, normalized and applied consistently | `windows-dev/tests/test_configure.py`, including invalid-input and default behavior |
| Failed RAG checks do not generate local service settings | `test_rag_prerequisite_failure_is_actionable_and_preserves_settings` |
| Local SDK selection and EF environment are consistent | `windows-dev/tests/test_stack.py`, including invalid explicit SDK selection |
| Status/stop/logs do not require generated secrets | `test_status_stop_and_logs_remain_available_without_secrets` |
| RAG diagnostics identify prerequisites without leaking values or importing the graph | Seven new cases in `CRA.RagService/Bridge/tests/test_rag_bridge.py`; all existing readiness/generation cases retained |
| Key generators preserve existing keys | Functional standalone checks described above; no dedicated persisted generator test suite |
| Windows-native launch, certificate trust, live OTP and real model answer | **Not covered:** requires the Windows machine and configured external providers/indexes |

Test files changed: `CRA.ApiGateway.Tests/GatewayEndpointTests.cs`, `CRA.ChatService/Tests/Contracts/PythonRagClientTests.cs`, `CRA.ChatService/Tests/Api/PythonRagHubTests.cs`, `CRA.ChatService/Tests/PythonTestRuntime.cs`, `CRA.RagService/Bridge/tests/test_rag_bridge.py`, and `windows-dev/tests/test_configure.py` / `test_stack.py`. No new test project or dependency was added. Existing product expectations were retained; Unix-only path fixtures were replaced by equivalent native paths.

## Live acceptance still required

The existing Docker stack's Auth and File readiness endpoints returned 200. Chat and Gateway readiness returned 503. Container health status alone was green because its probe checks `/live`.

The real `/home/mos/Desktop/rag` checkout failed the prerequisite check. The new `--diagnose` command confirmed missing runtime packages, both built index docstores, and `OPENAI_API_KEY` / `OPENAI_API_BASE`. No provider credentials were fabricated, no model/embedding calls were made, and no indexes were built. Follow [the Windows guide](README.md) with the real provider settings and prepared corpus, then require Gateway `/ready` to return 200 and complete the frontend acceptance sequence.

Private upload attachments remain unsupported by the existing shared-corpus Python graph. This is an explicit product boundary, not a health check to bypass.

## Earlier failures resolved during verification

The first File test run used system `/tmp` and hit a disk quota on two upload-limit tests. The complete 152-test File suite then passed with workspace scratch, followed by the complete final seven-suite pass. Initial formatter/VSTest attempts hit sandbox pipe/socket restrictions; approved reruns passed. The first delivery check lacked kubectl on PATH; using the existing local tools passed. No code expectation was weakened to handle those environment failures.
