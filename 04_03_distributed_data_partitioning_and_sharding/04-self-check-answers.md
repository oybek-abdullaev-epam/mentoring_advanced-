## Questions for the self-check

**1. Partitioning**  
- Q1.1: What is data partitioning and why is it important in distributed systems?

Partitioning is dividing data into smaller segments and placing those segments in separate logical or physical locations. It is important in distributed systems because as a system grows, one machine can no longer handle the size and load of the data, and thus data needs to be partitioned.

- Q1.2: How do horizontal and vertical partitioning differ in terms of data organization and use cases?

Horizontal partitioning splits rows. Each partition has the same schema, but different set of records. Its main use case is high-scale distribution, allowing many nodes to share the load for the same entity type.

Vertical partitioning splits columns. Meanining that each partition will store different set of columns for the same records.  Its main use case is when different parts of the data have different access patterns or security rules.

- Q1.3: Compare range-based and hash-based partitioning strategies. When would you choose one over the other?

Range-based partitioning is when records are assigned by value interval. Its main advantage is that it provides efficient range scans. But it can create hot partitions by unevenly spreading the records. So it should be used when the ranges partition the data evenly and when range queries are common, such as time-series dbs.

Hash-based partition is when records are assigned by hash value of their key. Its main advantage is that it distributes load more evenly. But range queries are harder and rebalancing is expensive. So it should be used in cases when we need to distribute data evenly and range queries are not common.

- Q1.4: What are the benefits of using a hybrid approach that combines partitioning with replication?

A hybrid approach is beneficical because partition allows to scale data size and workload, and replication helps to scale read workflow and availability. So in the hybrid approach you scale both reads and writes.

- Q1.5: In what ways can partitioning improve query performance and scalability?

Partitioning can improve performance by distributing write workload into multiple logical or physical units; and it can improve scalability by allowing to scale the system by adding more of those logical or physical units.

**2. Sharding**  
- Q2.1: How is sharding defined, and how does it relate to horizontal partitioning?

Sharding effectively is horizontal partitiong across multiple independent nodes, e.g. separate physical servers.

- Q2.2: What factors should you consider when deciding to shard a database?

The main factors to consider is that sharding adds operational complexity and might need different design decisions. For example a shard key needs to be chosen carefully in order to distribute data evenly, align with common queries, minimize cross-shard operations and so on. Also you would need additional monitoring, failure handling, routing and rebalancing plan and etc.

- Q2.3: What are the main alternatives to sharding for scaling a database, and when might these alternatives be preferable to implementing sharding?

There are multiple alternatives to sharding depending on where is the bottleneck. If we have a lof of repeated hot read then caching should be considered; if we have a high read load then replication should be considered; also we can consider vertical scaling or revisiting data model in case we need to scale write load.

- Q2.4: What is a "hot shard" problem, and what strategies can mitigate it?

A hot shard appears when one shard receives much more traffic and stores much more data then others. Main mitigation strategies are to choose a better shard key; isolate hot tenant or even split it into multiple shards by using composite keys or applying salting.

- Q2.5: How do secondary indexes affect the performance of partitioned databases?

For secondary indexes in a sharded system we need to decide if each shard only has a local secondary index or we maintain a separate global secondary index. In the first case performance might be affected because for a secondary key lookup we would have to do a cross-shard search. In the second case performance implication arises from the fact that we have to somehow keep the global secondary index in sync with the data.
