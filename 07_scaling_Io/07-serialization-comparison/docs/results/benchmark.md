# JobScheduler benchmark: benchmark

- Date (UTC): 2026-12-15 15:00:20
- OS: macOS 27.2.1 (Arm64)
- CPU: Apple M3 Pro
- Logical cores: 11
- Runtime: .NET 10.0.2
- Configuration: Release

```

BenchmarkDotNet v0.15.8, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M3 Pro, 1 CPU, 11 logical and 11 physical cores
.NET SDK 10.0.102
  [Host]     : .NET 10.0.2 (10.0.2, 10.0.225.61305), Arm64 RyuJIT armv8.0-a
  DefaultJob : .NET 10.0.2 (10.0.2, 10.0.225.61305), Arm64 RyuJIT armv8.0-a


```
| Method              | Records | Mean       | Error     | StdDev    | Gen0    | Gen1    | Gen2    | Allocated |
|-------------------- |-------- |-----------:|----------:|----------:|--------:|--------:|--------:|----------:|
| **JsonSerialize**       | **100**     |  **13.630 μs** | **0.0390 μs** | **0.0304 μs** |  **3.9063** |       **-** |       **-** |  **32.01 KB** |
| ProtobufSerialize   | 100     |   7.801 μs | 0.1518 μs | 0.2363 μs |  2.8076 |  0.1526 |       - |  22.95 KB |
| JsonDeserialize     | 100     |  34.761 μs | 0.6944 μs | 1.3379 μs |  4.1504 |  0.1831 |       - |   34.2 KB |
| ProtobufDeserialize | 100     |   6.101 μs | 0.1148 μs | 0.2127 μs |  2.6550 |  0.1907 |       - |   21.7 KB |
| **JsonSerialize**       | **500**     |  **79.860 μs** | **0.4855 μs** | **0.4541 μs** | **35.6445** | **35.6445** | **35.6445** |    **160 KB** |
| ProtobufSerialize   | 500     |  38.312 μs | 0.7249 μs | 0.7445 μs | 13.7939 |  2.5024 |       - | 113.16 KB |
| JsonDeserialize     | 500     | 172.029 μs | 3.4059 μs | 4.4287 μs | 20.7520 |  3.9063 |       - | 170.07 KB |
| ProtobufDeserialize | 500     |  30.225 μs | 0.6044 μs | 1.6648 μs | 13.2446 |  3.2959 |       - | 108.67 KB |
| **JsonSerialize**       | **1000**    | **159.703 μs** | **0.3986 μs** | **0.3534 μs** | **71.2891** | **71.2891** | **71.2891** | **317.09 KB** |
| ProtobufSerialize   | 1000    |  79.298 μs | 1.1412 μs | 1.0116 μs | 27.2217 |  8.9111 |       - | 223.41 KB |
| JsonDeserialize     | 1000    | 332.653 μs | 0.9998 μs | 0.9352 μs | 40.5273 | 10.7422 |       - | 333.76 KB |
| ProtobufDeserialize | 1000    |  58.347 μs | 1.0418 μs | 1.5909 μs | 25.8789 |  9.2773 |       - | 211.41 KB |
