# JobScheduler benchmark: quick

- Date (UTC): 2026-12-15 14:54:41
- OS: macOS 27.2.1 (Arm64)
- CPU: Apple M3 Pro
- Logical cores: 11
- Runtime: .NET 10.0.2
- Configuration: Release

Warm-up at least 100 iterations and 500 ms, then 1000 timed iterations per cell (mean per call).

Serialize = mapper + serializer from the JobRunView list to bytes. Deserialize = bytes back to the format's object model.

| Format | Records | Payload (bytes) | Serialize (ms) | Deserialize (ms) | Size vs JSON |
| --- | --- | --- | --- | --- | --- |
| JSON | 100 | 22,725 | 0.020 | 0.046 | 1.00x |
| Protobuf | 100 | 6,708 | 0.007 | 0.006 | 0.30x |
| JSON | 500 | 115,348 | 0.083 | 0.183 | 1.00x |
| Protobuf | 500 | 35,304 | 0.037 | 0.030 | 0.31x |
| JSON | 1000 | 228,170 | 0.200 | 0.344 | 1.00x |
| Protobuf | 1000 | 67,979 | 0.073 | 0.059 | 0.30x |
