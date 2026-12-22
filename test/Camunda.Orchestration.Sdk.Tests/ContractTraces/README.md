# Camunda_Contract golden traces (vendored)

Copied unchanged from
https://github.com/camunda/orchestration-cluster-api-ada/tree/125f390820014c7b681b5f74013007faefdde4cc/spec
(every `spec/traces/*.json` and `spec/schema.json`): the machines `slots`,
`backpressure`, `lease`, `rpc_gate`, `retry`, `http_gate`, `settle` (the REST /
Falcon job-command settle lifecycle,
https://github.com/camunda/orchestration-cluster-api-ada/issues/62), `handler`,
`initiation` (initiating-call retry, routing and the opt-in admission limiter), `auth`,
`poll`, `falcon_link`, `transport_pool` and `defaults`. Every case is replayed; there is no
skip list.

Exception: `transport_pool.json` is taken from
https://github.com/camunda/orchestration-cluster-api-ada/tree/371e430410ed001c61f857a2ef39a5f9f2651c61/spec
for its `rejectionStep` cases (`Pool_Rejection_Step`,
https://github.com/camunda/orchestration-cluster-api-ada/issues/124). The other files stay at
the commit above until the activation backpressure revert of
https://github.com/camunda/orchestration-cluster-api-ada/pull/123 is adopted here.

Do not edit the files by hand: they are generated from the SPARK-proved
`Camunda_Contract` package. To update, run
`bash scripts/sync-contract-traces.sh <ada-commit>`, which copies them from that
commit and rewrites the link above, then fix the kernel until replay passes.

`ContractTraceReplayTests.cs` replays every case against
`Camunda.Orchestration.Sdk.Contract` in `dotnet test`: it builds the state from
`initial`, applies each `event`, and asserts the exact `output` and next `state`.
