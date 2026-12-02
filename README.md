# VyshBuild - Homework 3 submission

VyshBuild is a small C#/.NET 10 service that accepts a source archive, stores it,
checks its structure synchronously, and returns a build report. It is an
educational heuristic; it does not compile or run submitted code.

## Start the system

From this folder, run:

```bash
docker compose up --build
```

Wait for the three services to finish starting. The API Gateway is at
`http://localhost:8080`; File Store and File Analysis are also exposed locally
on ports `8081` and `8082` for inspection. Files and reports survive container
restarts in named Docker volumes.

Import `postman/VyshBuild.postman_collection.json` into Postman. In **Submit
project archive**, enter a student name and choose a ZIP file containing a
`.sln` or `.csproj` file and at least one `.cs` file. The request returns the
submission ID, artifact metadata, and build report. The collection then saves the
report and assignment IDs for its later requests.

## API routes

All client requests go through the Gateway:

| Method | Route | Purpose |
| --- | --- | --- |
| `POST` | `/api/submissions` | Upload form fields `studentName`, `assignmentId`, and `file`; synchronously store and analyze the artifact |
| `POST` | `/api/analysis/retry` | Retry analysis for a saved artifact using the `retryRequest` object returned by a partial-failure response |
| `GET` | `/api/reports/{reportId}` | Get one build report |
| `GET` | `/api/assignments/{assignmentId}/reports` | Get reports and passed/failed counts for an assignment |
| `GET` | `/dashboard/{assignmentId}` | Show a simple visual report card in a browser |
| `GET` | `/health` | Check whether the Gateway process is responding |

Service-level health routes are available at `http://localhost:8081/health` and
`http://localhost:8082/health`.

## Services and synchronous flow

- **File Store** owns uploaded files and their metadata. It does not analyze
  submissions or keep build reports.
- **File Analysis** asks File Store for the saved artifact, runs the heuristic,
  stores the result, and serves one report or an assignment summary.
- **API Gateway** is the client's single entry point. It uploads the file to
  File Store, then synchronously asks File Analysis to check it, then returns the
  report.

```text
Client -> API Gateway -> File Store (save bytes + metadata)
                      -> File Analysis -> File Store (read bytes)
                      <- Build report
       <- submission response
```

Each service is a separate ASP.NET Core process and Docker image. Data belongs to
the service that owns it: the Store volume contains files and artifact metadata;
the Analysis volume contains reports. There is no shared database.

## Heuristic and error behavior

The checker accepts a non-empty ZIP archive only when it can read the archive and
finds at least one `.sln` or `.csproj` file and at least one `.cs` file. It checks
entry names and does not extract files or execute submitted content. This keeps
the check safe and makes the result easy to explain; a green result means the
project has a plausible C# structure, not that it truly compiles.

The Gateway uses short HTTP timeouts and returns a clear `503` response if File
Store or File Analysis cannot be reached. If Store saved the artifact but
Analysis is down, the response includes a `retryRequest` object. After Analysis
returns, send that object as JSON to `/api/analysis/retry`; the original artifact
is reused. If File Store is down, the file was not accepted and the client should
retry the whole submission. There is no hidden retry, broker, Outbox, or Saga
because this homework asks for a synchronous flow.

## AI assistance

AI assistance was used to analyze the requirements and check the architecture. 
