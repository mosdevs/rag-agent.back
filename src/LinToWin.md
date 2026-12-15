# Run the backend, frontend and Python RAG on Windows

These examples use three folders under `C:\projects` named `rag-agent.back`, `rag-agent.front` and `rag`. Substitute your paths, private IP and browser origin. For a first installation, start at [section 1](#1-understand-what-moves).

## Update an existing Windows installation

**Keep your working Visual Studio configuration.** The changes to the Docker paths and frontend defaults require no new database migration, Python package installation or index rebuild for an already configured Windows setup.

1. Stop debugging and pull or merge the backend changes in the same checkout under the same Windows account. Keep `src\.docker\windows-vs`, the Windows virtual environment, `*.csproj.user`, .NET User Secrets and the Docker volumes. Keep `rag\.env` and `rag\storage` in the separate RAG checkout. Git does not supply these local settings and indexes.
2. Start Docker Desktop in Linux containers mode. In PowerShell, check the existing RAG installation and start the dependencies. Stop if the check fails and use the diagnostics in [section 3](#3-prepare-the-python-rag-checkout).

   ~~~powershell
   Set-Location C:\projects\rag-agent.back\src
   $python = (Resolve-Path .docker\rag-runtime\Scripts\python.exe -ErrorAction Stop).Path
   & $python -B CRA.RagService\Bridge\rag_bridge.py --rag-root C:\projects\rag --check
   if ($LASTEXITCODE -ne 0) { throw 'RAG check failed' }
   & $python windows-dev\stack.py up
   ~~~

3. Once startup succeeds, rebuild and run the four APIs in [section 6](#6-run-the-backend-in-visual-studio). Check `/ready`, then start the frontend in [section 7](#7-start-the-frontend-and-verify-chat) on the port you previously allowed. **If you used `http://localhost:5173`, keep port `5173`.**

### When to rerun the Windows helper

`windows-dev\stack.py` runs only infrastructure and MongoDB initialization in Docker. Visual Studio runs Chat in Development with `Chat:Rag:Python:PythonExecutable` and `Chat:Rag:Python:RagRoot` from User Secrets. The `/opt/rag-runtime/bin/python` and `/opt/rag` defaults are for Linux containers. Keep using `Scripts\python.exe` on Windows. Skip the Linux runtime installer and full-stack Compose commands.

If the browser origin, private IP or Python/RAG paths change, or Chat reports invalid absolute paths, stop the APIs and rerun the helper from `src` using the RAG interpreter. For example, to switch to the Next.js default port, use your actual IP and paths in this command.

~~~powershell
& $python windows-dev\configure.py --ip 192.168.1.20 --frontend-origin http://localhost:3000 --rag C:\projects\rag
~~~

Always include `--rag` for real questions. Omitting it selects the test fixture. With the original `.docker\windows-vs` intact, this command reuses your saved SMS template and key. If your IP changed, trust the newly generated `gateway.cer` using the import command in section 4. For an expired 30-day certificate, add `--renew` to the command and import the replacement. Restart all four APIs after reconfiguration.

## 1. Understand what moves

Docker Desktop runs PostgreSQL, MongoDB, RabbitMQ and ClamAV in **Linux containers**. Visual Studio builds and runs the Gateway, Auth, Chat and File APIs on Windows. Chat launches the separate Python checkout through `rag_bridge.py`. Leave `CRA.RagService.Api` stopped. Next.js runs in a separate PowerShell window.

Copy or clone all three source folders to Windows. A backend pull updates only `rag-agent.back`. Create the Python environment and install frontend packages on Windows. Leave Linux `.docker`, `node_modules` and `.next` directories behind.

With registry access, let Compose pull the pinned images. For an offline transfer, save the infrastructure images on Linux, transfer the archive securely to `C:\transfer`, then load it on Windows.

~~~sh
docker image save -o cra-infra-images.tar postgres:17.7-bookworm mongo:7.0.50 rabbitmq:3.13.7-management clamav/clamav:1.4.3
~~~

~~~powershell
docker load --input C:\transfer\cra-infra-images.tar
~~~

The archive contains image layers only. If Compose requests a pinned digest, connect Windows to the registry and let Compose fetch it. For a fresh installation use the new local volumes created below. To transfer existing data, take consistent PostgreSQL and MongoDB logical backups and restore them with their matching credentials. Keep source secrets private and avoid copying raw Linux volumes into Docker Desktop.

## 2. Install Windows prerequisites

Install Visual Studio with the ASP.NET/web workload, the .NET SDK pinned by `global.json` (10.0.405), Python 3.12, Git for Windows with OpenSSL, Docker Desktop, and Node.js with npm (the workspace was tested with Node 26). Install pgAdmin 4 if you want to inspect PostgreSQL. Start Docker Desktop in Linux containers mode. In PowerShell, verify `dotnet --version` from the backend checkout, `py -3.12 --version`, `docker info`, `node --version` and `npm.cmd --version`.

## 3. Prepare the Python RAG checkout

In PowerShell, create the interpreter Chat will use and install the backend's locked bridge dependencies:

~~~powershell
Set-Location C:\projects\rag-agent.back\src
py -3.12 -m venv .docker\rag-runtime
$python = (Resolve-Path .docker\rag-runtime\Scripts\python.exe).Path
& $python -m pip install --require-hashes -r CRA.RagService\Bridge\requirements.lock
~~~

In `C:\projects\rag`, copy `.env.example` to `.env` only if `.env` is missing. Set `OPENAI_API_KEY` and `OPENAI_API_BASE` privately there. Restore the approved `storage` directory, including `storage\hierarchical` and `storage\knowledge_graph`, and keep the original embedding model. If the indexes are absent, follow the [Windows index preparation steps](windows-dev/README.md#prepare-the-real-rag). Building indexes sends document content to the configured providers and may incur charges.

Run diagnostics, fix any reported missing dependency, setting, or index, and require the readiness check to pass:

~~~powershell
& $python -B CRA.RagService\Bridge\rag_bridge.py --rag-root C:\projects\rag --diagnose
& $python -B CRA.RagService\Bridge\rag_bridge.py --rag-root C:\projects\rag --check
~~~

The check must exit successfully and print `{"ready":true}`. It checks local prerequisites; it does not make a model request or prove answer quality.

## 4. Configure the Windows stack and start dependencies

Get the Windows PC's private IPv4 address with `ipconfig`. Use the exact frontend browser origin, including scheme and port, without a trailing slash. The example uses the Next.js default. Run the helper with the virtual environment's Python so Chat saves that interpreter path.

~~~powershell
& $python windows-dev\configure.py --ip 192.168.1.20 --frontend-origin http://localhost:3000 --rag C:\projects\rag --sms-template 123456
~~~

Replace the sample IP, origin and template ID. The script prompts privately for the authorized SMS.ir API key. A fresh installation needs both the template and key for real OTP login. Keep the generated files under `.docker\windows-vs` and local .NET User Secrets private. Preserve them when reusing the same volumes.

Start dependencies and apply the Auth, Chat and File PostgreSQL migrations. Run these commands one at a time and stop on any error. MongoDB initialization and the first ClamAV signature download can take several minutes.

~~~powershell
& $python windows-dev\stack.py up
& $python windows-dev\stack.py migrate
dotnet dev-certs https --trust
Import-Certificate -FilePath .docker\windows-vs\gateway.cer -CertStoreLocation Cert:\CurrentUser\Root
~~~

## 5. Connect pgAdmin to PostgreSQL

Optionally, open pgAdmin 4 on Windows and register a server for each database you want to inspect using these connection values.

| pgAdmin field | Value |
| --- | --- |
| Host name/address | `127.0.0.1` |
| Port | `55432` |
| Maintenance database | `cra_auth`, `cra_chat`, or `cra_files` |
| Username | Matching database name (`cra_auth`, `cra_chat`, or `cra_files`) |
| Password | Matching local file under `.docker\windows-vs\secrets\` (`auth_db_password`, `chat_db_password`, or `files_db_password`) |

Each database has a separate service account. The PostgreSQL port is bound to loopback, so it is available on the Windows PC only. In pgAdmin, select a database and open **Query Tool** to inspect its schemas and run read-only queries. Keep the password files private.

## 6. Run the backend in Visual Studio

Open `CRA.RagChatbot.sln`. Set `CRA.ApiGateway`, `CRA.AuthService.Api`, `CRA.ChatService.Api` and `CRA.FileService.Api` to **Start**. Use the `https` profiles for Auth, Chat and File and the normal project profile for Gateway. Keep the profiles in `Development` so they load User Secrets. Leave `CRA.RagService.Api` stopped.

Start debugging. The expected local endpoints are Auth `https://localhost:7001`, Chat `https://localhost:7202`, File `https://localhost:7203` and Gateway `https://localhost:8443`. Verify Gateway and dependency status from the backend PowerShell window.

~~~powershell
Invoke-WebRequest -UseBasicParsing https://localhost:8443/live
Invoke-WebRequest -UseBasicParsing https://localhost:8443/ready
& $python windows-dev\stack.py status
~~~

Both Gateway requests should return HTTP 200. `/ready` also checks downstream services and the Python RAG prerequisites. If it fails, check the individual `/ready` endpoints on ports 7001, 7202 and 7203. Inspect `& $python windows-dev\stack.py logs` and rerun the RAG checks for Chat failures. Development API docs are at `https://localhost:8443/swagger/index.html`.

## 7. Start the frontend and verify chat

Open a second PowerShell window on the same PC. Set `$port` to match the origin saved by `configure.py`. Use `5173` for the old guide's example or `3000` for a new setup following section 4.

~~~powershell
Set-Location C:\projects\rag-agent.front
npm.cmd ci  # Only on first install or when the frontend lockfile changes
$env:NEXT_PUBLIC_API_BASE_URL = 'https://localhost:8443'
$port = 3000  # Change to 5173 if your allowed origin is http://localhost:5173
npm.cmd run dev -- --hostname localhost --port $port
~~~

Open `http://localhost:3000` or `http://localhost:5173` to match the chosen port. The public API setting is the Gateway origin only. The app adds `/api` for REST and `/hubs/chat` for SignalR. Set the same variable before `npm.cmd run build` for a production build. Keep provider keys out of the frontend.

Sign in with an authorized SMS code, create a chat and ask an approved question about a paper in the shared corpus. Check that the answer streams and survives a page reload. Try a clarification in the same session. This exercises the provider call that `/ready` skips. Uploaded files are separate from the shared corpus. For manual API testing, follow [BackAPIs.md](BackAPIs.md) with `attachedFileIds: []` and a fresh UUID `requestId`.

If the browser reports CORS errors or SignalR stays offline, compare the address bar with `--frontend-origin`. Gateway and Chat check the exact origin, including scheme, host and port. Changing `FRONTEND_ORIGIN` in the backend Compose `.env` leaves the Visual Studio settings unchanged. Check browser trust for `gateway.cer` as well.

For a frontend developer on another computer, use the configured Windows IP in the API base (for example `https://192.168.1.20:8443`). Allow inbound TCP 8443 on the Windows **Private** firewall profile for that computer. Share only `.docker\windows-vs\gateway.cer` and have the developer trust it. Keep the PFX and secrets private. The allowed origin still refers to the frontend URL in that developer's browser.

## 8. Take a useful performance baseline

Warm up the APIs and dependencies first, then record which endpoint, build, machine, question, and time you measure. Use Visual Studio's **Diagnostic Tools/Profiler** while exercising one service flow at a time. Check container CPU and memory in Docker Desktop (or `docker stats`) to distinguish API time from dependency pressure. Use pgAdmin's Query Tool for database inspection and read-only `EXPLAIN (ANALYZE, BUFFERS)` on a specific query. Gateway `/live` and `/ready` are health checks, not representative throughput benchmarks. RAG latency includes external model/provider time, so compare repeated approved questions and record that separately from API timings.

When finished, press Ctrl+C in the frontend window, stop the four APIs in Visual Studio, then run `& $python windows-dev\stack.py stop` in the backend window. See the [Windows workflow](windows-dev/README.md) and [Python bridge](CRA.RagService/Bridge/README.md) for further details.
