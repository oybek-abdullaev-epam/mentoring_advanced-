# JobScheduler benchmark: load (3 runs)

Three consecutive runs of `load --users 1000 --requests-per-user 5 --take 1000`, same machine, about 5 s apart. Each run is the tool's unedited output under its own heading.

Conditions: laptop on battery power, VS Code and other apps open (not an idle machine).

OS setting: `kern.ipc.somaxconn` raised from the macOS default 128 to 2048 (`sudo sysctl -w kern.ipc.somaxconn=2048`, resets on reboot). A first attempt with the default 128 gave JSON "Connection reset by peer" errors in 2 of 3 runs (39 and 8 of 5,000 requests) and none for Protobuf: 1,000 connections opened at the same instant overflowed the capped listen backlog. Those runs are replaced by the three below. No tool code was changed.

## Run 1

- Date (UTC): 2026-12-15 15:19:23
- OS: macOS 27.2.1 (Arm64)
- CPU: Apple M3 Pro
- Logical cores: 11
- Runtime: .NET 10.0.2
- Configuration: Release

1,000 concurrent users x 5 sequential downloads of take=1000, full body read, formats run one after another. Warm-up: 50 requests.

| Format | Requests | Errors | Wall (s) | Req/s | p50 (ms) | p95 (ms) | p99 (ms) | Max (ms) | Received (MB) | MB/s | Server+client alloc B/req | CPU ms/req |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| JSON | 5,000 | 0 | 2.05 | 2,445 | 418.0 | 535.4 | 584.8 | 609.2 | 1,140.8 | 557.9 | 288,402 | 2.529 |
| Protobuf | 5,000 | 0 | 1.47 | 3,397 | 243.0 | 487.6 | 506.7 | 510.8 | 339.9 | 230.9 | 239,059 | 1.330 |

Notes: client and server share one process, so allocation and CPU include the client. Loopback has no NIC: throughput is CPU-bound on this machine, bandwidth limits must be derived from the byte counts. New connections are opened inside the measured window.

## Run 2

- Date (UTC): 2026-12-15 15:19:32
- OS: macOS 27.2.1 (Arm64)
- CPU: Apple M3 Pro
- Logical cores: 11
- Runtime: .NET 10.0.2
- Configuration: Release

1,000 concurrent users x 5 sequential downloads of take=1000, full body read, formats run one after another. Warm-up: 50 requests.

| Format | Requests | Errors | Wall (s) | Req/s | p50 (ms) | p95 (ms) | p99 (ms) | Max (ms) | Received (MB) | MB/s | Server+client alloc B/req | CPU ms/req |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| JSON | 5,000 | 0 | 2.15 | 2,326 | 400.0 | 628.7 | 651.0 | 664.4 | 1,140.8 | 530.8 | 244,666 | 3.268 |
| Protobuf | 5,000 | 0 | 1.44 | 3,471 | 257.5 | 435.5 | 442.7 | 490.6 | 339.9 | 235.9 | 214,604 | 1.510 |

Notes: client and server share one process, so allocation and CPU include the client. Loopback has no NIC: throughput is CPU-bound on this machine, bandwidth limits must be derived from the byte counts. New connections are opened inside the measured window.

## Run 3

- Date (UTC): 2026-12-15 15:19:42
- OS: macOS 27.2.1 (Arm64)
- CPU: Apple M3 Pro
- Logical cores: 11
- Runtime: .NET 10.0.2
- Configuration: Release

1,000 concurrent users x 5 sequential downloads of take=1000, full body read, formats run one after another. Warm-up: 50 requests.

| Format | Requests | Errors | Wall (s) | Req/s | p50 (ms) | p95 (ms) | p99 (ms) | Max (ms) | Received (MB) | MB/s | Server+client alloc B/req | CPU ms/req |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| JSON | 5,000 | 0 | 2.20 | 2,271 | 431.6 | 716.6 | 742.3 | 906.6 | 1,140.8 | 518.2 | 237,277 | 2.968 |
| Protobuf | 5,000 | 0 | 1.43 | 3,490 | 272.9 | 409.1 | 430.5 | 431.6 | 339.9 | 237.2 | 237,051 | 1.418 |

Notes: client and server share one process, so allocation and CPU include the client. Loopback has no NIC: throughput is CPU-bound on this machine, bandwidth limits must be derived from the byte counts. New connections are opened inside the measured window.

