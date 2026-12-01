# Camunda_Contract golden traces (vendored)

Copied unchanged from
https://github.com/camunda/orchestration-cluster-api-ada/tree/ffcb5129e6e218172437d583b5a4e9eae2cbda5c/spec
(`spec/traces/*.json` and `spec/schema.json`), the `main` commit that merged
https://github.com/camunda/orchestration-cluster-api-ada/pull/26 (an
`http_gate` acquire returns its token, and every release event carries the
token's `counted` and `generation`).

Do not edit the files by hand: they are generated from the SPARK-proved
`Camunda_Contract` package. To update, run
`bash scripts/sync-contract-traces.sh <ada-commit>`, which copies them from that
commit and rewrites the link above, then fix the kernel until replay passes.

`ContractTraceReplayTests.cs` replays every case against
`Camunda.Orchestration.Sdk.Contract` in `dotnet test`: it builds the state from
`initial`, applies each `event`, and asserts the exact `output` and next `state`.
