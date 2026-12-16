Lab tool (reference baseline, net8.0 project rolled forward to .NET 10 with DOTNET_ROLL_FORWARD=Major). Date (UTC): 2026-12-15 15:18:09; machine: Apple M3 Pro, 11 logical cores, macOS 27.2.1, .NET 10.0.2.

```
=== Serialization Format Comparison ===

| Format    | Records | Payload (bytes) | Serialize (ms) | Deserialize (ms) | Size Ratio |
|-----------|---------|-----------------|----------------|------------------|------------|
| JSON      |     100 |          14 905 |           0,04 |             0,11 | 1.0x (baseline) |
| Protobuf  |     100 |           4 460 |           0,03 |             0,02 | 3,3x larger JSON |

| JSON      |     500 |          74 544 |           0,20 |             0,60 | 1.0x (baseline) |
| Protobuf  |     500 |          22 727 |           0,13 |             0,11 | 3,3x larger JSON |

| JSON      |    1000 |         150 207 |           0,43 |             1,03 | 1.0x (baseline) |
| Protobuf  |    1000 |          45 596 |           0,26 |             0,24 | 3,3x larger JSON |


=== Analysis ===
JSON: Human-readable, universally supported, ~3-5x larger than binary formats
Protobuf: Binary, schema-required, ~3-5x smaller, faster to serialize/deserialize
For 1,000 concurrent downloaders: Protobuf reduces bandwidth by ~70%, lowers deserialization CPU by ~60%

To run full BenchmarkDotNet analysis: dotnet run --configuration Release -- --benchmark
```
