## Questions for the self-check

**1. Scaling Fundamentals**
- Q1.1: What is the difference between vertical and horizontal scaling? What are the trade-offs of each approach?

Vertical scaling is when you increase capabilities of a single machine by adding CPU, memory and etc.
Horizontal scaling is when you increas the number of servers, and distribute the load among them.
The main trade-off is that vertical scaling might become too expensive or even impossible to handle increasing traffic, at this point horizontal scaling should be chosen.
Horizontal scaling help you scale better, but at the same time adds operational complexity, for example coordination.

- Q1.2: What is load balancing, and why is it essential for horizontally scaled systems?

Load balancing is a strategy when you distribute the load between multiple servers. It is essential for horizontally scaled systems because only a carefully chosen load balancing strategy lets you utilize all the servers effectively.

- Q1.3: How does fault tolerance contribute to system reliability in distributed architectures?

Fault tolerance describes how the system behaves in case something goes wrong. It is a must to consider fault tolerance for reliability because things always fail.

**2. Batch and Stream Processing**
- Q2.1: What is batch processing, and what are typical use cases where batch processing is most appropriate?

Batch processing collects data over time and proccess it together. Typical use cases are: nightly reports, periodic cleanup jobs, aggregations, and etc.

- Q2.2: What is stream processing, and how does it differ from batch processing in terms of data handling and latency?

Stream processing on the other hand handle data continuously as it arrives. Compared to batch processing, it has lower latency, near real-time execution.

- Q2.3: When would you choose a hybrid processing architecture that combines both batch and stream processing?

It is useful to choose a hybrid approach when a system needs both fast reaction and possibly later correction. For example, process events immediately, and then run periodic batch reconciliation to catch delayed or missed items.

- Q2.4: What are the main challenges when implementing stream processing in high-load systems?

Main challenges of stream processing are: backpressure, ordering, duplicates, replay, observability, and etc.

**3. MapReduce and Distributed Processing**
- Q3.1: What is the MapReduce programming model, and how does it enable distributed data processing?

MapReduce is a model for processing large datasets across many machines. It enables distributed data processing by dividing a dataset and then distributing work to multiple machines.

- Q3.2: What are the Map and Reduce phases, and what happens in each phase?

MapReduce phases are Input split, Map, Group, Reduce. First data is divided across workers during input splits; then in the map phase workers emit intermediate key-value pairs; after that group combines different records with the same keys; finally reduce combines values for each key.

- Q3.3: What are some real-world applications that benefit from MapReduce?

Real-world applications of MapReduce are log aggregation, large-scale counting and grouping, bulk transformation, and etc.

**4. Messaging and Event-Driven Architecture**
- Q4.1: What is the role of a message broker in a distributed system?

Message broker not only stores messages for processing, but also provides routing, retries, coordination, and etc.

- Q4.2: What is the difference between the Publisher-Subscriber pattern and the Producer-Consumer pattern?

The main difference is that publisher-subscriber focuses on distributing events to many interested subscribers, while producer-consumer assumes a specific consumer.

- Q4.3: What is an event stream, and how is it used in event-driven architectures?

Event stream is an ordered flow of events. Event-driven architectures use event streams to publish events that consumers react to, instead of making a series of synchronous calls.

- Q4.4: What are the benefits of using event-driven architecture compared to synchronous request-response patterns?

The main benefit is that improves latency and scalability, because heavy work moves out of request-response path.

**5. Event Sourcing**
- Q5.1: What is event sourcing, and how does it differ from traditional state management?

Event sourcing is different from traditional state management in that it stores not the final state of the object, but all the mutations applied to it.

- Q5.2: What are the main benefits and challenges of implementing event sourcing?

Main benefits of event sourcing is an ability to rebuild state from events, thus it can be used for full audit trail and historical analysis.

- Q5.3: How do event sourcing and CQRS complement each other in distributed systems?

They complement each other nicely because in CQRS write and read models have different responsibilities. Therefore, write model can just be append-only, and read model can read from a snapshot.

*Note: CQRS pattern is covered in 'DB: Replication' module.*

**6. Advanced Patterns**
- Q6.1: Why is immutability important in event-driven systems, especially with respect to state management?

Immutability is usefult in event-driven systems because it supports safer retries, easier auditing, and clearer reasoning about changes over time.

**7. Caching and Performance**
- Q7.1: What are common distributed caching patterns (cache-aside, write-through, write-behind)?

Cache-aside - read from cache first; in case of a miss, load from database and store in cache
Write-through - write both to cache and database
Write-behind - writes go to cache only, and then cache persists changes to database asynchronously

- Q7.2: How does distributed caching help address scalability bottlenecks?

It helps to reduce repetead database reads, improves latency, protects backend systems on spike and so on.

- Q7.3: What factors should you consider when setting cache expiration (TTL) policies?

It is useful to consider factors like data volatility, freshness needs, backend pressure, cache size.

**8. Practical Application**
- Q8.1: For a job scheduling system, would you use batch processing, stream processing, or a hybrid approach for executing scheduled jobs? Justify your choice.

For a job scheduling system, I would choose a hybrid approach. Stream processing would start the jobs in a required time interval, and batch processing would reconcile failed or missed jobs.

- Q8.2: What events would you publish for the use case "Create a New Job"? Design a sample event schema.

For the use case "Create a New Job" I would publish a JobCreated event. Event schema would contain some event metadata, job id, job metadata, version, correlationId, and etc.

- Q8.3: How would you handle failure scenarios in an event-driven architecture (e.g., message broker downtime, consumer failures)?

In case of a consumer failure, message broker can for some time store messages until at least some of the consumers are restored. In case of a message broker downtime, we should use something like an outbox pattern to persist event in our database.

- Q8.4: If you need to process 1 million jobs scheduled for execution at the same time, what processing model and architecture would you choose?

In this case I would choose batch processing. As the jobs are to be processed at the same time, batch processing would be the best option here.
