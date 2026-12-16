#### Data Storage and Transmission Format

1. **Comprehensive Serialization Formats:**
    - List the advantages and disadvantages of JSON, XML, CSV, Thrift, and Protocol Buffers.
    - For each format, identify scenarios in high-load systems where it would be the most appropriate choice.

JSON advantages are easy readability and excellent ecosystem support; disadvantages are parsing cost, versioning; best fit for user-facing APIs.
XML advantages are higher standards, better validation; disadvantages are even more parsing overhead, verbosity; best fit for legacy integrations.
CSV advantages are simple data exports; disadvantages are weak typing and poor nesting; best fit for tabular data export/import.
Thrift advantages is performance; disadvantage is lack of support; best fit for existing Thrift ecosystems.
Protobuf advantages is efficient binary data transfer; disadvntage is reduced readability and required tooling; best fit for internal services communication.

#### Network IO (HTTP/2)

1. **HTTP/2 Improvements:**
    - Explain the key improvements HTTP/2 offers over HTTP/1.1. How do these improvements enhance the performance of high-load systems?
    - What are the potential challenges when migrating from HTTP/1.1 to HTTP/2 in a high-load environment?

Key improvements of Http 2 are more efficient and structured parsing (binary framing layer), better connection reuse (multtiplexing), compression (HPACK), and so on.
Potential challenges when migrating are TLS requirement, support by proxies /load balancers / tools, debugging complexity.

2. **Efficient Network Communication:**
    - Discuss the benefits and trade-offs of using HTTP/2 multiplexing and server push features in high-load systems.
    - How does the binary framing layer in HTTP/2 contribute to network efficiency?

Multiplexing allows multiple request/response streams share one connection at the same time. For high-load system that means less connection overhead.
Server push is when a server proactively sends resources client might potentially need. For high-load system that might reduce the number of round-trips required.
Binary framing allows more efficient and structured parsing compared to text-based handling.

#### Storage IO (HDD, SSD, NVMe, RAID)

1. **Storage Performance Comparison:**
    - Compare and contrast the performance characteristics of HDD, SSD, NVMe, and different RAID configurations.
    - In a high-load system, what are the key factors to consider when choosing between NVMe, SSDs, and HDDs for data storage?

HDD has the highest latency weak random i/o, with only moderate sequential throughput. But its advantage is low cost
SSD has lower latency and stronger random i/o, with high sequential throughput. Its cost is medium
NVMe has very low latency, very strong random i/o, very high sequential throughput. But its disadvantage is high cost
When choosing storage device the following key factors should be considered: how often data is accessed, whether access is random or sequential, budget, and so on

2. **Scaling Storage Solutions:**
    - How can RAID configurations be used to scale storage performance and reliability in high-load systems?
    - Discuss the implications of storage IO bottlenecks in high-load systems and how they can be mitigated.

Different RAID configurations affect throughput, redundancy, usable capacity, rebuild risk, write behavior, and so on.
Storage matters because every network response starts with data that must be read from somewhere. In can be mitigated by choosing the right storage device, correct RAID configuration and so on.

#### Serialization and Compression

1. **Efficient Serialization:**
    - What are the performance considerations when choosing a serialization format (e.g., JSON, XML, Thrift, Protocol Buffers) for a high-load system?
    - Provide examples of how efficient serialization can reduce network latency and improve throughput in high-load systems.

Choosing a serialization format may seriously impact performance for a high-load system by using less CPU, transferring less data, making faster serialization / deserialization.
One example is the same data in JSON might be 100Kb, and the same data serialized into Protobuf might only be 50Kb or even less.

2. **Compression Techniques:**
    - How does data compression impact network IO and overall system performance in high-load environments?
    - Compare different compression algorithms (e.g., gzip, snappy, zlib) in terms of their compression ratios and performance impacts on serialization and deserialization processes.

Compression impact network IO and overall system performance by making it possible to transfer much less bytes for the same data.
gzip and zlib have good compression ratio and good speed, snappy has a lower to medium compression ratio, but its very fast.
