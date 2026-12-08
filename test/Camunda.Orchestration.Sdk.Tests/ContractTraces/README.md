# Camunda_Contract golden traces (vendored)

Copied unchanged from
https://github.com/camunda/orchestration-cluster-api-ada/tree/d9f9bb04f4169495fab79ff06b3e465b7def2b3b/spec
(every `spec/traces/*.json` and `spec/schema.json`): the eight machines `slots`,
`backpressure`, `lease`, `rpc_gate`, `retry`, `http_gate`, `settle` (the REST /
Falcon job-command settle lifecycle,
https://github.com/camunda/orchestration-cluster-api-ada/issues/62) and `handler`.

Do not edit the files by hand: they are generated from the SPARK-proved
`Camunda_Contract` package. To update, run
`bash scripts/sync-contract-traces.sh <ada-commit>`, which copies them from that
commit and rewrites the link above, then fix the kernel until replay passes.

`ContractTraceReplayTests.cs` replays every case against
`Camunda.Orchestration.Sdk.Contract` in `dotnet test`: it builds the state from
`initial`, applies each `event`, and asserts the exact `output` and next `state`.
