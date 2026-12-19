# Camunda_Contract golden traces (vendored)

Copied unchanged from
https://github.com/camunda/orchestration-cluster-api-ada/tree/125f390820014c7b681b5f74013007faefdde4cc/spec
(every `spec/traces/*.json`, `spec/schema.json` and `spec/decisions.json`, tag v11.0.0-alpha.25): the machines `slots`,
`backpressure`, `lease`, `rpc_gate`, `retry`, `http_gate`, `settle` (the REST /
Falcon job-command settle lifecycle,
https://github.com/camunda/orchestration-cluster-api-ada/issues/62), `handler`,
`initiation` (initiating-call retry, routing and the opt-in admission limiter), `auth`,
`poll`, `falcon_link`, `transport_pool` and `defaults`. Every case is replayed; there is no
skip list.

Do not edit the files by hand: they are generated from the SPARK-proved
`Camunda_Contract` package. To update, run
`bash scripts/sync-contract-traces.sh <ada-commit>`, which copies them from that
commit and rewrites the link above, then fix the kernel until replay passes.

`ContractTraceReplayTests.cs` replays every case against
`Camunda.Orchestration.Sdk.Contract` in `dotnet test`: it builds the state from
`initial`, applies each `event`, and asserts the exact `output` and next `state`.
