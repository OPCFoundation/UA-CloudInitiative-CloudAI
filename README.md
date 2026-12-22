# UA-CloudAI

An **MCP (Model Context Protocol) server** that gives agentic AI applications access to a
live industrial plant. It fronts three complementary interfaces of the
[Cloud Initiative Reference Solution](https://github.com/OPCF-Members/Cloud-Initiative-Reference-Solution):

| Backend | What it provides | Identifier |
|---|---|---|
| **[I3X](https://i3x.dev)** (`i3x4influx`) | The **semantic graph** — an ISA-95 hierarchy (enterprise → site → area → line → station → variable) joined by typed relationships | `elementId` |
| **OPC UA Web API** (UA Cloud Action) | The **raw address space** — a flat list of OPC UA nodes addressed by `NodeId` | `nodeId` |
| **[Neo4j](https://neo4j.com)** | The **knowledge graph** — what the data means: equipment, OPC UA types and ISA-95 concepts, and how they are connected. No measured values | equipment `path`, plus the `elementId` and `nodeId` to use with the other two |

The first two read the same underlying telemetry, but they answer different questions. The
server exposes a `describe_available_data` tool precisely so a model chooses correctly
between them.

Neo4j is optional. Without it, the `neo4j_` tools return an explanation and all others work
as usual.

Built with **.NET 10** and the official
[ModelContextProtocol](https://www.nuget.org/packages/ModelContextProtocol.AspNetCore) SDK.

---

## Table of Contents

- [How It Works](#how-it-works)
- [Tools](#tools)
- [Usage](#usage)
  - [The knowledge graph](#the-knowledge-graph)
- [Quick Start](#quick-start)
  - [Run with Docker](#run-with-docker)
  - [Run from source](#run-from-source)
- [Configuration](#configuration)
- [Connecting a Client](#connecting-a-client)
  - [MCP Inspector (browser)](#mcp-inspector-browser)
  - [Claude Desktop](#claude-desktop)
  - [VS Code / Visual Studio](#vs-code--visual-studio)
  - [Raw curl](#raw-curl)
- [Deploying to Kubernetes](#deploying-to-kubernetes)
- [Security](#security)
- [STRIDE Threat Model](#stride-threat-model)
- [Troubleshooting](#troubleshooting)

---

## How It Works

```
+-------------------+   MCP (Streamable HTTP or stdio)   +--------------------+
|  AI client / agent| ---------------------------------> |    UA-CloudAI      |
|  (Claude, VS Code,|   Basic auth (+ TLS)               |  MCP server (.NET) |
|   Inspector, ...) | <--------------------------------- |                    |
+-------------------+        JSON tool results           +---------+----------+
                                                                   |  Basic auth (+ TLS)
                  +-----------------------------+------------------+
                  v                             v                  v
      +-----------------------+   +-------------------+   +------------------------------+
      |  I3X (i3x4influx)     |   | OPC UA Web API    |   | Neo4j                        |
      |  semantic ISA-95 graph|   | (UA Cloud Action) |   | knowledge graph (no values)  |
      +-----------+-----------+   +---------+---------+   +---------------+--------------+
                  \____ same telemetry _____/                             |
                                ^                                         |
                                +------- elementId and nodeId of a value -+
```

1. A client connects to `/mcp` (HTTP) or launches the binary (stdio) and lists the tools.
2. Each tool call is translated by a typed client ([`Clients/I3XClient.cs`](./Clients/I3XClient.cs),
   [`Clients/OpcUaWebApiClient.cs`](./Clients/OpcUaWebApiClient.cs) or
   [`Clients/Neo4jClient.cs`](./Clients/Neo4jClient.cs)) into an HTTP request against the
   matching backend, carrying the configured backend credentials.
3. The JSON response is returned to the model. Arrays are capped at `MCP_MAX_RESULTS`
   items ([`Tools/ToolResult.cs`](./Tools/ToolResult.cs)) and the result notes how many were
   omitted, so a large plant cannot flood the model's context window.
4. Failures (unreachable backend, bad input, HTTP errors) are returned as plain-language
   guidance instead of exceptions, so the model can correct itself and retry.

The server is stateless and **read-only**: it never writes values, calls methods or alters
the plant.

### Project layout

| Path | Responsibility |
|---|---|
| `Program.cs` | Host setup, transport selection (HTTP/stdio), TLS, `/health`, tool registration. |
| `Configuration/ServerSettings.cs` | Reads and validates all environment variables. |
| `Authentication/` | Inbound Basic auth for `/mcp` and outbound Basic auth handler for backend calls. |
| `Clients/` | Typed HTTP clients for I3X, the OPC UA Web API and Neo4j, and the check that keeps Cypher read-only. |
| `Tools/` | MCP tool definitions, grouped as orientation, I3X, OPC UA and Neo4j. |
| `deployment.yaml` | Kubernetes Deployment and Service for the `cloud` namespace. |

---

## Tools

Eighteen tools in four groups.

**Orientation** — start here.

| Tool | Purpose |
|---|---|
| `describe_available_data` | Explains the three interfaces, which to use when, and a suggested call sequence. Costs nothing and makes later calls far more likely to succeed. |
| `check_connectivity` | Reports each backend separately, so a failure can be attributed to connectivity, credentials or the query itself. |

**I3X — semantic graph.**

| Tool | Purpose |
|---|---|
| `i3x_browse_hierarchy` | Browse the ISA-95 hierarchy. The usual starting point. |
| `i3x_get_related_objects` | Follow typed relationships — how you walk from a line to its stations. |
| `i3x_get_objects` | Look up specific objects by `elementId`. |
| `i3x_read_current_values` | Current value, quality and timestamp. |
| `i3x_read_history` | Historical values over a time range. |
| `i3x_list_namespaces` | The OPC UA namespaces present. |
| `i3x_list_object_types` | Available object types, e.g. `ISA95:Workcell`. |
| `i3x_list_relationship_types` | Relationship types and their reverses. |
| `i3x_get_server_info` | Server version and capabilities. |

**OPC UA Web API — raw address space.**

| Tool | Purpose |
|---|---|
| `opcua_browse_nodes` | Flat list of every queryable tag. |
| `opcua_read_values` | Current `DataValue` for one or more `NodeId`s. |
| `opcua_read_history` | Raw historical values over a time range. |

**Neo4j — knowledge graph.**

| Tool | Purpose |
|---|---|
| `neo4j_describe_equipment` | Everything known about a station, line or site: location, OPC UA type, ISA-95 model and published values, each with the `i3xElementId` and `opcUaNodeId` needed to read it. Without arguments, lists all equipment. |
| `neo4j_search` | Find anything in the graph by part of its name, description or id. |
| `neo4j_get_schema` | Labels, properties and relationships that exist, for writing a query. |
| `neo4j_query` | Run a read-only Cypher query. |

---

## Usage

### Choosing an interface

| You want to... | Use |
|---|---|
| Understand plant structure (which stations belong to which line) | I3X |
| Ask questions by asset ("temperature of station 3 on line A") | I3X |
| Read a tag you already know the `NodeId` of | OPC UA Web API |
| See every raw tag regardless of model | OPC UA Web API |
| Know what kind of machine a station is, or what stations have in common | Neo4j |
| Go from a name ("assembly") straight to the ids of its values | Neo4j, then either of the others |

### Typical call sequence

1. `describe_available_data` — let the model learn the three interfaces.
2. `check_connectivity` — confirm the backends are reachable and credentials work.
3. `i3x_browse_hierarchy` with `root=true` — find the enterprise/site roots.
4. `i3x_get_related_objects` — walk down to the line, station and variables of interest.
5. `i3x_read_current_values` or `i3x_read_history` — read data using the `elementId`s found.

Or, for raw tags: `opcua_browse_nodes` → `opcua_read_values` / `opcua_read_history`.

Or, when the name of a station is known: `neo4j_describe_equipment` → `i3x_read_current_values`
or `opcua_read_values`.

### The knowledge graph

The graph is the one the reference solution builds from the OPC UA metadata messages, the
Station nodeset and the ISA-95 models; its
[Neo4j tutorial](https://github.com/OPCF-Members/Cloud-Initiative-Reference-Solution/blob/main/tutorial-neo4j-graph.md)
describes the content. `neo4j_query` accepts Cypher, for example:

```cypher
MATCH (e:Equipment)-[:hasValuesOf]->(p:EquipmentProperty)
RETURN p.name AS value, collect(e.name) AS stations
ORDER BY size(stations) DESC
```

Each query runs in Neo4j's read access mode, which rejects every write. A few statements that
do more than read are not covered by that mode, so the server refuses them itself:
`LOAD CSV`, which could fetch any URL, and procedure calls (`CALL db...`), some of which can
disconnect other users. `CALL { ... }` subqueries are allowed. The check looks at the plain
text, so it also refuses a query that merely has the word `CALL` in a string or comment.

A query that exceeds `NEO4J_QUERY_TIMEOUT_SECONDS` is stopped in Neo4j as well, not just
abandoned.

The `i3xElementId` is built the way **i3X for InfluxDB** builds it. With a different I3X
server, look the ids up with `i3x_browse_hierarchy` instead.

### Input conventions

- **Identifiers** must be passed exactly as returned by an earlier call — `elementId` for I3X
  tools, `nodeId` for OPC UA tools. They are not interchangeable. `neo4j_describe_equipment`
  returns both, as `i3xElementId` and `opcUaNodeId`.
- **Times** are ISO-8601 UTC, e.g. `2026-09-02T08:00:00Z`. The start must precede the end.
- **Result size** is capped by `MCP_MAX_RESULTS`; narrow queries (type filters, shorter time
  ranges, `numValuesPerNode`) when a result reports truncation.
- **`maxAge`** on `opcua_read_values` accepts a cached value up to that age in milliseconds;
  `0` forces a fresh read.

### Example prompts

- *"What production lines exist and which stations does each contain?"*
- *"Show the current energy consumption of every station on the assembly line."*
- *"Plot the pressure of the packaging station between 08:00 and 09:00 UTC today."*
- *"Which stations reported bad-quality values in the last hour?"*
- *"What type of machine is the test station, and what does its status value mean?"*
- *"Which values do all stations have in common, and which does only one of them publish?"*

---

## Quick Start

### Run with Docker

```sh
docker build -t ua-cloudai .

docker run --rm -p 5000:5000 \
  -e I3X_BASE_URL="http://<device-ip>:8084" \
  -e OPCUA_WEBAPI_BASE_URL="http://<device-ip>:8082" \
  -e NEO4J_BASE_URL="http://<device-ip>:7474" \
  -e IOT_USERNAME="<username>" \
  -e IOT_PASSWORD="<password>" \
  -e MCP_USERNAME="<mcp-user>" \
  -e MCP_PASSWORD="<mcp-password>" \
  ua-cloudai
```

Confirm it is alive — `/health` needs no credentials:

```sh
curl -s http://localhost:5000/health
# {"status":"ok"}
```

### Run from source

```sh
dotnet run
```

---

## Configuration

Everything is environment variables, so the container never needs rebuilding.

| Variable | Default | Purpose |
|---|---|---|
| `MCP_TRANSPORT` | `http` | `http` for Docker and browser clients; `stdio` when a desktop app launches the binary directly. |
| `MCP_PORT` | `5000` | Port for the HTTP transport. |
| `I3X_BASE_URL` | `http://i3x4influx.cloud.svc.cluster.local:8084` | I3X server. |
| `OPCUA_WEBAPI_BASE_URL` | `http://ua-cloudaction.cloud.svc.cluster.local:8082` | UA Cloud Action. |
| `NEO4J_BASE_URL` | `http://neo4j.cloud.svc.cluster.local:7474` | Neo4j HTTP endpoint (not the Bolt port). Needs Neo4j 5.19 or later. |
| `IOT_USERNAME` / `IOT_PASSWORD` | — | Credentials for I3X and the Web API; the password is also used for Neo4j. Matches the reference solution's convention. |
| `I3X_USERNAME` / `I3X_PASSWORD` | falls back to `IOT_*` | Override for I3X only. |
| `OPCUA_WEBAPI_USERNAME` / `OPCUA_WEBAPI_PASSWORD` | falls back to `IOT_*` | Override for the Web API only. |
| `NEO4J_USERNAME` | `neo4j` | Neo4j user. Does **not** fall back to `IOT_USERNAME`, because the user of the Community edition is normally `neo4j`. |
| `NEO4J_PASSWORD` | falls back to `IOT_PASSWORD` | Neo4j password. |
| `NEO4J_DATABASE` | `neo4j` | Database to query. |
| `NEO4J_QUERY_TIMEOUT_SECONDS` | `30` | A graph query that takes longer is stopped. |
| `MCP_USERNAME` / `MCP_PASSWORD` | — | Credentials clients must present **to this server**. Unset means anonymous access. |
| `MCP_MAX_RESULTS` | `200` | Caps items per tool result, protecting the model's context window. |
| `HTTP_TIMEOUT_SECONDS` | `100` | Downstream request timeout. |
| `MCP_TLS_CERT_PATH` | — | PKCS#12 (`.pfx`) certificate. Setting it serves **HTTPS**. |
| `MCP_TLS_CERT_PASSWORD` | — | Password for the `.pfx`, if it has one. |
| `MCP_TLS_PEM_PATH` / `MCP_TLS_KEY_PATH` | — | PEM certificate and key, as mounted by a `kubernetes.io/tls` Secret. Alternative to the `.pfx`. |
| `BACKEND_CA_CERT_PATH` | — | PEM CA to additionally trust when calling the backends over HTTPS. Validation stays **on**. |
| `ALLOW_UNTRUSTED_BACKEND_CERTS` | `false` | Skips backend certificate validation. Last resort — see below. |

> ℹ️ **Two directions of authentication.** `IOT_*` (or the per-backend variables) authenticate
> this server *to* I3X, UA Cloud Action and Neo4j. `MCP_USERNAME` / `MCP_PASSWORD` authenticate
> clients *to this server*. They are independent and may differ.

---

## TLS

Basic auth sends **reversible** credentials on every single request. That is not a flaw in
Basic auth as such — it is only a problem over an unencrypted transport, where anyone on the
network path can read and replay them. **Basic auth over TLS is a sound combination**, and is
how this server is intended to run outside a local test.

Point it at a certificate and it serves HTTPS. Two forms are supported.

**PKCS#12 (`.pfx`):**

```sh
docker run --rm -p 5443:5443 \
  -v /path/to/certs:/certs:ro \
  -e MCP_PORT=5443 \
  -e MCP_TLS_CERT_PATH=/certs/server.pfx \
  -e MCP_TLS_CERT_PASSWORD='<pfx-password>' \
  -e MCP_USERNAME='<mcp-user>' \
  -e MCP_PASSWORD='<mcp-password>' \
  ua-cloudai
```

**PEM pair** — the shape a Kubernetes TLS Secret mounts, so no conversion step is needed:

```sh
kubectl create secret tls ua-cloudai-tls -n cloud --cert=tls.crt --key=tls.key
```

```sh
-e MCP_TLS_PEM_PATH=/tls/tls.crt \
-e MCP_TLS_KEY_PATH=/tls/tls.key
```

The endpoint then becomes `https://<host>:5443/mcp`, and the startup banner reflects the
scheme in use. If Basic auth is enabled **without** TLS, the server logs a warning at startup
rather than failing silently.

### Calling HTTPS backends

Once I3X and UA Cloud Action are themselves moved to HTTPS with privately issued
certificates, a container will not trust them by default. Pin their CA:

```sh
-e BACKEND_CA_CERT_PATH=/backend-ca/ca.crt
```

This keeps full chain verification enabled, checking against the system roots *plus* that CA.

> ⚠️ `ALLOW_UNTRUSTED_BACKEND_CERTS=true` exists as an escape hatch for quick diagnosis, but
> it disables certificate validation entirely and so removes protection against an active
> man-in-the-middle. Prefer `BACKEND_CA_CERT_PATH`. The server warns loudly when this is on.

---

## Connecting a Client

### MCP Inspector (browser)

The quickest way to see the tools and call them by hand:

```sh
npx @modelcontextprotocol/inspector
```

In the Inspector: set **Transport** to `Streamable HTTP`, **URL** to
`http://localhost:5000/mcp`, and if you set `MCP_USERNAME` / `MCP_PASSWORD`, add a header:

```
Authorization: Basic <base64 of user:password>
```

Generate that value with:

```sh
printf '%s' "user:password" | base64
```

### Claude Desktop

Claude Desktop speaks **stdio**, so it launches the server itself. This avoids any HTTP
listener and needs no `mcp-remote` bridge. Edit `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "ua-cloudai": {
      "command": "dotnet",
      "args": ["run", "--project", "D:\\Code\\UA-CloudAI", "--no-build"],
      "env": {
        "MCP_TRANSPORT": "stdio",
        "I3X_BASE_URL": "http://<device-ip>:8084",
        "OPCUA_WEBAPI_BASE_URL": "http://<device-ip>:8082",
        "NEO4J_BASE_URL": "http://<device-ip>:7474",
        "IOT_USERNAME": "<username>",
        "IOT_PASSWORD": "<password>"
      }
    }
  }
}
```

To use an already-running **HTTP** instance instead, bridge it with `mcp-remote`:

```json
{
  "mcpServers": {
    "ua-cloudai": {
      "command": "npx",
      "args": [
        "-y", "mcp-remote",
        "http://<device-ip>:5001/mcp",
        "--header", "Authorization:Basic <base64 of user:password>"
      ]
    }
  }
}
```

> ⚠️ In stdio mode the MCP protocol travels over **stdout**, so anything else printed there
> corrupts the stream and the client fails to start the server. This build redirects all
> logging to stderr when `MCP_TRANSPORT=stdio` — keep it that way if you add logging.

### VS Code / Visual Studio

Add to `.vscode/mcp.json`:

```json
{
  "servers": {
    "ua-cloudai": {
      "type": "http",
      "url": "http://localhost:5000/mcp",
      "headers": { "Authorization": "Basic <base64 of user:password>" }
    }
  }
}
```

### Raw curl

Useful for confirming the server works before involving any client:

```sh
curl -s -u "<mcp-user>:<mcp-password>" \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"curl","version":"1.0"}}}' \
  http://localhost:5000/mcp
```

---

## Deploying to Kubernetes

[`deployment.yaml`](./deployment.yaml) places the server in the `cloud` namespace alongside
the rest of the reference solution, already pointed at the in-cluster I3X, UA Cloud Action
and Neo4j services:

```sh
export IOT_USERNAME='<username>'
export IOT_PASSWORD='<password>'

envsubst '${IOT_USERNAME} ${IOT_PASSWORD}' < deployment.yaml | kubectl apply -f -
```

The MCP endpoint is then at `http://<device-ip>:5001/mcp`.

---

## Security

- **Basic auth both ways.** Inbound is enforced by middleware on `/mcp`; outbound credentials
  are attached to every downstream call.
- **`/health` is deliberately unauthenticated** so Kubernetes probes can reach it — a probe
  that cannot authenticate would restart a healthy container forever.
- **Credentials are compared in fixed time**, so a caller cannot recover them from response
  timing.
- **TLS is supported and recommended.** Basic auth transmits reversible credentials on every
  request, so set `MCP_TLS_CERT_PATH` (or the PEM pair) whenever the server is reachable
  beyond localhost. Plain HTTP remains the default only so a first local run needs no
  certificate; the server warns at startup if Basic auth is enabled without TLS.
- **Anonymous when unconfigured.** Leaving `MCP_USERNAME` / `MCP_PASSWORD` unset disables
  inbound auth — reasonable for stdio, where the transport is a private pipe, and not
  acceptable for a network-exposed deployment. The server logs a warning at startup when this
  is the case.

- **Graph queries are written by the model**, so they are treated as untrusted: they run in
  read mode, are checked before they are sent, and are limited in time and size. The Neo4j
  Community edition has no roles, so the account itself is an administrator. With the
  Enterprise edition, give this server a user with the `reader` role.

> ⚠️ This server is **read-only**: it browses and reads, and exposes no write, method-call or
> actuation path. That is a deliberate boundary — an agent can analyse the plant but cannot
> change it.

---

## STRIDE Threat Model

Trust boundaries: **client ↔ MCP server** and **MCP server ↔ backends** (I3X, UA Cloud
Action, Neo4j). The model driving the client is treated as untrusted input.

| Threat | Example | Mitigation | Residual risk / recommendation |
|---|---|---|---|
| **S**poofing | An unauthorised caller invokes tools; a rogue host impersonates a backend. | Inbound Basic auth on `/mcp` with constant-time comparison; outbound credentials on every backend call; TLS server certificate; backend certificate validation (with optional pinned CA via `BACKEND_CA_CERT_PATH`). | Anonymous if `MCP_USERNAME`/`MCP_PASSWORD` unset — always set them for network deployments. Never use `ALLOW_UNTRUSTED_BACKEND_CERTS` in production. |
| **T**ampering | Requests or results modified in transit; tampering with plant data via the agent. | TLS on both hops; server exposes no write/method-call tools; inputs (ids, timestamps) validated before forwarding; graph queries run in Neo4j's read access mode. | Without TLS, traffic can be altered. Data integrity at source remains the backends' responsibility. |
Standard ASP.NET Core logging (raise the log level to capture request details); the shared credential identifies the client class.
| **I**nformation disclosure | Credentials sniffed; plant telemetry leaked to unauthorised parties or to the model provider. | TLS; credentials supplied via environment/Kubernetes Secrets, never in source; `/health` returns no data; errors returned as guidance without stack traces or secrets; `LOAD CSV` and procedure calls refused, so a graph query cannot send data to another host. | Tool results are sent to the LLM — only connect models whose data handling is acceptable for your plant data. Basic auth over plain HTTP exposes credentials. |
| **D**enial of service | Huge queries or floods exhaust the server, backends or the model's context. | `MCP_MAX_RESULTS` caps result sizes; `HTTP_TIMEOUT_SECONDS` bounds downstream calls; history reads cap values per node; graph queries are stopped after `NEO4J_QUERY_TIMEOUT_SECONDS` and their results limited in size; Kubernetes probes restart unhealthy pods. | No built-in rate limiting — place an ingress or API gateway with rate limits in front for exposed deployments. |
| **E**levation of privilege | An agent (e.g. via prompt injection in data) escalates from reading to controlling the plant. | Strictly read-only tool surface — no write, method-call or actuation path; backend credentials should be read-only accounts; container runs as non-root. | Grant the backend account least privilege. In the Neo4j Community edition every account is an administrator, so there the boundary is this server's read mode and query check. Treat any future write-capable tool as a new threat boundary requiring human-in-the-loop approval. |

---

## Troubleshooting

| Symptom | Cause |
|---|---|
| `401` from `/mcp` | `MCP_USERNAME` / `MCP_PASSWORD` set but the client sent no or wrong credentials. |
| Tool returns `"Could not reach the I3X server"` | `I3X_BASE_URL` wrong, or `i3x4influx` not running. Call `check_connectivity`. |
| Tool returns I3X `HTTP 503` | The **I3X server itself** has no auth configured; it fails closed. Set its Basic auth variables. |
| `neo4j_` tools report `HTTP 401` | `NEO4J_PASSWORD` differs from the password of the Neo4j deployment. Neo4j blocks the user for a few seconds after several failed logins, so fix it before retrying. |
| `neo4j_describe_equipment` lists no equipment | No metadata message has reached the graph yet. The publisher sends them periodically; wait, or check Telegraf. |
| An id from Neo4j returns no value | The graph keeps values that are no longer published. Check when it was last sent with `i3x_read_history`. |
| Empty hierarchy from `i3x_browse_hierarchy` | Nothing published inside I3X's browse window. The simulated line is idle between shifts. |
| Claude Desktop shows the server as failed | In stdio mode, something wrote to stdout. Check the Claude logs; all logging must go to stderr. |
| History returns few values | The range covers a shift gap, or exceeds the historian's retention. |
| Client rejects the certificate | Self-signed cert not trusted by the client. Trust the CA, or use a properly issued certificate. |
| Backend call fails with a certificate error | Backend uses a privately issued certificate. Set `BACKEND_CA_CERT_PATH` to its CA. |
| Connection reset when calling `https://` | The server is serving plain HTTP — no certificate was configured. Check the startup banner's scheme. |
