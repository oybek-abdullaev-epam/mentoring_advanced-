## Questions for the self-check

**1. Consistency Models**
- Q1.1: What are the trade-offs between strong and weak consistency in distributed systems?

The main tradeoff between strong and weak consistency is that strong consistency provides strong guarantees for the freshness of data, but increases latency; while weak consistency offers hard-to-predict freshness but cheaper to scale. So the tradeoff is which scenarios require strong consistency and which can live with weaker consistency levels.

- Q1.2: What is causal consistency, and how does it differ from eventual consistency?

Causal consistency ensures that events that have cause and effect relationship appear in the correct order, while concurrent events may still be delivered in any order. It is stronger than eventual consistency because the latter does not provide any guarantees on the ordering of events.

- Q1.3: Which consistency model ensures that any read returns the result of the most recent write across the system (i.e., no stale data)?

Strong consistency.

- Q1.4: Which consistency model provides only eventual convergence of replicas without guaranteeing immediacy of writes on reads?

Eventual consistency.

- Q1.5: What is the Read-Your-Writes (RYOW) session guarantee, and in what scenarios is it essential?

RYOW ensures that an author of the write always read fresh data updated by themselves. It is useful for cases when a user creates and updates some record and should see the changes immediately, without being confused by the stale data and thinking that the write actually failed.

**2. Linearizability and Serializability**  
- Q2.1: What is the difference between linearizability and serializability?

Serializability applies to group of transactional operations happening on a single node, and ensures that those transactions happen such that the outcome is equivalent to serial execution. Linearizability applies to a single operation but on multiple nodes, and ensures that the order of operations in different nodes is preserved.

**3. Consensus Algorithms**  
- Q3.1: What is consensus in distributed systems, and why is it important for high-load applications?

Consensus is how a group of nodes in distributed system agree on one value or one order of events. It is important for high-load applications because this is the only way we can reach linearizability with fault-tolerance for high-load applications.

- Q3.2: What are the main challenges in achieving consensus in a distributed system?

The main challenge is to implement the consensus algorithm correctly, because it is hard to learn and reason about.

- Q3.3: What is a quorum in distributed consensus, and why is the R+W>N formula important?

Quorum ensures that a majority of nodes accepted a write or agreed on a read. The formula is important because it guarantees that there will be at least one overlapping node in a set for each read that has previously accepted that write.

- Q3.4: What is the Raft consensus algorithm, and why was it developed as an alternative to Paxos?

There are a lot of similarities between Raft and Paxos, but in general Raft is considered to be simpler to learn, operate and reason about.

**4. Distributed Transactions**  
- Q4.1: What is a distributed transaction, and why do such transactions require special protocols?

Distributed transactions are transactions that require to update data in multiple services or databases. They require special protocols because if one step fails and another one succeeds in such transaction, the system might end up in an inconsistent state.

- Q4.2: How does the Two-Phase Commit (2PC) protocol work to achieve atomic commit across multiple nodes? What's the difference with Three-Phase Commit (3PC) protocol?

2PC achieves the atomicity by dividing the work into 2 steps: prepare and commit. During prepare step all the nodes run the operation locally, then lock the rows and reply with "can commit" or "abort". If all the nodes can commit, then coordinator sends a message to each node to actually perform the commit. 3PC is an enhancement over 2PC, which adds one more pre-commit step, and thus reduces the risk of a system hanging indefinetely in case of coordinator failure.

- Q4.3: What is the difference between Choreography-based and Orchestration-based Saga implementations?

In a Choreography-based saga services react to events of each other, without any single coordinator. In Orchestration-based Saga implementations such orchestrator exists and is called orchestrator.

- Q4.4: Why is Correlation ID a good practice in distributed transactions, and how does it help with debugging and tracing?  

Correlation ID is useful for tracking the flow of a single event across many different services in the logs.
