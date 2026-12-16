# Comparison Report: JSON vs Protobuf for UC 2.3 History API

All numbers come from **our own implementation** (the Job Orchestrator history endpoint `GET /api/jobs/{jobId}/runs`), measured by
[`job-scheduler/benchmarks/JobScheduler.Benchmarks`](../../../job-scheduler/benchmarks/JobScheduler.Benchmarks). Raw outputs are in
[`results/`](results/):

| File | Mode | What it holds |
|------|------|---------------|
| [`quick.md`](results/quick.md) | `quick` | Payload bytes and mean serialize/deserialize time (Stopwatch) at 100 / 500 / 1,000 records |
| [`benchmark.md`](results/benchmark.md) | `benchmark` | BenchmarkDotNet, mean time and allocated memory |
| [`http.md`](results/http.md) | `http` | Status, content type and body bytes on the wire from the real API on Kestrel |
| [`load.md`](results/load.md) | `load` | 1,000 concurrent downloaders, three runs |
| [`lab-tool.md`](results/lab-tool.md) | lab tool | The provided reference tool, for cross-checking only |

Machine for every file: Apple M3 Pro, 11 logical cores, macOS 27.2.1, .NET 10.0.2, Release build, laptop **on battery with other
apps open**. Units: 1 KB = 1,000 B and 1 MB = 1,000,000 B, except the BenchmarkDotNet "Allocated" column (KB = 1,024 B).

Test data: 100 / 500 / 1,000 runs of one job, one run per minute, 70 % Succeeded, 15 % Failed, 5 % TimedOut, 5 % Running, 5 %
Pending or LockFailed, with start/finish times and a 40–200 character `errorSummary` on failed runs (fixed seed 42).

## Format Overview

| Format | Type | Schema Required | Human Readable |
|--------|------|-----------------|----------------|
| JSON | Text | No | Yes |
| Protobuf | Binary | Yes (.proto) | No |

Same route and same response shape for both formats; the client picks one with the `Accept` header
(`application/x-protobuf`, otherwise JSON). Protobuf contract: [`run_history.proto`](../../../job-scheduler/src/JobScheduler.JobOrchestrator.Api/Protos/run_history.proto).

---

## Payload Size Analysis

Source: [`quick.md`](results/quick.md). The same bytes were read over HTTP ([`http.md`](results/http.md), below).

| Records | JSON (bytes) | Protobuf (bytes) | Reduction |
|---------|-------------|-----------------|-----------|
| 100     | 22,725      | 6,708           | 70.5%     |
| 500     | 115,348     | 35,304          | 69.4%     |
| 1,000   | 228,170     | 67,979          | 70.2%     |

**Average size reduction**: 70.0% (Protobuf is about 3.3–3.4× smaller). Per record: about 228 B in JSON and 68 B in Protobuf.

Why Protobuf is smaller here: no field names (JSON repeats `runId`, `scheduledFor`, `status`, `startedAt`, `finishedAt`,
`errorSummary` in every row, and writes `null` fields); `runId` is 16 bytes instead of a 36-character string; times are
varint milliseconds instead of 24-character ISO strings; the status is a one-byte enum instead of a string; absent optional
fields are not written at all.

---

## Performance Analysis

Mean time per call, [`quick.md`](results/quick.md) (500 ms warm-up, then 1,000 timed iterations).
"Serialize" is the mapper plus the serializer, from the list of `JobRunView` to bytes. "Deserialize" is bytes back to the object model.

| Operation | Format | 100 recs (ms) | 1,000 recs (ms) |
|-----------|--------|---------------|-----------------|
| Serialize | JSON | 0.020 | 0.200 |
| Serialize | Protobuf | 0.007 | 0.073 |
| Deserialize | JSON | 0.046 | 0.344 |
| Deserialize | Protobuf | 0.006 | 0.059 |

Protobuf serializes about 2.7–2.9× faster and deserializes about 5.8–7.7× faster.

BenchmarkDotNet cross-check with allocations ([`benchmark.md`](results/benchmark.md), `[MemoryDiagnoser]`):

| Operation | Format | 100 recs: mean | 100 recs: allocated | 1,000 recs: mean | 1,000 recs: allocated |
|-----------|--------|---------------|---------------------|------------------|-----------------------|
| Serialize | JSON | 13.63 µs | 32.01 KB | 159.70 µs | 317.09 KB |
| Serialize | Protobuf | 7.80 µs | 22.95 KB | 79.30 µs | 223.41 KB |
| Deserialize | JSON | 34.76 µs | 34.20 KB | 332.65 µs | 333.76 KB |
| Deserialize | Protobuf | 6.10 µs | 21.70 KB | 58.35 µs | 211.41 KB |

BenchmarkDotNet agrees on the ratios: Protobuf serializes about 1.8–2.0× faster (the quick table shows about 2.7× because
a Stopwatch loop is noisier), deserializes about 5.7× faster, and allocates 28–30 % less to serialize and about 37 % less to deserialize.

The server only serializes, so the serialize rows matter for the API. Deserialization is the cost paid by the client.

---

## Bandwidth Impact at Scale (1,000 Concurrent Users)

Assuming each user downloads one 1,000-record page per second (payload × 1,000):

| Format | Payload per request | Total bandwidth (1K users) |
|--------|--------------------|-----------------------------|
| JSON | 228.17 KB | 228.17 MB/s (1,825 Mbit/s) |
| Protobuf | 67.98 KB | 67.98 MB/s (544 Mbit/s) |
| **Savings** | 160.19 KB | 160.19 MB/s (70.2 %) |

For one wave of 1,000 simultaneous downloads the totals are 228.17 MB (JSON) and 67.98 MB (Protobuf).

---

## HTTP on the Wire

Source: [`http.md`](results/http.md), the real API on Kestrel loopback, no response compression, one request per cell.

| Take | JSON body (bytes) | JSON headers | Protobuf body (bytes) | Protobuf headers |
|------|-------------------|--------------|-----------------------|------------------|
| 100 | 22,725 | `application/json`, chunked | 6,708 | `application/x-protobuf`, `Content-Length: 6708` |
| 500 | 115,348 | `application/json`, chunked | 35,304 | `application/x-protobuf`, `Content-Length: 35304` |
| 1,000 | 228,170 | `application/json`, chunked | 67,979 | `application/x-protobuf`, `Content-Length: 67979` |

Body sizes on the wire equal the serializer output in `quick.md`, so the HTTP layer adds nothing to the body. All responses were
status 200. JSON is sent chunked (no `Content-Length`); Protobuf is sent with an exact `Content-Length`.

---

## Load Test: 1,000 Concurrent Downloaders

Source: [`load.md`](results/load.md). The real API on Kestrel loopback with a fake `IRunService`. 1,000 virtual users, each
doing 5 sequential downloads of 1,000 records and reading the whole body, one shared `HttpClient`; 5,000 requests per format and
run; formats run one after another. **Median of 3 runs** (the range is in brackets). Errors: **0** in all 6 format runs.

| Metric | JSON | Protobuf | Protobuf vs JSON |
|--------|------|----------|------------------|
| Requests per second | 2,326 (2,271–2,445) | 3,471 (3,397–3,490) | +49 % |
| Wall time for 5,000 requests | 2.15 s (2.05–2.20) | 1.44 s (1.43–1.47) | −33 % |
| Latency p50 | 418 ms (400–432) | 258 ms (243–273) | −38 % |
| Latency p95 | 629 ms (535–717) | 436 ms (409–488) | −31 % |
| Latency p99 | 651 ms (585–742) | 443 ms (431–507) | −32 % |
| Latency max | 664 ms (609–907) | 491 ms (432–511) | −26 % |
| Data received per run | 1,140.8 MB | 339.9 MB | −70 % |
| CPU per request (server and client) | 2.97 ms (2.53–3.27) | 1.42 ms (1.33–1.51) | −52 % |
| Allocated per request (server and client) | 244,666 B (237,277–288,402) | 237,051 B (214,604–239,059) | −3 % |

Reading the table:
- CPU per request halves and latency falls by about a third at the same concurrency.
- Allocation per request is **almost the same** (−3 %, inside the run-to-run range). The BenchmarkDotNet table shows Protobuf
  allocating 28–37 % less in the (de)serializer itself, but in the load test the allocations of Kestrel, `HttpClient` and the
  per-request pipeline are the same for both formats and dominate.
- Latency is high for both formats because 1,000 users and the server share one laptop and a connect storm opens 1,000
  connections inside the measured window.

---

## 1 Gbps Link Capacity

Downloads per second a 1 Gbps link (125,000,000 B/s) can carry for one 1,000-record page, ignoring TCP and HTTP overhead:

| Format | Payload | Downloads per second | Time to serve 1,000 users, one page each |
|--------|---------|----------------------|------------------------------------------|
| JSON | 228,170 B | 125,000,000 / 228,170 = **548** | 1.83 s |
| Protobuf | 67,979 B | 125,000,000 / 67,979 = **1,839** | 0.54 s |

Protobuf carries 3.36× more downloads on the same link. On this machine the CPU limit measured in the load test (JSON 2,326
req/s, Protobuf 3,471 req/s) is above the link limit for both formats, so on a 1 Gbps NIC the link would saturate first,
and the payload size decides the capacity. The load test itself ran on loopback, which has no NIC, so its throughput is not
a network figure.

---

## Lab Tool Baseline

Source: [`lab-tool.md`](results/lab-tool.md), the provided reference tool (net8.0, rolled forward to .NET 10), run unchanged.

| Records | Lab JSON (bytes) | Lab Protobuf (bytes) | Lab reduction | Our JSON (bytes) | Our Protobuf (bytes) | Our reduction |
|---------|------------------|----------------------|---------------|------------------|----------------------|---------------|
| 100 | 14,905 | 4,460 | 70.1 % | 22,725 | 6,708 | 70.5 % |
| 500 | 74,544 | 22,727 | 69.5 % | 115,348 | 35,304 | 69.4 % |
| 1,000 | 150,207 | 45,596 | 69.6 % | 228,170 | 67,979 | 70.2 % |

| Operation (1,000 records) | Lab JSON (ms) | Lab Protobuf (ms) | Our JSON (ms) | Our Protobuf (ms) |
|---------------------------|---------------|-------------------|---------------|-------------------|
| Serialize | 0.43 | 0.26 | 0.200 | 0.073 |
| Deserialize | 1.03 | 0.24 | 0.344 | 0.059 |

The **relative result agrees**: both tools show Protobuf about 70 % smaller (average 69.7 % lab, 70.0 % ours) and faster to
serialize and, most clearly, to deserialize. The **absolute numbers do not match, and should not**:
- **Different record.** The lab record has an int id, a short job name, one timestamp, a status string, a duration and an
  error message on every tenth row. Ours has a GUID run id, up to three timestamps, an enum status and a 40–200 character error
  on about 20 % of rows, so both of our payloads are larger per record (228 B and 68 B against 150 B and 46 B).
- **Different schema choices.** Ours uses `bytes` for GUIDs, an enum for the status, Unix milliseconds for times and `jobId` once per page.
  These keep our Protobuf small relative to our own JSON, but they do not shrink the JSON side, so the ratio stays near 3.3×.
- **Different library and options.** The lab uses protobuf-net and a hand-written conversion with plain `System.Text.Json`;
  we use Google.Protobuf generated code and the API's real JSON options (string enums, nulls written).
- **Different timing method.** The lab does 3 warm-up and 20 timed iterations per cell, which includes JIT time; ours runs a 500 ms
  warm-up and 1,000 iterations, and BenchmarkDotNet confirms those values.

---

## Conclusion

**Protobuf is the format for production downloads of the history; JSON stays as the default and debug format on the same route.**
A 1,000-record page is 67,979 B in Protobuf against 228,170 B in JSON (−70.2 %), so 1,000 concurrent downloaders need
68.0 MB instead of 228.2 MB per wave, and a 1 Gbps link carries 1,839 instead of 548 downloads per second (3.36×). In the
1,000-user load test Protobuf served 3,471 against 2,326 requests/s with p95 436 ms against 629 ms and half the CPU per request
(1.42 ms against 2.97 ms), with 0 errors for both formats. Caveats: loopback on one laptop on battery power, client and server
share the CPU, synthetic data, no compression; the details are in the [solution document](../../03-home-task-solution.md#6-measurement-method-and-caveats).
