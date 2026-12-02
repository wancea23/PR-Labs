# Lab4: A message broker

A publish/subscribe message broker in C#, implemented in two parts: over HTTP with `HttpListener` and `HttpClient` (Part 1), and over gRPC with `Grpc.AspNetCore`, `Grpc.Net.Client`, `Grpc.Tools` and `Google.Protobuf` (Part 2).

Publishers send messages (`sender`, `body`) to a named topic; the broker assigns a sequential per-topic `id` (`1, 2, 3, ...`) and UTC `time`, saves the topic atomically to disk, puts the message into a queue and delivers it in order from a background worker to every active subscriber of that topic.

| Folder / File | Contents |
|---------------|----------|
| `Shared/` | `BrokerEngine.cs`, `BrokerMessage.cs`, `TokenStore.cs`, `BrokerLog.cs`, `BrokerArgs.cs`, `broker.proto` |
| `HttpBroker/` | Part 1 HTTP broker on `HttpListener` (no web frameworks) |
| `HttpPublisher/` | Part 1 HTTP console publisher on `HttpClient` |
| `HttpSubscriber/` | Part 1 HTTP console subscriber on `HttpClient` |
| `GrpcBroker/` | Part 2 gRPC broker on `Grpc.AspNetCore` (HTTP/2 only, no HTTP REST API) |
| `GrpcPublisher/` | Part 2 gRPC console publisher on `Grpc.Net.Client` |
| `GrpcSubscriber/` | Part 2 gRPC console subscriber on `Grpc.Net.Client` |
| `tokens.txt` | sample tokens file for Task 3 (`<token> <publisher> <topics>`) |
| `tests/` | automated end-to-end Python test scripts for Part 1 and Part 2 |

## Building

Requires the .NET 8 SDK or newer (also builds and runs on .NET 9 / .NET 10). From the `Lab4` folder:

```
dotnet build -c Release HttpBroker
dotnet build -c Release HttpPublisher
dotnet build -c Release HttpSubscriber

dotnet build -c Release GrpcBroker
dotnet build -c Release GrpcPublisher
dotnet build -c Release GrpcSubscriber
```

## Part 1: HTTP

Start the broker, then any number of publishers and subscribers in separate terminals:

```
dotnet run -c Release --project HttpBroker -- 8080
dotnet run -c Release --project HttpSubscriber -- http://127.0.0.1:8080 grades
dotnet run -c Release --project HttpPublisher -- http://127.0.0.1:8080 grades teacher
```

With Task 3 token authorization enabled:

```
dotnet run -c Release --project HttpBroker -- 8080 --tokens tokens.txt
dotnet run -c Release --project HttpPublisher -- http://127.0.0.1:8080 grades teacher tok-teacher
```

On Windows, binding `HttpListener` to all interfaces (`http://+:8080/`) requires a URL reservation; otherwise the broker falls back to `http://localhost:8080/` and `http://127.0.0.1:8080/`. For a demo between two computers on the same network, run once in an elevated terminal and allow port `8080` in the firewall:

```
netsh http add urlacl url=http://+:8080/ user=Everyone
```

### HTTP API

| Request | What it does | Answer |
|---------|--------------|--------|
| `POST /topics/{topic}/messages` | queues a message (`{"sender":"...","body":"..."}`) | `202 Accepted` with full message JSON |
| `GET /topics/{topic}/stream` | streams new messages as NDJSON lines (`?after=<id>` replays newer messages first) | `200 OK` (stays open) |
| `GET /topics` | returns all topics and their sizes (`[{"topic":"...","size":N}]`) | `200 OK` |

Every message JSON object contains `id`, `topic`, `sender`, `body` and `time`.

## Part 2: gRPC

Start the gRPC broker (HTTP/2 only, no HTTP API), then publishers and subscribers:

```
dotnet run -c Release --project GrpcBroker -- 5050
dotnet run -c Release --project GrpcSubscriber -- http://127.0.0.1:5050 grades
dotnet run -c Release --project GrpcPublisher -- http://127.0.0.1:5050 grades teacher
```

With Task 3 token authorization enabled:

```
dotnet run -c Release --project GrpcBroker -- 5050 --tokens tokens.txt
dotnet run -c Release --project GrpcPublisher -- http://127.0.0.1:5050 grades teacher tok-teacher
```

Both `GrpcSubscriber` and `HttpSubscriber` accept an optional `--from <id>` parameter (for example `--from 0` to replay all saved messages from id 1 before streaming new ones), and automatically reconnect using the last seen message id if the broker restarts.

## Persistence and tokens

- **Restarts (Task 2)**: by default `HttpBroker` stores topic files and `broker.log` in `data-http/`, and `GrpcBroker` in `data-grpc/` (override with `--data <dir>`). Each topic is written to `<topic>.json.tmp`, flushed to disk and atomically moved over `<topic>.json`, so killing the broker mid-write leaves the previous file intact and ids continue from `LastId + 1` after restart.
- **Strangers (Task 3)**: when started with `--tokens <file>`, publishing requires `Authorization: Bearer <token>` in HTTP or `authorization: Bearer <token>` metadata in gRPC. Missing/unknown tokens return `401 Unauthorized` (`WWW-Authenticate: Bearer`) / `Unauthenticated`; valid tokens publishing to a disallowed topic return `403 Forbidden` / `PermissionDenied`.
- **Log**: every request and every delivery writes a line to both the console and `broker.log` with time, client, topic, message id and result.

## Tests

After building all six projects in `Release`, run the automated end-to-end test scripts from `Lab4`:

```
python tests/test_http_broker.py
python tests/test_grpc_broker.py
```
