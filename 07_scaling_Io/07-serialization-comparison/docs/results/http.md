# JobScheduler benchmark: http

- Date (UTC): 2026-12-15 14:54:41
- OS: macOS 27.2.1 (Arm64)
- CPU: Apple M3 Pro
- Logical cores: 11
- Runtime: .NET 10.0.2
- Configuration: Release

Real API on Kestrel loopback, fake IRunService, no response compression, one request per cell.

| Format | Take | Status | Content-Type | Content-Length | Body bytes read | Size vs JSON |
| --- | --- | --- | --- | --- | --- | --- |
| JSON | 100 | 200 | application/json | n/a (chunked) | 22,725 | 1.00x |
| Protobuf | 100 | 200 | application/x-protobuf | 6,708 | 6,708 | 0.30x |
| JSON | 500 | 200 | application/json | n/a (chunked) | 115,348 | 1.00x |
| Protobuf | 500 | 200 | application/x-protobuf | 35,304 | 35,304 | 0.31x |
| JSON | 1000 | 200 | application/json | n/a (chunked) | 228,170 | 1.00x |
| Protobuf | 1000 | 200 | application/x-protobuf | 67,979 | 67,979 | 0.30x |
