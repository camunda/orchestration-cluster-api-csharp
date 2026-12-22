using System.Text.Json;
using System.Text.Json.Nodes;
using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// Replays the Camunda_Contract golden traces (vendored under <c>ContractTraces/</c>, see its
/// README) against the C# contract kernel. Each case builds the state from <c>initial</c>, then
/// for every step applies <c>event</c> and asserts the exact <c>output</c> and resulting
/// <c>state</c>. Every argument comes from the event: there is no side stack, and no argument is
/// inferred from an earlier step.
/// </summary>
public class ContractTraceReplayTests
{
    public static IEnumerable<object[]> Cases(string file)
    {
        var root = Load(file);
        foreach (var c in root["cases"]!.AsArray())
            yield return new object[] { c!["name"]!.GetValue<string>() };
    }

    public static IEnumerable<object[]> SlotCases() => Cases("slots");
    public static IEnumerable<object[]> BackpressureCases() => Cases("backpressure");
    public static IEnumerable<object[]> LeaseCases() => Cases("lease");
    public static IEnumerable<object[]> RpcGateCases() => Cases("rpc_gate");
    public static IEnumerable<object[]> RetryCases() => Cases("retry");
    public static IEnumerable<object[]> HttpGateCases() => Cases("http_gate");
    public static IEnumerable<object[]> SettleCases() => Cases("settle");
    public static IEnumerable<object[]> HandlerCases() => Cases("handler");

    public static IEnumerable<object[]> InitiationCases() => Cases("initiation");
    public static IEnumerable<object[]> AuthCases() => Cases("auth");
    public static IEnumerable<object[]> PollCases() => Cases("poll");
    public static IEnumerable<object[]> FalconLinkCases() => Cases("falcon_link");
    public static IEnumerable<object[]> TransportPoolCases() => Cases("transport_pool");
    public static IEnumerable<object[]> DefaultsCases() => Cases("defaults");

    [Theory]
    [MemberData(nameof(DefaultsCases))]
    public void Defaults(string name)
    {
        var c = Case("defaults", name);
        var key = Str(c, "key");
        var env = c["env"];
        var raw = env is null ? null : Str(env, "value");
        var expect = c["expect"]!;
        if (expect["error"]?.GetValue<bool>() == true)
        {
            Assert.Throws<ContractConfig.InvalidValueException>(() => ContractConfig.Resolve(key, raw));
            return;
        }
        var actual = JsonSerializer.SerializeToNode(ContractConfig.Resolve(key, raw));
        AssertJsonEqual(expect["value"]!, actual!, $"{name}: value");
    }

    [Fact]
    public void EveryTraceFileHasCasesAndNamesTheExpectedMachine()
    {
        var machines = new Dictionary<string, string>
        {
            ["slots"] = "slots",
            ["backpressure"] = "backpressure",
            ["lease"] = "lease",
            ["rpc_gate"] = "rpcGate",
            ["retry"] = "retry",
            ["http_gate"] = "httpGate",
            ["settle"] = "settle",
            ["handler"] = "handler",
            ["initiation"] = "initiation",
            ["auth"] = "auth",
            ["poll"] = "poll",
            ["falcon_link"] = "falconLink",
            ["transport_pool"] = "transportPool",
            ["defaults"] = "defaults",
        };
        foreach (var (file, machine) in machines)
        {
            var root = Load(file);
            Assert.Equal(machine, root["machine"]!.GetValue<string>());
            Assert.NotEmpty(root["cases"]!.AsArray());
        }

        // Every vendored trace file is replayed: a newly vendored machine fails here until it has a replay.
        var vendored = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "ContractTraces"), "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(f => f != "schema")
            .OrderBy(f => f, StringComparer.Ordinal);
        Assert.Equal(machines.Keys.OrderBy(f => f, StringComparer.Ordinal), vendored);
    }

    [Theory]
    [MemberData(nameof(SlotCases))]
    public void Slots(string name)
    {
        var c = Case("slots", name);
        var s = WorkerSlotState.Make(Long(c["initial"]!, "capacity"));
        Replay(c, ev =>
        {
            var output = new JsonObject();
            switch (Type(ev))
            {
                case "observe":
                    output["freeSlots"] = s.FreeSlots;
                    output["isDrained"] = s.IsDrained;
                    break;
                case "requestedBatchSize":
                    output["requestedBatchSize"] = s.RequestedBatchSize(Long(ev, "permitted"));
                    break;
                case "reserve":
                    output["taken"] = s.ReserveSlots(Long(ev, "count"));
                    break;
                case "release":
                    output["wakePoller"] = s.ReleaseSlots(Long(ev, "count"));
                    break;
                case "markStopped":
                    s.MarkStopped();
                    break;
                default:
                    throw Unknown(ev);
            }
            return (output, new JsonObject
            {
                ["capacity"] = s.Capacity,
                ["inFlight"] = s.InFlight,
                ["stopped"] = s.Stopped,
            });
        });
    }

    [Theory]
    [MemberData(nameof(BackpressureCases))]
    public void Backpressure(string name) => ReplayAimd("backpressure", name);

    [Theory]
    [MemberData(nameof(RpcGateCases))]
    public void RpcGate(string name) => ReplayAimd("rpc_gate", name);

    private static void ReplayAimd(string file, string name)
    {
        var c = Case(file, name);
        var init = c["initial"]!;
        var b = AimdState.Make(
            Long(init, "minLimit"), Long(init, "maxLimit"), Long(init, "recoveryWindow"),
            init["observeOnly"]?.GetValue<bool>() ?? false);
        Replay(c, ev =>
        {
            var output = new JsonObject();
            switch (Type(ev))
            {
                case "observe":
                    break;
                case "backpressure":
                    b.OnBackpressure();
                    break;
                case "healthy":
                    b.OnHealthy();
                    break;
                case "admits":
                    var rpc = ParseRpc(Str(ev, "rpc"));
                    output["usesBackpressureGate"] = Kernel.UsesBackpressureGate(rpc);
                    output["admitted"] = Kernel.AdmitsRpc(b, rpc, Long(ev, "outstanding"));
                    break;
                default:
                    throw Unknown(ev);
            }
            return (output, new JsonObject
            {
                ["minLimit"] = b.MinLimit,
                ["maxLimit"] = b.MaxLimit,
                ["currentLimit"] = b.CurrentLimit,
                ["healthyStreak"] = b.HealthyStreak,
                ["recoveryWindow"] = b.RecoveryWindow,
                ["observeOnly"] = b.ObserveOnly,
            });
        });
    }

    [Theory]
    [MemberData(nameof(LeaseCases))]
    public void Lease(string name)
    {
        var c = Case("lease", name);
        var lease = LeaseState.Held;
        Replay(c, ev =>
        {
            var output = new JsonObject();
            switch (Type(ev))
            {
                case "observe":
                    output["maySettle"] = Kernel.MaySettle(lease);
                    break;
                case "settle":
                    ParseRpc(Str(ev, "kind")); // complete / fail / throw: any of them settles
                    output["permitted"] = Kernel.Settle(ref lease);
                    break;
                case "expire":
                    Kernel.ExpireLease(ref lease);
                    break;
                default:
                    throw Unknown(ev);
            }
            return (output, new JsonObject { ["lease"] = LeaseName(lease) });
        });
    }

    [Theory]
    [MemberData(nameof(RetryCases))]
    public void Retry(string name)
    {
        var c = Case("retry", name);
        var init = c["initial"]!;
        Replay(c, ev =>
        {
            var output = new JsonObject();
            switch (Type(ev))
            {
                case "classifyStatus":
                    output["isRetryable"] = Kernel.IsRetryableStatus(Long(ev, "status"));
                    output["isBackpressure"] = Kernel.IsBackpressureStatus(Long(ev, "status"));
                    output["notApplied"] = Kernel.IsNotAppliedStatus(Long(ev, "status"));
                    output["outcomeUnknown"] = Kernel.IsOutcomeUnknownStatus(Long(ev, "status"));
                    break;
                case "classifyJobCommand":
                    output["retryable"] = Kernel.IsJobCommandRetryable(Long(ev, "status"), Bool(ev, "requestSent"));
                    output["outcomeUnknown"] = Kernel.IsJobCommandOutcomeUnknown(Long(ev, "status"), Bool(ev, "requestSent"));
                    break;
                case "retryDelay":
                    output["delayMs"] = Kernel.RetryDelayMs(Long(ev, "attempt"), Long(init, "baseMs"), Long(init, "maxDelayMs"));
                    break;
                case "step":
                    var d = Kernel.Step(
                        Str(init, "class") switch
                        {
                            "ordinary" => CallClass.Ordinary,
                            "jobCommand" => CallClass.Job,
                            var other => throw new InvalidOperationException($"unknown class {other}"),
                        },
                        Long(ev, "attempt"),
                        Long(ev, "status"),
                        Bool(ev, "requestSent"),
                        Long(init, "maxAttempts"),
                        Long(init, "baseMs"),
                        Long(init, "maxDelayMs"),
                        Str(ev, "command") switch
                        {
                            "complete" => RetryCommand.Complete,
                            "fail" => RetryCommand.Fail,
                            "throw" => RetryCommand.ThrowError,
                            var other => throw new InvalidOperationException($"unknown command {other}"),
                        },
                        Bool(ev, "fenced"),
                        Bool(ev, "sawUnknown"),
                        Bool(ev, "withinCutoff"),
                        ev["idempotent"]?.GetValue<bool>() ?? true,
                        ev["retryUnknownOutcome"]?.GetValue<bool>() ?? false);
                    output["action"] = d.Action switch
                    {
                        RetryAction.Done => "done",
                        RetryAction.Retry => "retry",
                        _ => "giveUp",
                    };
                    output["reason"] = d.Reason switch
                    {
                        GiveUpReason.None => "none",
                        GiveUpReason.Exhausted => "exhausted",
                        GiveUpReason.OutcomeUnknown => "outcomeUnknown",
                        GiveUpReason.NotFound => "notFound",
                        _ => "terminal",
                    };
                    output["delayMs"] = d.DelayMs;
                    output["nextAttempt"] = d.NextAttempt;
                    break;
                default:
                    throw Unknown(ev);
            }
            return (output, new JsonObject());
        });
    }

    [Theory]
    [MemberData(nameof(InitiationCases))]
    public void Initiation(string name)
    {
        var c = Case("initiation", name);
        var init = c["initial"]!;
        var limiter = Bool(init, "enabled")
            ? InitiationLimiterState.Make(Long(init, "cap"), ParseOverflow(Str(init, "overflow")), Long(init, "maxWaitMs"))
            : InitiationLimiterState.Disabled();
        // Initiating calls are ungated: they never touch the activation HTTP gate.
        var gate = HttpGateState.Make(false);
        Replay(c, ev =>
        {
            var output = new JsonObject();
            switch (Type(ev))
            {
                case "acquire":
                    output["admission"] = Camel(limiter.Acquire(Long(ev, "waitedMs")));
                    break;
                case "release":
                    limiter.Release();
                    break;
                case "step":
                    var d = Kernel.InitiationStep(
                        Long(ev, "attempt"), Long(ev, "status"), Bool(ev, "requestSent"),
                        Long(init, "maxAttempts"), Long(init, "baseMs"), Long(init, "maxDelayMs"),
                        sawUnknown: Bool(ev, "sawUnknown"),
                        idempotent: ev["idempotent"]?.GetValue<bool>() ?? false,
                        retryUnknownOutcome: Bool(ev, "retryUnknownOutcome"),
                        retryBackpressure: Bool(ev, "retryBackpressure"));
                    output["action"] = d.Action switch
                    {
                        RetryAction.Done => "done",
                        RetryAction.Retry => "retry",
                        _ => "giveUp",
                    };
                    output["reason"] = d.Reason switch
                    {
                        GiveUpReason.None => "none",
                        GiveUpReason.Exhausted => "exhausted",
                        GiveUpReason.OutcomeUnknown => "outcomeUnknown",
                        GiveUpReason.NotFound => "notFound",
                        _ => "terminal",
                    };
                    output["delayMs"] = d.DelayMs;
                    output["nextAttempt"] = d.NextAttempt;
                    break;
                case "outcome":
                    // Activation outcomes feed the activation gate; initiating outcomes go to the
                    // caller; exempt calls feed nothing.
                    var cls = ParseEnum<SignalClass>(Str(ev, "class"));
                    CallRouting.RouteOutcome(ref gate, cls, Long(ev, "status"), Long(ev, "nowMs"));
                    output["route"] = CallRouting.RouteOf(cls) switch
                    {
                        SignalRoute.ToHttpGate => "httpGate",
                        SignalRoute.ToCaller => "caller",
                        _ => "none",
                    };
                    break;
                default:
                    throw Unknown(ev);
            }
            return (output, new JsonObject
            {
                ["enabled"] = limiter.Enabled,
                ["cap"] = limiter.Cap,
                ["overflow"] = Camel(limiter.Overflow),
                ["maxWaitMs"] = limiter.MaxWaitMs,
                ["inFlight"] = limiter.InFlight,
                ["activationGate"] = new JsonObject
                {
                    ["unlimited"] = gate.Unlimited,
                    ["permitsMax"] = gate.ReportedPermitsMax,
                    ["inFlight"] = gate.InFlight,
                    ["severity"] = Severity(gate.Severity),
                    ["consecutive"] = gate.Consecutive,
                },
            });
        });
    }

    [Theory]
    [MemberData(nameof(AuthCases))]
    public void Auth(string name)
    {
        var c = Case("auth", name);
        var init = c["initial"]!;
        var a = AuthBackoffState.Make(Long(init, "baseMs"), Long(init, "capMs"), Long(init, "reminderMs"));
        Replay(c, ev =>
        {
            var o = a.Step(ParseEnum<AuthEvent>(Type(ev)), Long(ev, "nowMs"));
            return (new JsonObject
            {
                ["probeAllowed"] = o.ProbeAllowed,
                ["logRejected"] = o.LogRejected,
                ["logRecovered"] = o.LogRecovered,
                ["logReminder"] = o.LogReminder,
                ["waitMs"] = o.WaitMs,
            }, new JsonObject
            {
                ["isRejected"] = a.IsRejected,
                ["streak"] = a.Streak,
                ["windowMs"] = a.WindowMs,
                ["windowStartMs"] = a.WindowStartMs,
                ["probeTaken"] = a.ProbeTaken,
                ["lastLogMs"] = a.LastLogMs,
            });
        });
    }

    [Theory]
    [MemberData(nameof(PollCases))]
    public void Poll(string name)
    {
        var c = Case("poll", name);
        var init = c["initial"]!;
        var p = PollState.Make(Long(init, "pollIntervalMs"), Long(init, "errorBaseMs"), Long(init, "errorCapMs"));
        Replay(c, ev =>
        {
            var output = new JsonObject();
            PollOutput o;
            switch (Type(ev))
            {
                case "tick":
                    o = p.Step(PollEvent.Tick, elapsedMs: Long(ev, "elapsedMs"));
                    break;
                case "activateOk":
                    o = p.Step(PollEvent.ActivateOk, nJobs: Long(ev, "nJobs"));
                    break;
                case "activateError":
                    // The class is derived from the status and problem title, then checked against the trace.
                    var cls = PollState.Classify(Long(ev, "status"), ev["title"]?.GetValue<string>() == "RESOURCE_EXHAUSTED");
                    Assert.Equal(Str(ev, "class"), Camel(cls));
                    o = p.Step(PollEvent.ActivateError, errorClass: cls);
                    break;
                case "shouldRepoll":
                    var slots = WorkerSlotState.Make(Long(ev, "capacity"));
                    slots.ReserveSlots(Long(ev, "inFlight"));
                    if (Bool(ev, "stopped"))
                        slots.MarkStopped();
                    output["shouldRepoll"] = PollState.ShouldRepoll(slots);
                    return (output, PollJson(p));
                default:
                    throw Unknown(ev);
            }
            output["minMs"] = o.MinMs;
            output["maxMs"] = o.MaxMs;
            output["pacing"] = Camel(o.Pacing);
            output["ready"] = o.Ready;
            return (output, PollJson(p));
        });
    }

    private static JsonObject PollJson(PollState p) => new()
    {
        ["errorBaseMs"] = p.ErrorBaseMs,
        ["errorCapMs"] = p.ErrorCapMs,
        ["pollIntervalMs"] = p.PollIntervalMs,
        ["streak"] = p.Streak,
        ["backoffMs"] = p.BackoffMs,
        ["pacing"] = Camel(p.Pacing),
        ["waitMinMs"] = p.WaitMinMs,
        ["waitMaxMs"] = p.WaitMaxMs,
    };

    [Theory]
    [MemberData(nameof(FalconLinkCases))]
    public void FalconLink(string name)
    {
        var c = Case("falcon_link", name);
        var init = c["initial"]!;
        var l = FalconLinkState.Make(
            Long(init, "baseMs"), Long(init, "capMs"), Long(init, "maxFailures"),
            Long(init, "reprobeMs"), Long(init, "minUpMs"), Long(init, "nowMs"));
        Replay(c, ev =>
        {
            var output = new JsonObject();
            switch (Type(ev))
            {
                case "mapFrame":
                    var r = FalconLinkState.MapFrame(ParseEnum<FalconFrame>(Str(ev, "frame")), (int)Long(ev, "status"));
                    output["class"] = Camel(r.Class);
                    output["route"] = CallRouting.RouteOf(r.Class) switch
                    {
                        SignalRoute.ToHttpGate => "httpGate",
                        SignalRoute.ToCaller => "caller",
                        _ => "nowhere",
                    };
                    output["hasSettle"] = r.HasSettle;
                    output["settle"] = r.HasSettle ? Camel(r.Settle) : null;
                    output["fallback"] = r.Fallback;
                    output["status"] = r.Status;
                    output["loseLink"] = r.LoseLink;
                    break;
                case "settleOnLinkLoss":
                    var cmd = CommandSettle.Make(SettleTransport.Falcon, 5_000);
                    if (Str(ev, "commandPhase") == "sent")
                        cmd.Step(SettleEvent.Send);
                    else
                        Assert.Equal("pending", Str(ev, "commandPhase"));
                    var so = FalconLinkState.SettleOnLinkLoss(ref cmd);
                    output["phase"] = Camel(cmd.Phase);
                    output["transport"] = Camel(cmd.Transport);
                    output["releaseSlot"] = so.ReleaseSlot;
                    output["countCompleted"] = so.CountCompleted;
                    output["restResendSafe"] = FalconLinkState.RestResendSafe(
                        ParseEnum<SettlementKind>(Str(ev, "kind")), Bool(ev, "hasJobKey"));
                    break;
                default:
                    var o = l.Step(ParseEnum<LinkEvent>(Type(ev)), Long(ev, "nowMs"));
                    output["action"] = Camel(o.Action);
                    output["failInFlight"] = o.FailInFlight;
                    output["waitMinMs"] = o.WaitMinMs;
                    output["waitMaxMs"] = o.WaitMaxMs;
                    output["logGiveUp"] = o.LogGiveUp;
                    output["ignored"] = o.Ignored;
                    break;
            }
            return (output, new JsonObject
            {
                ["phase"] = Camel(l.Phase),
                ["supported"] = l.Supported,
                ["failures"] = l.Failures,
                ["backoffMs"] = l.BackoffMs,
                ["waitMinMs"] = l.WaitMinMs,
                ["waitMaxMs"] = l.WaitMaxMs,
                ["sinceMs"] = l.SinceMs,
                ["usesFalcon"] = l.UsesFalcon,
            });
        });
    }

    [Theory]
    [MemberData(nameof(TransportPoolCases))]
    public void TransportPool(string name)
    {
        var c = Case("transport_pool", name);
        var init = c["initial"]!;
        var overflow = ParseOverflow(Str(init, "overflow"));
        var p = Str(init, "sizing") switch
        {
            "fromCap" => TransportPoolState.Make(
                Long(init, "cap"), Long(init, "streamsPerConnection"), overflow, Long(init, "maxWaitMs")),
            "boundedToPool" => TransportPoolState.MakeBounded(
                Long(init, "connections"), Long(init, "streamsPerConnection"), Long(init, "cap"), overflow,
                Long(init, "maxWaitMs")),
            var other => throw new InvalidOperationException($"unknown sizing {other}"),
        };
        Replay(c, ev =>
        {
            var output = new JsonObject();
            switch (Type(ev))
            {
                case "acquire":
                    output["admission"] = Camel(p.Acquire(Long(ev, "waitedMs"), out var fresh));
                    output["newConnection"] = fresh;
                    break;
                case "release":
                    p.Release(Bool(ev, "onClosedConnection"));
                    break;
                case "connectionClosed":
                    p.ConnectionClosed(Long(ev, "callsOnConnection"));
                    break;
                case "timing":
                    var (queued, server) = TransportPoolState.SplitTiming(
                        Long(ev, "admittedAtMs"), Long(ev, "sentAtMs"), Long(ev, "respondedAtMs"));
                    output["queuedMs"] = queued;
                    output["serverMs"] = server;
                    break;
                case "rejectionStep":
                    var r = Kernel.PoolRejectionStep(
                        ParseEnum<PoolCallKind>(Str(ev, "kind")), Long(ev, "attempt"), Long(ev, "nowMs"),
                        Long(ev, "deadlineMs"), Long(ev, "baseMs"), Long(ev, "maxDelayMs"));
                    output["action"] = Camel(r.Action);
                    output["reason"] = Camel(r.Reason);
                    output["delayMs"] = r.DelayMs;
                    output["nextAttempt"] = r.NextAttempt;
                    break;
                default:
                    throw Unknown(ev);
            }
            return (output, new JsonObject
            {
                ["connections"] = p.Connections,
                ["streamsPerConnection"] = p.Streams,
                ["wireCapacity"] = p.WireCapacity,
                ["cap"] = p.Cap,
                ["overflow"] = Camel(p.Overflow),
                ["maxWaitMs"] = p.MaxWaitMs,
                ["inFlight"] = p.InFlight,
                ["openConnections"] = p.Open,
                ["lostConnections"] = p.Lost,
                ["orphanedCalls"] = p.Orphaned,
                ["idleStreams"] = p.IdleStreams,
                ["reconnects"] = p.Reconnects,
            });
        });
    }

    private static InitiationOverflow ParseOverflow(string s) => ParseEnum<InitiationOverflow>(s);

    private static string Camel<T>(T v)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(v.ToString());

    [Theory]
    [MemberData(nameof(HttpGateCases))]
    public void HttpGate(string name)
    {
        var c = Case("http_gate", name);
        var g = HttpGateState.Make(Bool(c["initial"]!, "observeOnly"));
        Replay(c, ev =>
        {
            var output = new JsonObject();
            switch (Type(ev))
            {
                case "observe":
                    output["unlimited"] = g.Unlimited;
                    output["permitsMax"] = g.ReportedPermitsMax;
                    output["inFlight"] = g.InFlight;
                    output["severity"] = Severity(g.Severity);
                    output["consecutive"] = g.Consecutive;
                    break;
                case "acquire":
                    var a = g.AcquirePermit();
                    output["acquired"] = a.Acquired;
                    output["token"] = TokenJson(a.Token);
                    break;
                case "release":
                    // The token exactly as the event gives it; never rebuilt from earlier steps.
                    var token = new PermitToken(Bool(ev, "counted"), (int)Long(ev, "generation"));
                    g.ReleasePermit(ref token);
                    output["token"] = TokenJson(token);
                    break;
                case "backpressure":
                    g.OnHttpBackpressure(Long(ev, "nowMs"));
                    break;
                case "healthy":
                    g.OnHttpHealthy(Long(ev, "nowMs"));
                    break;
                case "floorBackoff":
                    var (minMs, maxMs) = g.FloorBackoff();
                    output["atFloor"] = g.AtFloor;
                    output["minMs"] = minMs;
                    output["maxMs"] = maxMs;
                    break;
                default:
                    throw Unknown(ev);
            }
            return (output, new JsonObject
            {
                ["observeOnly"] = g.ObserveOnly,
                ["unlimited"] = g.Unlimited,
                ["permitsMax"] = g.PermitsMax,
                ["inFlight"] = g.InFlight,
                ["carried"] = g.Carried,
                ["floor"] = g.Floor,
                ["bootstrap"] = g.Bootstrap,
                ["severity"] = Severity(g.Severity),
                ["consecutive"] = g.Consecutive,
                ["lastEventMs"] = g.LastEventMs,
                ["lastRecoverMs"] = g.LastRecoverMs,
                ["healthySinceMs"] = g.HealthySinceMs,
                ["hasHealthySince"] = g.HasHealthySince,
                ["generation"] = g.Generation,
                ["windowBackpressure"] = g.WindowBackpressure,
                ["windowHealthy"] = g.WindowHealthy,
                ["lastOutcomeMs"] = g.LastOutcomeMs,
                ["hasLastOutcome"] = g.HasLastOutcome,
            });
        });
    }

    [Theory]
    [MemberData(nameof(SettleCases))]
    public void Settle(string name)
    {
        var c = Case("settle", name);
        var init = c["initial"]!;
        var cmd = CommandSettle.Make(ParseTransport(Str(init, "transport")), Long(init, "ackTimeoutMs"));
        Replay(c, ev =>
        {
            var o = cmd.Step(ParseSettleEvent(Str(ev, "type")), ev["elapsedMs"]?.GetValue<long>() ?? 0);
            return (new JsonObject
            {
                ["releaseSlot"] = o.ReleaseSlot,
                ["countCompleted"] = o.CountCompleted,
                ["ignored"] = o.Ignored,
                ["countsAsCompleted"] = cmd.CountsAsCompleted,
                ["mayReleaseSlot"] = cmd.MayReleaseSlot,
                ["maySend"] = cmd.MaySend,
                ["mayRetry"] = cmd.MayRetry,
            }, new JsonObject
            {
                ["phase"] = JsonNamingPolicy.CamelCase.ConvertName(cmd.Phase.ToString()),
                ["transport"] = JsonNamingPolicy.CamelCase.ConvertName(cmd.Transport.ToString()),
                ["attempted"] = cmd.Attempted,
                ["released"] = cmd.Released,
                ["completed"] = cmd.Completed,
            });
        });
    }

    [Theory]
    [MemberData(nameof(HandlerCases))]
    public void Handler(string name)
    {
        var c = Case("handler", name);
        Replay(c, ev =>
        {
            if (Type(ev) != "decide")
                throw Unknown(ev);
            var d = HandlerKernel.Decide(
                ParseEnum<HandlerOutcome>(Str(ev, "outcome")),
                ParseEnum<SettlementKind>(Str(ev, "kind")),
                Bool(ev, "ledgerTerminal"),
                Long(ev, "jobRetries"),
                Long(ev, "askedRetries"));
            return (new JsonObject
            {
                ["command"] = JsonNamingPolicy.CamelCase.ConvertName(d.Command.ToString()),
                ["retries"] = d.Retries,
                ["reason"] = JsonNamingPolicy.CamelCase.ConvertName(d.Reason.ToString()),
                ["suppressed"] = JsonNamingPolicy.CamelCase.ConvertName(d.Suppressed.ToString()),
            }, new JsonObject());
        });
    }

    private static SettleTransport ParseTransport(string s) => ParseEnum<SettleTransport>(s);

    private static SettleEvent ParseSettleEvent(string s) => ParseEnum<SettleEvent>(s);

    // Trace values are the camelCase of the enum member names; parse strictly (no numbers, exact case).
    private static T ParseEnum<T>(string s)
        where T : struct, Enum =>
        Enum.GetValues<T>().SingleOrDefault(v => JsonNamingPolicy.CamelCase.ConvertName(v.ToString()) == s) is var v
            && JsonNamingPolicy.CamelCase.ConvertName(v.ToString()) == s
            ? v
            : throw new InvalidOperationException($"unknown {typeof(T).Name} {s}");

    // ---- replay plumbing ----

    private static void Replay(JsonNode c, Func<JsonNode, (JsonObject Output, JsonObject State)> apply)
    {
        var name = c["name"]!.GetValue<string>();
        var i = 0;
        foreach (var step in c["steps"]!.AsArray())
        {
            var ev = step!["event"]!;
            var (output, state) = apply(ev);
            AssertJsonEqual(step["output"]!, output, $"{name} step {i} ({ev.ToJsonString()}) output");
            AssertJsonEqual(step["state"]!, state, $"{name} step {i} ({ev.ToJsonString()}) state");
            i++;
        }
        Assert.True(i > 0, $"{name} has no steps");
    }

    private static void AssertJsonEqual(JsonNode expected, JsonNode actual, string where)
    {
        // Compare as canonical JSON: same keys, same values, nothing extra on either side.
        var e = Canonical(expected);
        var a = Canonical(actual);
        Assert.True(e == a, $"{where}\n  expected: {e}\n  actual:   {a}");
    }

    private static string Canonical(JsonNode? node)
    {
        if (node is null)
            return "null";
        if (node is JsonObject o)
            return "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canonical(p.Value))) + "}";
        if (node is JsonArray arr)
            return "[" + string.Join(",", arr.Select(n => Canonical(n))) + "]";
        var v = node.AsValue();
        return v.GetValueKind() == JsonValueKind.Number
            ? decimal.Parse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : v.ToJsonString();
    }

    private static readonly Dictionary<string, JsonNode> Files = new();

    private static JsonNode Load(string file)
    {
        lock (Files)
        {
            if (!Files.TryGetValue(file, out var root))
            {
                var path = Path.Combine(AppContext.BaseDirectory, "ContractTraces", file + ".json");
                root = JsonNode.Parse(File.ReadAllText(path))!;
                Files[file] = root;
            }
            return root;
        }
    }

    private static JsonNode Case(string file, string name) =>
        Load(file)["cases"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!;

    private static string Type(JsonNode ev) => Str(ev, "type");
    private static string Str(JsonNode n, string key) => n[key]?.GetValue<string>() ?? throw Missing(n, key);
    private static bool Bool(JsonNode n, string key) => n[key]?.GetValue<bool>() ?? throw Missing(n, key);
    private static long Long(JsonNode n, string key) => n[key]?.GetValue<long>() ?? throw Missing(n, key);

    private static InvalidOperationException Missing(JsonNode n, string key) =>
        new($"trace node {n.ToJsonString()} has no '{key}'");

    private static InvalidOperationException Unknown(JsonNode ev) =>
        new($"unknown event {ev.ToJsonString()}");

    private static RpcKind ParseRpc(string s) => s switch
    {
        "activate" => RpcKind.Activate,
        "complete" => RpcKind.Complete,
        "fail" => RpcKind.Fail,
        "throw" => RpcKind.ThrowError,
        _ => throw new InvalidOperationException($"unknown rpc {s}"),
    };

    private static string LeaseName(LeaseState l) => l switch
    {
        LeaseState.None => "none",
        LeaseState.Held => "held",
        LeaseState.Lost => "lost",
        _ => "settled",
    };

    private static string Severity(GateSeverity s) => s switch
    {
        GateSeverity.Healthy => "healthy",
        GateSeverity.Soft => "soft",
        _ => "severe",
    };

    private static JsonObject TokenJson(PermitToken t) => new()
    {
        ["counted"] = t.Counted,
        ["generation"] = t.Generation,
    };
}
