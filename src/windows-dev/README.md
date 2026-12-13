# Run and test on Windows with Visual Studio

The frontend calls Gateway. Gateway forwards to Auth, Chat and File. Chat starts the separate Python RAG checkout through the backend bridge; there is no separate RAG HTTP server to start. The four startup projects are `CRA.ApiGateway`, `CRA.AuthService.Api`, `CRA.ChatService.Api`, and `CRA.FileService.Api`. Leave `CRA.RagService.Api` stopped.

## Prerequisites

Install the SDK pinned in the root `global.json` (currently .NET SDK 10.0.405), Visual Studio with support for that SDK and the ASP.NET/web workload, Git for Windows including OpenSSL, Python 3.12, and Docker Desktop running **Linux containers**. Check `dotnet --version`, `py -3.12 --version`, and `docker info`. If using a repository-local SDK, add its `.dotnet` directory to this terminal's PATH; the migration and verification helpers also discover it automatically.

The examples assume the backend is `C:\projects\rag-agent.back` and the separate RAG checkout is `C:\projects\rag`. Substitute your actual paths, private IPv4 address from `ipconfig`, frontend browser origin, and authorized SMS template ID. Run PowerShell commands from the backend `src` folder unless stated otherwise.

## Prepare the real RAG

Create a dedicated environment and install the backend's locked dependencies:

~~~powershell
Set-Location C:\projects\rag-agent.back\src
py -3.12 -m venv .docker\rag-runtime
$python = (Resolve-Path .docker\rag-runtime\Scripts\python.exe).Path
& $python -m pip install --require-hashes -r CRA.RagService\Bridge\requirements.lock
~~~

In the **separate RAG checkout**, copy its `.env.example` to `.env` if that file does not already exist, and privately fill `OPENAI_API_KEY` and `OPENAI_API_BASE` for the provider supported by its `config.py`. Preserve the chat and embedding models used by the existing indexes. The backend does not change those models.

Restore that checkout's prepared `storage` directory from its owner, including both index folders. If indexes do not exist, build them from its documents with the same runtime:

~~~powershell
Push-Location C:\projects\rag
& $python -B -c 'from ingestion.shared_nodes import build_shared_nodes; build_shared_nodes()'
& $python -B build_indexes.py
Pop-Location
~~~

Index building makes real embedding/model calls and can take time and provider credit. It is a one-time preparation step; preserve indexes for subsequent runs. Diagnose missing prerequisites and then check readiness:

~~~powershell
& $python -B CRA.RagService\Bridge\rag_bridge.py --rag-root C:\projects\rag --diagnose
& $python -B CRA.RagService\Bridge\rag_bridge.py --rag-root C:\projects\rag --check
~~~

The second command must exit zero and print `{"ready":true}`. These checks make no model calls and do not establish answer quality.

## Configure local services and dependencies

Run the helper with **the RAG environment's interpreter**; it records this interpreter for Chat. `--frontend-origin` is the URL shown in the frontend developer's browser, including scheme and port and without a trailing slash. The default is `http://localhost:3000`.

~~~powershell
& $python windows-dev\configure.py --ip 192.168.1.20 --frontend-origin http://localhost:5173 --rag C:\projects\rag --sms-template 136721
& $python windows-dev\stack.py up
& $python windows-dev\stack.py migrate
dotnet dev-certs https --trust
Import-Certificate -FilePath .docker\windows-vs\gateway.cer -CertStoreLocation Cert:\CurrentUser\Root
~~~

Supply your own authorized SMS.ir template ID; the helper prompts privately for its matching API key. Without `--sms-template`, SMS is deliberately disabled and real login cannot complete. Automated tests use controlled SMS responses. The helper stores configuration in local .NET User Secrets and generated files under ignored `.docker/windows-vs`. Keep the original secret directory when reusing Docker volumes. Rerun with `--renew` when the 30-day gateway certificate expires, then trust the renewed public certificate. The standalone key generators are unnecessary for this workflow.

`stack.py up` waits for PostgreSQL, the MongoDB replica set, RabbitMQ and ClamAV. The first ClamAV signature download can take several minutes. `stack.py migrate` explicitly applies all three services' migrations. Stop on any error; the APIs do not apply migrations at startup.

For a controlled backend-only smoke run, omit `--rag`. The helper clearly labels the controlled fixture; that mode does not validate the real RAG.

## Start the four APIs

Open `CRA.RagChatbot.sln` in Visual Studio and set the four startup projects above to **Start**, selecting the `https` profile for Auth, Chat and File. Start Gateway with its normal project profile. Alternatively, use four PowerShell terminals from `src`:

~~~powershell
dotnet run --project CRA.AuthService/Api --launch-profile https
dotnet run --project CRA.ChatService/Api --launch-profile https
dotnet run --project CRA.FileService/Api --launch-profile https
dotnet run --project CRA.ApiGateway
~~~

Auth listens on HTTPS 7001, Chat on 7202 and File on 7203. The helper's explicit Gateway Kestrel settings select **8443** even when its launch profile lists another port.

~~~powershell
Invoke-WebRequest https://localhost:8443/live
Invoke-WebRequest https://localhost:8443/ready
& $python windows-dev\stack.py status
~~~

Both HTTP checks must return 200. Docker's green health status probes process liveness only. If Gateway readiness fails, check `https://localhost:7001/ready`, `https://localhost:7202/ready` and `https://localhost:7203/ready`. For Chat failures run the RAG diagnostics above; for store failures check migration output and `stack.py logs`. Development Swagger is `https://localhost:8443/swagger/index.html`.

## Handoff to the frontend developer

Give them [BackAPIs.md](../BackAPIs.md) and these values:

| Setting | Local browser | Browser on another computer |
| --- | --- | --- |
| API base | `https://localhost:8443` | `https://192.168.1.20:8443` (your backend IP) |
| SignalR | API base + `/hubs/chat` | API base + `/hubs/chat` |
| Allowed origin | Exact frontend browser origin supplied to `--frontend-origin` | Same rule; `localhost` refers to the browser's computer |
| Certificate | Trust generated `gateway.cer` | Trust the same public `gateway.cer` on the browser computer |

For another computer, allow inbound TCP 8443 for the backend on your Windows private network, and keep the IP equal to the configured certificate address. Only share `gateway.cer`; never share the secret directory or PFX/private keys. The helper already binds Gateway to that private IP. The Docker-only workflow has different port bindings and is covered separately in [docker/README.md](../docker/README.md).

Acceptance sequence: request/verify a real OTP; read the profile; create a chat session; connect SignalR and join the session; send an approved corpus question with `attachedFileIds: []` and a new UUID `requestId`; observe tokens then the committed answer; reload history; answer a clarification in the same session; refresh credentials and reconnect. Verify a second account cannot read the first account's sessions/files.

File upload can be tested independently with a small UTF-8 TXT file, polling until `extracted`, then downloading and deleting it. The unchanged Python RAG searches only its existing shared corpus. Keep composer attachments disabled; uploaded files do not become searchable and do not advance to `ready` without a separate ingestion provider.

## Automated verification

With Docker Desktop running, from `src`:

~~~powershell
.\windows-dev\verify.ps1 -Python $python
~~~

The script runs Windows helper tests, deterministic Python bridge tests, restore/build/format, all seven .NET suites, and TRX validation. It uses unique ignored workspace directories for results and upload scratch, preserving your original TEMP/TMP settings. Tests create and clean up disposable databases; controlled providers avoid real SMS and model calls. Passing these tests does not replace the real OTP and model acceptance flow above.

To stop local dependencies after stopping the APIs:

~~~powershell
& $python windows-dev\stack.py stop
~~~
