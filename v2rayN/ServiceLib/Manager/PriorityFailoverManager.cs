namespace ServiceLib.Manager;

/// <summary>
/// Application-managed priority failover for WinterVPN custom Xray configs.
/// The stored profile is never modified: only the runtime config is transformed.
/// </summary>
public sealed class PriorityFailoverManager
{
    private static readonly Lazy<PriorityFailoverManager> _instance = new(() => new());
    public static PriorityFailoverManager Instance => _instance.Value;

    private readonly object _sync = new();
    private CancellationTokenSource? _monitorCts;
    private State? _state;
    private int? _pendingPreviousIndex;
    private DateTimeOffset _nextRecoveryCheck = DateTimeOffset.MaxValue;
    private TimeSpan _recoveryInterval;

    private sealed class State
    {
        public required string ProfileKey { get; init; }
        public required PriorityPlan Plan { get; init; }
        public required Dictionary<string, int> ProbePorts { get; init; }
        public required PriorityFailoverItem Settings { get; init; }
        public int ActiveIndex { get; set; }
        public bool NeedsInitialSelection { get; set; }
    }

    public string? CurrentRoute
    {
        get
        {
            lock (_sync)
            {
                return _state is { } state ? state.Plan.Routes[state.ActiveIndex] : null;
            }
        }
    }

    public string PrepareRuntimeConfig(string profileKey, string content, Config config)
    {
        JsonObject? source = null;
        try
        {
            source = JsonNode.Parse(content) as JsonObject;
        }
        catch (JsonException ex)
        {
            Logging.SaveLog(nameof(PriorityFailoverManager), ex);
        }

        if (!config.PriorityFailoverItem.Enabled || source is null)
        {
            Reset();
            return content;
        }

        var plan = PriorityFailoverConfig.Detect(source);
        if (plan is null)
        {
            Reset();
            return content;
        }
        plan = plan with
        {
            ProbeUrl = plan.ProbeUrl.IsNotEmpty()
                ? plan.ProbeUrl
                : config.SpeedTestItem.SpeedPingTestUrl,
        };

        State snapshot;
        lock (_sync)
        {
            var sameProfile = _state?.ProfileKey == profileKey
                              && _state.Plan.Routes.SequenceEqual(plan.Routes);
            snapshot = new State
            {
                ProfileKey = profileKey,
                Plan = plan,
                ProbePorts = sameProfile
                    ? _state!.ProbePorts
                    : AllocateProbePorts(source, plan.Routes),
                Settings = config.PriorityFailoverItem.CopyValidated(),
                ActiveIndex = sameProfile
                    ? Math.Clamp(_state!.ActiveIndex, 0, plan.Routes.Count - 1)
                    : 0,
                NeedsInitialSelection = sameProfile ? _state!.NeedsInitialSelection : true,
            };
            _state = snapshot;
            if (!sameProfile)
            {
                _pendingPreviousIndex = null;
                ScheduleRecoveryLocked(snapshot);
            }
        }

        return PriorityFailoverConfig.Activate(source, plan, snapshot.ActiveIndex, snapshot.ProbePorts)
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public void StartMonitor(Func<Task> reloadCore)
    {
        StopMonitor(clearState: false);
        State? snapshot;
        CancellationToken token;
        lock (_sync)
        {
            snapshot = _state;
            if (snapshot is null)
            {
                return;
            }
            _monitorCts = new CancellationTokenSource();
            token = _monitorCts.Token;
        }

        Logging.SaveLog($"Smart priority active: {snapshot.Plan.Routes.Count} routes, current={snapshot.Plan.Routes[snapshot.ActiveIndex]}, probe={snapshot.Plan.ProbeUrl}");
        _ = Task.Run(() => MonitorAsync(snapshot, reloadCore, token), token);
    }

    public void StopMonitor(bool clearState)
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _monitorCts;
            _monitorCts = null;
            if (clearState)
            {
                _state = null;
                _pendingPreviousIndex = null;
                _nextRecoveryCheck = DateTimeOffset.MaxValue;
            }
        }
        cts?.Cancel();
        cts?.Dispose();
    }

    public void CommitPendingSwitch()
    {
        lock (_sync)
        {
            _pendingPreviousIndex = null;
        }
    }

    public void RollbackPendingSwitch()
    {
        lock (_sync)
        {
            if (_pendingPreviousIndex is not { } previous || _state is not { } state)
            {
                return;
            }
            state.ActiveIndex = previous;
            _pendingPreviousIndex = null;
            ScheduleRecoveryLocked(state);
        }
    }

    private void Reset()
    {
        StopMonitor(clearState: true);
    }

    private async Task MonitorAsync(State initialState, Func<Task> reloadCore, CancellationToken token)
    {
        try
        {
            if (initialState.NeedsInitialSelection)
            {
                var previousIndex = initialState.ActiveIndex;
                var selected = await ProbeRoutesInParallel(initialState, Enumerable.Range(0, initialState.Plan.Routes.Count), token);
                lock (_sync)
                {
                    if (ReferenceEquals(_state, initialState))
                    {
                        initialState.NeedsInitialSelection = false;
                    }
                }
                if (selected is { } initialIndex
                    && initialIndex != previousIndex
                    && TrySwitch(initialState, previousIndex, initialIndex))
                {
                    Logging.SaveLog($"Smart priority initial selection: {initialState.Plan.Routes[previousIndex]} -> {initialState.Plan.Routes[initialIndex]}");
                    await reloadCore();
                    return;
                }
            }

            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(initialState.Settings.ActiveProbeIntervalSeconds), token);
                State? current;
                lock (_sync)
                {
                    current = _state;
                }
                if (current is null || !ReferenceEquals(current, initialState))
                {
                    return;
                }

                var activeIndex = current.ActiveIndex;
                if (IsRecoveryDue(current))
                {
                    var activeTier = current.Plan.TierIndexForRoute(activeIndex);
                    var betterCandidates = Enumerable.Range(0, current.Plan.Routes.Count)
                        .Where(index => current.Plan.TierIndexForRoute(index) < activeTier);
                    var better = await ProbeRoutesInParallel(current, betterCandidates, token);
                    if (better is { } betterIndex && TrySwitch(current, activeIndex, betterIndex))
                    {
                        Logging.SaveLog($"Smart priority recovery: {current.Plan.Routes[activeIndex]} -> {current.Plan.Routes[betterIndex]}");
                        await reloadCore();
                        return;
                    }
                    PostponeRecoveryCheck(current);
                }

                var activeTag = current.Plan.Routes[activeIndex];
                if (await ProbeRoute(current, activeTag, token) is not null)
                {
                    continue;
                }

                Logging.SaveLog($"Smart priority probe failed: {activeTag}");
                var candidates = Enumerable.Range(0, current.Plan.Routes.Count).Where(index => index != activeIndex);
                var replacement = await ProbeRoutesInParallel(current, candidates, token);
                if (replacement is not { } replacementIndex)
                {
                    Logging.SaveLog("Smart priority failover: no working route; retrying on the next active interval");
                    continue;
                }
                if (TrySwitch(current, activeIndex, replacementIndex))
                {
                    Logging.SaveLog($"Smart priority failover: {activeTag} -> {current.Plan.Routes[replacementIndex]}");
                    await reloadCore();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logging.SaveLog("Smart priority monitor failed", ex);
        }
    }

    private async Task<int?> ProbeRoutesInParallel(State state, IEnumerable<int> candidates, CancellationToken token)
    {
        var tasks = candidates.Select(async index =>
        {
            var latency = await ProbeRoute(state, state.Plan.Routes[index], token);
            return (Index: index, Latency: latency);
        });
        var results = await Task.WhenAll(tasks);
        return PriorityFailoverConfig.ChooseBestRoute(
            state.Plan,
            results.Where(result => result.Latency is not null)
                .ToDictionary(result => result.Index, result => result.Latency!.Value));
    }

    private static async Task<long?> ProbeRoute(State state, string routeTag, CancellationToken token)
    {
        if (!state.ProbePorts.TryGetValue(routeTag, out var port))
        {
            return null;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(state.Settings.ProbeTimeoutSeconds));
            using var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy($"http://{Global.Loopback}:{port}"),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(state.Settings.ProbeTimeoutSeconds),
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(state.Settings.ProbeTimeoutSeconds),
            };
            using var request = new HttpRequestMessage(HttpMethod.Get, state.Plan.ProbeUrl);
            request.Headers.ConnectionClose = true;
            var timer = Stopwatch.StartNew();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            timer.Stop();
            return response.IsSuccessStatusCode ? timer.ElapsedMilliseconds : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private bool TrySwitch(State state, int expectedIndex, int replacement)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_state, state) || state.ActiveIndex != expectedIndex)
            {
                return false;
            }
            _pendingPreviousIndex = expectedIndex;
            state.ActiveIndex = replacement;
            ScheduleRecoveryLocked(state);
            return true;
        }
    }

    private bool IsRecoveryDue(State state)
    {
        lock (_sync)
        {
            return state.Plan.TierIndexForRoute(state.ActiveIndex) > 0
                   && DateTimeOffset.UtcNow >= _nextRecoveryCheck;
        }
    }

    private void ScheduleRecoveryLocked(State state)
    {
        _recoveryInterval = TimeSpan.FromSeconds(state.Settings.RecoveryInitialIntervalSeconds);
        _nextRecoveryCheck = state.Plan.TierIndexForRoute(state.ActiveIndex) > 0
            ? DateTimeOffset.UtcNow + _recoveryInterval
            : DateTimeOffset.MaxValue;
    }

    private void PostponeRecoveryCheck(State state)
    {
        lock (_sync)
        {
            var doubled = TimeSpan.FromTicks(_recoveryInterval.Ticks * 2);
            var maximum = TimeSpan.FromSeconds(state.Settings.RecoveryMaxIntervalSeconds);
            _recoveryInterval = doubled <= maximum ? doubled : maximum;
            _nextRecoveryCheck = DateTimeOffset.UtcNow + _recoveryInterval;
        }
    }

    private static Dictionary<string, int> AllocateProbePorts(JsonObject source, IEnumerable<string> routes)
    {
        var used = new HashSet<int>();
        if (source["inbounds"] is JsonArray inbounds)
        {
            foreach (var inbound in inbounds.OfType<JsonObject>())
            {
                if (inbound["port"] is JsonValue portValue
                    && portValue.GetValueKind() == JsonValueKind.Number
                    && portValue.TryGetValue<int>(out var port))
                {
                    used.Add(port);
                }
            }
        }

        var result = new Dictionary<string, int>();
        foreach (var route in routes)
        {
            int port;
            do
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
            } while (!used.Add(port));
            result[route] = port;
        }
        return result;
    }
}

public sealed record PriorityTier(int Priority, IReadOnlyList<string> Routes);

public sealed record PriorityPlan(
    string RootBalancerTag,
    IReadOnlyList<string> BalancerTags,
    IReadOnlyList<PriorityTier> Tiers,
    string? ProbeUrl)
{
    public IReadOnlyList<string> Routes { get; } = Tiers.SelectMany(tier => tier.Routes).ToList();

    public int TierIndexForRoute(int routeIndex)
    {
        var route = Routes[routeIndex];
        return Tiers.ToList().FindIndex(tier => tier.Routes.Contains(route));
    }
}

public static class PriorityFailoverConfig
{
    private static readonly Regex RoutePriorityPattern = new(@"^route-p(\d+)(?:-|$)", RegexOptions.Compiled);

    public static PriorityPlan? Detect(JsonObject source)
    {
        if (source["burstObservatory"] is not JsonObject burst
            || source["routing"] is not JsonObject routing
            || routing["rules"] is not JsonArray rules
            || routing["balancers"] is not JsonArray balancers
            || source["outbounds"] is not JsonArray outbounds)
        {
            return null;
        }

        var probeUrl = burst["pingConfig"]?["destination"]?.GetValue<string>();
        if (!Uri.TryCreate(probeUrl, UriKind.Absolute, out var probeUri)
            || (probeUri.Scheme != Uri.UriSchemeHttp && probeUri.Scheme != Uri.UriSchemeHttps))
        {
            probeUrl = null;
        }

        var rootBalancerTag = rules.OfType<JsonObject>()
            .FirstOrDefault(rule => GetStrings(rule["inboundTag"]).Contains("auto-proxy-in"))?["balancerTag"]?.GetValue<string>();
        if (rootBalancerTag.IsNullOrEmpty())
        {
            return null;
        }

        var balancerByTag = balancers.OfType<JsonObject>()
            .Where(item => item["tag"] is not null)
            .ToDictionary(item => item["tag"]!.GetValue<string>(), item => item);
        var outboundByTag = outbounds.OfType<JsonObject>()
            .Where(item => item["tag"] is not null)
            .ToDictionary(item => item["tag"]!.GetValue<string>(), item => item);
        var routes = new List<string>();
        var visited = new HashSet<string>();
        var balancerTags = new List<string>();
        string? currentBalancerTag = rootBalancerTag;

        while (currentBalancerTag is not null && visited.Add(currentBalancerTag))
        {
            if (!balancerByTag.TryGetValue(currentBalancerTag, out var balancer))
            {
                return null;
            }
            balancerTags.Add(currentBalancerTag);
            var selectors = GetStrings(balancer["selector"]);
            if (selectors.Count == 0
                || selectors.Distinct().Count() != selectors.Count
                || selectors.Any(route => GetPriority(route) is null || !outboundByTag.ContainsKey(route) || routes.Contains(route)))
            {
                return null;
            }
            routes.AddRange(selectors);

            var fallback = balancer["fallbackTag"]?.GetValue<string>();
            if (fallback.IsNullOrEmpty() || routes.Contains(fallback) || fallback!.StartsWith("route-p", StringComparison.Ordinal))
            {
                break;
            }
            if (!outboundByTag.TryGetValue(fallback, out var loopback)
                || loopback["protocol"]?.GetValue<string>() != "loopback")
            {
                return null;
            }
            var inboundTag = loopback["settings"]?["inboundTag"]?.GetValue<string>();
            currentBalancerTag = rules.OfType<JsonObject>()
                .FirstOrDefault(rule => GetStrings(rule["inboundTag"]).Contains(inboundTag ?? string.Empty))?["balancerTag"]?.GetValue<string>();
        }

        if (routes.Count < 2 || visited.Count != balancerByTag.Count)
        {
            return null;
        }

        var tiers = routes.GroupBy(route => GetPriority(route)!.Value)
            .OrderBy(group => group.Key)
            .Select(group => new PriorityTier(group.Key, group.ToList()))
            .ToList();
        return new PriorityPlan(rootBalancerTag!, balancerTags, tiers, probeUrl);
    }

    public static int? ChooseBestRoute(PriorityPlan plan, IReadOnlyDictionary<int, long> latencyByRoute)
    {
        if (latencyByRoute.Count == 0)
        {
            return null;
        }
        var bestTier = latencyByRoute.Keys.Min(plan.TierIndexForRoute);
        return latencyByRoute
            .Where(item => plan.TierIndexForRoute(item.Key) == bestTier)
            .OrderBy(item => item.Value)
            .ThenBy(item => item.Key)
            .Select(item => (int?)item.Key)
            .FirstOrDefault();
    }

    public static JsonObject Activate(JsonObject source, PriorityPlan plan, int activeIndex, IReadOnlyDictionary<string, int> probePorts)
    {
        var result = source.DeepClone().AsObject();
        var routing = result["routing"]!.AsObject();
        var balancers = routing["balancers"]!.AsArray();
        foreach (var balancer in balancers.OfType<JsonObject>()
                     .Where(item => plan.BalancerTags.Contains(item["tag"]?.GetValue<string>() ?? string.Empty)))
        {
            if (balancer["tag"]?.GetValue<string>() == plan.RootBalancerTag)
            {
                balancer["selector"] = new JsonArray(plan.Routes[activeIndex]);
            }
            balancer.Remove("fallbackTag");
            balancer["strategy"] = new JsonObject { ["type"] = "random" };
        }
        result.Remove("burstObservatory");
        result.Remove("observatory");

        var inbounds = result["inbounds"] as JsonArray ?? new JsonArray();
        result["inbounds"] = inbounds;
        var originalRules = routing["rules"]?.AsArray();
        var runtimeRules = new JsonArray();
        for (var index = 0; index < plan.Routes.Count; index++)
        {
            var route = plan.Routes[index];
            if (!probePorts.TryGetValue(route, out var port))
            {
                continue;
            }
            var inboundTag = $"priority-probe-in-{index}";
            inbounds.Add(new JsonObject
            {
                ["listen"] = Global.Loopback,
                ["port"] = port,
                ["protocol"] = "http",
                ["tag"] = inboundTag,
                ["settings"] = new JsonObject { ["userLevel"] = 0 },
            });
            runtimeRules.Add(new JsonObject
            {
                ["type"] = "field",
                ["inboundTag"] = new JsonArray(inboundTag),
                ["network"] = "tcp",
                ["outboundTag"] = route,
            });
        }
        if (originalRules is not null)
        {
            foreach (var rule in originalRules)
            {
                runtimeRules.Add(rule?.DeepClone());
            }
        }
        routing["rules"] = runtimeRules;
        return result;
    }

    private static int? GetPriority(string route)
    {
        var match = RoutePriorityPattern.Match(route);
        return match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : null;
    }

    private static List<string> GetStrings(JsonNode? node) => node is JsonArray array
        ? array.Select(item => item?.GetValue<string>()).Where(item => item is not null).Cast<string>().ToList()
        : [];
}
