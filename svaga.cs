using SPS.Abstractions;

namespace SPS.Student;


public sealed class svaga : ISystemPolicy
{
    // ======================================================================= параметры
    // Индексы видов запросов: Metadata = 0, Preview = 1, Generate = 2 (порядок enum RequestKind).
    private static readonly double[] PatienceMax = { 2.0, 4.0, 65.0 };   // чуть выше известных границ терпения (1.5 / 3 / 60 с)
    private const double BudgetSlack = 0.1;
    private const double SafePatience = 15.0;      // Generate гарантированно ждёт не меньше
    private const double PhiPatience = 60.0;       // предполагаемый максимум терпения Generate

    // кэш
    private const double RateTau = 10.0;
    private static readonly double[] JoinLimit = { 0.6, 1.5, 0.0 };
    private const double DeliveryMargin = 0.005;

    // здоровье
    private const double ApiFailRatio = 0.6;
    private const double ApiWindow = 2.0;
    private const double WorkerHeartbeatLimit = 1.6;
    private const double WorkerReprobe = 4.0;
    private const double JobHeartbeatLimit = 1.8;
    private const double DeadRetireAfter = 8.0;

    // ёмкость
    private const double LamTau = 15.0;
    private const double BacklogHorizon = 15.0;
    private const double HoldDown = 10.0;
    private const double QuietAfter = 8.0;
    private const int MinWorkers = 1;
    private const int MinApis = 1;
    private const double ZeroThreshold = 0.45;
    private const double IdleDown = 4.0;
    private const double Kappa = 2.0;               // запас по выгодности задания

    // RPC
    private const double Rho = 0.02;
    private const double Margin = 1.5;
    private const double Escalation = 1.5;
    private const double EtaMin = 0.02;
    private const double Eta0 = 0.4;
    private const double Warm = 30.0;
    private const double BoostRate = 0.25;
    private const double BoostStep = 0.12;
    private const double TokenRatio = 0.5;
    private const double TokenCap = 30.0;
    private static readonly double[] T0 = { 0.25, 0.6, 2.0 };
    private static readonly double[] TMin = { 0.04, 0.06, 0.15 };
    private static readonly double[] TMax = { 0.8, 1.6, 6.0 };
    private static readonly int[] MaxAttempts = { 4, 4, 12 };
    private static readonly double[] Life = { 1.4, 2.8, 50.0 };

    // ======================================================================= состояние
    private sealed class InstanceRecord
    {
        public EndpointMode Mode = EndpointMode.AllowTraffic;
        public double ModeSince;
        public double ReadySince;
        public double DeadSince = double.NaN;
        public double LastProbeOk = -1e9;
        public double Slow = 1.0;          // во сколько раз реально медленнее номинала (оценка)
        public int SlowCount;
        public bool IsDead => !double.IsNaN(DeadSince);
    }

    private readonly Dictionary<long, InstanceRecord> _records = new();
    private readonly Dictionary<string, double> _keyScore = new();
    private readonly Dictionary<string, double> _keyTime = new();
    private readonly double[] _ageMean = { 2.0, 5.0, 0.0 };
    private readonly double[] _ageMax = { 2.0, 5.0, 0.0 };
    private readonly double[] _revMean = { 0.05, 0.2, 0.0 };
    private readonly long[] _countTotal = new long[3];
    private readonly long[] _countSeen = new long[3];
    private readonly double[] _lambda = new double[3];
    private readonly Dictionary<long, AssignedInfo> _assigned = new();
    private readonly Dictionary<long, long> _lastEndpoint = new();
    private readonly Dictionary<long, double> _heartbeatTime = new();
    private readonly RpcRouter _rpc;

    private sealed class AssignedInfo
    {
        public long WorkerId;
        public double Estimate;
        public double Speed;
        public double Time;
    }

    private bool _hasArrival;
    private double _firstArrival;
    private double _lastArrival = -1e9;
    private double _workAcc;
    private double _lamWork;
    private double _lamLast;
    private double _workerPrice = 0.3;
    private double _lowSince = double.NaN;
    private double _idleSince = double.NaN;
    private long _jitterCounter;
    private int _hintKind = 1;

    public svaga()
    {
        _rpc = new RpcRouter(this);
    }

    public IRequestPolicy RpcPolicy => _rpc;

    // ======================================================================= вспомогательное
    private double Jitter()
    {
        _jitterCounter++;
        double v = _jitterCounter * 0.6180339887;
        return v - Math.Floor(v);
    }

    private InstanceRecord Record(long id)
    {
        if (!_records.TryGetValue(id, out var r))
        {
            r = new InstanceRecord();
            _records[id] = r;
        }
        return r;
    }

    private bool IsDead(long id) => _records.TryGetValue(id, out var r) && r.Mode == EndpointMode.Probe && r.IsDead;

    private bool IsDeadLong(long id, double now) => _records.TryGetValue(id, out var r)
        && r.Mode == EndpointMode.Probe && r.IsDead && now - r.DeadSince > DeadRetireAfter;

    // Вероятность, что клиент-Generate ещё ждёт через t секунд после поступления.
    private static double Survival(double t)
    {
        if (t <= SafePatience) return 1.0;
        return Math.Max(0.0, (PhiPatience - t) / (PhiPatience - SafePatience));
    }

    private bool Profitable(RequestInfo request)
        => (double)request.Revenue >= Kappa * _workerPrice * request.EstimatedWorkSeconds;

    private static int KindOfKey(string key) => key.StartsWith("Metadata", StringComparison.Ordinal) ? 0 : 1;

    private static EndpointDecision ToDecision(EndpointMode mode) => mode switch
    {
        EndpointMode.Probe => EndpointDecision.Probe(),
        EndpointMode.BlockTraffic => EndpointDecision.Block(),
        _ => EndpointDecision.Allow()
    };

    // ======================================================================= наблюдения
    public void Observe(SystemObservation observation)
    {
        double now = observation.Now.TotalSeconds;
        switch (observation.Kind)
        {
            case ObservationKind.SimulationStarted:
                if (observation.Settings != null) _workerPrice = (double)observation.Settings.Worker.PricePerSecond;
                break;
            case ObservationKind.WorkerHeartbeatReceived:
                if (observation.EndpointId is long hbId) _heartbeatTime[hbId] = now;
                break;
            case ObservationKind.InstanceReady:
                if (observation.EndpointId is long readyId) Record(readyId).ReadySince = now;
                break;
            case ObservationKind.JobCompleted:
                if (observation.JobId is long doneJob && _assigned.TryGetValue(doneJob, out var info))
                {
                    _assigned.Remove(doneJob);
                    if (observation.EndpointId == info.WorkerId)
                    {
                        double ideal = info.Estimate / info.Speed;
                        double ratio = (now - info.Time - 0.35) / Math.Max(0.3, ideal);
                        ratio = Math.Min(Math.Max(ratio, 0.4), 8.0);
                        var rec = Record(info.WorkerId);
                        rec.SlowCount++;
                        double alpha = Math.Max(0.25, 1.0 / rec.SlowCount);
                        rec.Slow += alpha * (ratio - rec.Slow);
                    }
                }
                break;
            case ObservationKind.JobRequeued:
                if (observation.JobId is long requeued) _assigned.Remove(requeued);
                break;
            case ObservationKind.RequestFailed:
            case ObservationKind.RequestSucceeded:
                if (observation.RequestId is long rid) _lastEndpoint.Remove(rid);
                break;
        }
    }

    // Вызывается ровно один раз на каждый запрос - используем как "хук прибытия" для статистики.
    public TimeSpan? GetProcessingBudget(RequestInfo request, Random random)
    {
        double now = request.CreatedAt.TotalSeconds;
        int kind = (int)request.Kind;
        _countTotal[kind]++;
        if (!_hasArrival) { _hasArrival = true; _firstArrival = now; }
        _lastArrival = now;
        if (request.Kind == RequestKind.Generate)
        {
            if (Profitable(request)) _workAcc += request.EstimatedWorkSeconds;
        }
        else
        {
            _ageMean[kind] += 0.02 * (request.MaxDataAge.TotalSeconds - _ageMean[kind]);
            _ageMax[kind] = Math.Max(_ageMax[kind], request.MaxDataAge.TotalSeconds);
            _revMean[kind] += 0.02 * ((double)request.Revenue - _revMean[kind]);
        }
        // Клиент точно ушёл после максимального терпения - дальше работа бессмысленна.
        return TimeSpan.FromSeconds(PatienceMax[kind] + BudgetSlack);
    }

    // ======================================================================= кэш
    private void TouchKey(string key, double now)
    {
        _keyScore.TryGetValue(key, out double score);
        double last = _keyTime.TryGetValue(key, out double t) ? t : now;
        score = score * Math.Exp(-(now - last) / RateTau) + 1.0;
        _keyScore[key] = score;
        _keyTime[key] = now;
    }

    private double KeyRate(string key, double now)
    {
        if (!_keyScore.TryGetValue(key, out double score)) return 0.0;
        return score * Math.Exp(-(now - _keyTime[key]) / RateTau) / RateTau;
    }

    // Ожидаемая выгода хранения записи: частота ключа * типичное допустимое устаревание * цена.
    private double EntryValue(string key, double now)
    {
        int k = KindOfKey(key);
        return KeyRate(key, now) * _ageMean[k] * _revMean[k];
    }

    public CacheReadDecision OnCacheRead(CacheReadContext context, Random random)
    {
        double now = context.Now.TotalSeconds;
        var request = context.Request;
        TouchKey(request.ResourceKey, now);

        var entry = context.Entry;
        if (entry != null && now + DeliveryMargin - entry.SourceObservedAt.TotalSeconds <= request.MaxDataAge.TotalSeconds)
            return CacheReadDecision.ServeCached();

        if (context.PendingFetches.Count > 0)
        {
            double limit = JoinLimit[(int)request.Kind];
            FetchInfo? best = null;
            foreach (var fetch in context.PendingFetches)
            {
                if (now - fetch.StartedAt.TotalSeconds > limit) continue;
                if (best == null || fetch.StartedAt < best.StartedAt) best = fetch;
            }
            if (best != null) return CacheReadDecision.JoinFetch(best.Id);
        }

        _hintKind = (int)request.Kind;   // сразу после этого движок вызовет RpcPolicy.GetTimeout
        return CacheReadDecision.StartFetch();
    }

    public CacheWriteDecision OnCacheFill(CacheFillContext context, Random random)
    {
        double now = context.Now.TotalSeconds;
        var value = context.Value;
        int kind = KindOfKey(value.Key);
        double ttl = Math.Min(Math.Max(_ageMax[kind], 0.25), 120.0);

        var others = new List<CacheEntryInfo>();
        long used = 0;
        foreach (var e in context.Entries)
        {
            if (e.Key == value.Key) continue;
            others.Add(e);
            used += e.SizeBytes;
        }
        long free = context.CapacityBytes - used;
        if (value.SizeBytes <= free) return CacheWriteDecision.Retain(TimeSpan.FromSeconds(ttl));

        long need = value.SizeBytes - free;
        var ordered = others.OrderBy(e => EntryValue(e.Key, now) / Math.Max(1, e.SizeBytes)).ToList();
        var victims = new List<string>();
        long freed = 0;
        double victimsValue = 0.0;
        foreach (var e in ordered)
        {
            if (freed >= need) break;
            victims.Add(e.Key);
            freed += e.SizeBytes;
            victimsValue += EntryValue(e.Key, now);
        }
        if (freed < need) return CacheWriteDecision.Skip();
        if (victimsValue < EntryValue(value.Key, now))
            return CacheWriteDecision.Retain(TimeSpan.FromSeconds(ttl), victims.ToArray());
        return CacheWriteDecision.Skip();
    }

    // ======================================================================= маршрутизация
    public EndpointSelectionDecision? SelectEndpoint(RoutingContext context, Random random)
    {
        if (context.Endpoints.Count == 0) return null;
        var request = context.Request;
        long previous = _lastEndpoint.TryGetValue(request.Id, out long p) ? p : -1;

        EndpointInfo? best = null;
        double bestScore = double.MaxValue;
        foreach (var e in context.Endpoints)
        {
            double capacity = Math.Max(0.1, e.Slots * e.Speed);
            double score = (e.OutstandingCalls + 1.0) / capacity;
            // при повторе стараемся уйти с сервера, где попытка не удалась
            if (context.Attempt > 1 && previous == e.Id && context.Endpoints.Count > 1) score += 100.0;
            if (best == null || score < bestScore - 1e-12 || (Math.Abs(score - bestScore) <= 1e-12 && e.Id < best.Id))
            {
                best = e;
                bestScore = score;
            }
        }
        if (best == null) return null;
        _lastEndpoint[request.Id] = best.Id;
        _hintKind = (int)request.Kind;   // сразу после этого движок вызовет RpcPolicy.GetTimeout
        return EndpointSelectionDecision.Assign(best.Id);
    }

    public EndpointDecision ReviewEndpoint(EndpointContext context, Random random)
    {
        double now = context.Now.TotalSeconds;
        var ep = context.Endpoint;
        var rec = Record(ep.Id);
        if (ep.State == InstanceState.Draining) return EndpointDecision.Allow();

        CallResultInfo? probe = null;
        foreach (var x in context.RecentResults)
            if (x.IsProbe && (probe == null || x.Time > probe.Time)) probe = x;

        if (ep.Role == InstanceRole.Api)
        {
            if (rec.Mode == EndpointMode.AllowTraffic)
            {
                int n = 0, fails = 0;
                foreach (var x in context.RecentResults)
                {
                    if (x.IsProbe || x.Time.TotalSeconds < now - ApiWindow || x.Outcome == RequestOutcome.Rejected) continue;
                    n++;
                    if (x.Outcome == RequestOutcome.Timeout || x.Outcome == RequestOutcome.Unavailable) fails++;
                }
                if (n >= 3 && fails >= ApiFailRatio * n) SetMode(rec, EndpointMode.Probe, now);
            }
            else if (probe != null && probe.Time.TotalSeconds >= rec.ModeSince)
            {
                if (probe.Outcome == RequestOutcome.Success)
                {
                    SetMode(rec, EndpointMode.AllowTraffic, now);
                    rec.DeadSince = double.NaN;
                }
                else if (double.IsNaN(rec.DeadSince)) rec.DeadSince = rec.ModeSince;
            }
        }
        else
        {
            double last = ep.LastHeartbeat.HasValue ? ep.LastHeartbeat.Value.TotalSeconds : rec.ReadySince;
            double heartbeatAge = now - Math.Max(last, rec.ReadySince);
            if (rec.Mode == EndpointMode.AllowTraffic)
            {
                if (heartbeatAge > WorkerHeartbeatLimit && now - rec.LastProbeOk > WorkerReprobe)
                    SetMode(rec, EndpointMode.Probe, now);
            }
            else if (probe != null && probe.Time.TotalSeconds >= rec.ModeSince)
            {
                if (probe.Outcome == RequestOutcome.Success)
                {
                    rec.LastProbeOk = now;
                    SetMode(rec, EndpointMode.AllowTraffic, now);
                    rec.DeadSince = double.NaN;
                }
                else if (double.IsNaN(rec.DeadSince)) rec.DeadSince = rec.ModeSince;
            }
        }
        return ToDecision(rec.Mode);
    }

    private static void SetMode(InstanceRecord rec, EndpointMode mode, double now)
    {
        if (rec.Mode == mode) return;
        rec.Mode = mode;
        rec.ModeSince = now;
    }

    // ======================================================================= задания
    private double EffectiveSpeed(EndpointInfo worker)
        => Math.Max(0.05, worker.Speed / Math.Max(1.0, Record(worker.Id).Slow));

    public JobAssignmentDecision? SelectJobAssignment(JobSchedulingContext context, Random random)
    {
        double now = context.Now.TotalSeconds;
        if (context.QueuedJobs.Count == 0 || context.AvailableWorkers.Count == 0) return null;

        // Самый быстрый свободный воркер получает лучшее задание.
        EndpointInfo fastest = context.AvailableWorkers[0];
        double fastestSpeed = EffectiveSpeed(fastest);
        foreach (var w in context.AvailableWorkers)
        {
            double sp = EffectiveSpeed(w);
            if (sp > fastestSpeed + 1e-12 || (Math.Abs(sp - fastestSpeed) <= 1e-12 && w.Id < fastest.Id))
            {
                fastest = w;
                fastestSpeed = sp;
            }
        }

        JobInfo? best = null;
        double bestIndex = -2.0;
        double bestSurvival = 0.0;
        foreach (var job in context.QueuedJobs)
        {
            var req = job.Request;
            double age = now - req.CreatedAt.TotalSeconds;
            double duration = req.EstimatedWorkSeconds / fastestSpeed;
            double survival = Survival(age + duration + 0.35);
            // ожидаемая выручка в секунду воркера; безнадёжные получают минимальный индекс
            double index = survival <= 0.0 ? -1.0 : (double)req.Revenue * survival / Math.Max(0.2, duration);
            if (index > bestIndex)
            {
                best = job;
                bestIndex = index;
                bestSurvival = survival;
            }
        }
        if (best == null) return null;
        if (bestSurvival <= 0.0) return JobAssignmentDecision.Reject(best.Id);
        double bestDuration = best.Request.EstimatedWorkSeconds / fastestSpeed;
        // даже при гарантированном успехе работа стоит дороже, чем платит клиент - не берём
        if ((double)best.Request.Revenue < 0.95 * _workerPrice * bestDuration)
            return JobAssignmentDecision.Reject(best.Id);

        _assigned[best.Id] = new AssignedInfo
        {
            WorkerId = fastest.Id,
            Estimate = best.Request.EstimatedWorkSeconds,
            Speed = fastest.Speed,
            Time = now
        };
        return JobAssignmentDecision.Assign(best.Id, fastest.Id);
    }

    public JobRecoveryDecision ReviewJob(JobRecoveryContext context, Random random)
    {
        double now = context.Now.TotalSeconds;
        var job = context.Job;
        if (!job.AssignedAt.HasValue || !job.WorkerId.HasValue) return JobRecoveryDecision.KeepWaiting();

        long workerId = job.WorkerId.Value;
        double sinceAssigned = now - job.AssignedAt.Value.TotalSeconds;
        var rec = Record(workerId);

        // воркер не отвечает на пробу - задание потеряно
        if (rec.IsDead && now - rec.DeadSince > 0.75 && rec.Mode == EndpointMode.Probe)
            return JobRecoveryDecision.RequeueAfter(TimeSpan.Zero);

        double lastJobBeat = job.LastHeartbeat.HasValue ? job.LastHeartbeat.Value.TotalSeconds : job.AssignedAt.Value.TotalSeconds;
        double jobBeatAge = now - lastJobBeat;
        bool workerBeating = _heartbeatTime.TryGetValue(workerId, out double hb) && hb > now - WorkerHeartbeatLimit;

        // heartbeat воркера идут, а этого задания в них нет - назначение потерялось по сети
        if (sinceAssigned > JobHeartbeatLimit && jobBeatAge > JobHeartbeatLimit && workerBeating)
            return JobRecoveryDecision.RequeueAfter(TimeSpan.Zero);

        // страховка: задание слишком долго не завершается
        double slow = Math.Max(1.0, rec.Slow);
        double cap = 3.0 * job.Request.EstimatedWorkSeconds * slow + 6.0;
        if (sinceAssigned > cap) return JobRecoveryDecision.RequeueAfter(TimeSpan.Zero);

        return JobRecoveryDecision.KeepWaiting();
    }

    // ======================================================================= ёмкость
    private void UpdateRates(double now)
    {
        double dt = now - _lamLast;
        if (dt <= 0 || !_hasArrival)
        {
            _lamLast = now;
            return;
        }
        double eff = Math.Min(LamTau, Math.Max(2.0, now - _firstArrival));
        double a = 1.0 - Math.Exp(-dt / eff);
        for (int k = 0; k < 3; k++)
        {
            long n = _countTotal[k] - _countSeen[k];
            _countSeen[k] = _countTotal[k];
            _lambda[k] += a * (n / dt - _lambda[k]);
        }
        _lamWork += a * (_workAcc / dt - _lamWork);
        _workAcc = 0.0;
        _lamLast = now;
    }

    private static void Fit(ref int apis, ref int workers, SystemSettings s)
    {
        apis = Math.Min(Math.Max(apis, 0), s.MaximumApis);
        workers = Math.Min(Math.Max(workers, 0), s.MaximumWorkers);
        while ((long)apis * s.Api.ComputeUnits + (long)workers * s.Worker.ComputeUnits > s.ComputeUnitLimit)
        {
            if (apis > 1) apis--;
            else if (workers > 0) workers--;
            else apis--;
            if (apis < 0) { apis = 0; break; }
        }
    }

    public CapacityPlan ReviewCapacity(CapacityContext context, Random random)
    {
        double now = context.Now.TotalSeconds;
        var s = context.Settings;

        var workers = new List<EndpointInfo>();
        var apis = new List<EndpointInfo>();
        foreach (var e in context.Instances)
        {
            if (e.State != InstanceState.Ready && e.State != InstanceState.Starting) continue;
            if (e.Role == InstanceRole.Worker) workers.Add(e); else apis.Add(e);
        }

        // Давно не отвечающие экземпляры выводим из эксплуатации (они всё равно оплачиваются).
        var retire = new List<long>();
        var retireSet = new HashSet<long>();
        foreach (var e in workers) if (IsDeadLong(e.Id, now)) { retire.Add(e.Id); retireSet.Add(e.Id); }
        foreach (var e in apis) if (IsDeadLong(e.Id, now)) { retire.Add(e.Id); retireSet.Add(e.Id); }

        var workersOk = workers.Where(e => !IsDead(e.Id)).ToList();
        var workersDeadKeep = workers.Where(e => IsDead(e.Id) && !retireSet.Contains(e.Id)).ToList();
        var apisDeadKeep = apis.Where(e => IsDead(e.Id) && !retireSet.Contains(e.Id)).ToList();

        bool quiet = _hasArrival && now - _lastArrival > QuietAfter;
        UpdateRates(now);

        // ---- сколько воркеров нужно
        double backlog = 0.0;
        foreach (var j in context.QueuedJobs)
        {
            double age = now - j.Request.CreatedAt.TotalSeconds;
            if (Survival(age + j.Request.EstimatedWorkSeconds) > 0.0 && Profitable(j.Request))
                backlog += j.Request.EstimatedWorkSeconds;
        }
        double speedSum = 0.0;
        int speedCount = 0;
        foreach (var e in workersOk)
        {
            if (e.State != InstanceState.Ready) continue;
            speedSum += Math.Max(0.3, e.Speed / Math.Max(1.0, Record(e.Id).Slow));
            speedCount++;
        }
        double avgSpeed = speedCount > 0 ? speedSum / speedCount : 1.0;

        double offered = (quiet ? 0.0 : _lamWork) / avgSpeed;       // сколько воркеров заняты в среднем
        double need = backlog / (avgSpeed * BacklogHorizon);
        if (offered > 0) need += offered;
        int target = need > 0 ? (int)Math.Ceiling(need - 0.15) : 0;
        if (target < 0) target = 0;

        int running = 0;
        foreach (var e in workersOk) running += e.AssignedJobs;
        bool queueEmpty = context.QueuedJobs.Count == 0;

        int minWorkers = MinWorkers;
        if (quiet && queueEmpty) minWorkers = 0;

        bool busyNow = running > 0 || !queueEmpty;
        if (busyNow) _idleSince = double.NaN;
        else if (double.IsNaN(_idleSince)) _idleSince = now;

        bool zeroMode = false;
        if (offered < ZeroThreshold && !double.IsNaN(_idleSince) && now - _idleSince >= IdleDown && workersOk.Count <= 1)
        {
            minWorkers = 0;
            zeroMode = true;
        }
        target = Math.Max(target, minWorkers);
        if (quiet && queueEmpty) target = running;

        // ---- осторожное снижение: не раньше чем через HoldDown секунд и по одному
        int currentOk = workersOk.Count;
        if (target < currentOk)
        {
            if (double.IsNaN(_lowSince)) _lowSince = now;
            if (now - _lowSince < HoldDown && !(quiet && queueEmpty) && !zeroMode) target = currentOk;
            else if (!quiet) target = Math.Max(target, currentOk - 1);
        }
        else
        {
            _lowSince = double.NaN;
        }

        // ---- API
        int wantApi = MinApis;
        double apiLoad = (_lambda[1] + _lambda[2]) * 0.02 / Math.Max(0.5, s.Api.Slots * 1.0);
        if (apiLoad > 0.3) wantApi = Math.Max(wantApi, (int)Math.Ceiling(apiLoad / 0.3));
        if (quiet && context.PendingCalls == 0) wantApi = 0;
        wantApi = Math.Min(wantApi, s.MaximumApis);

        // ---- замена нерабочих (они остаются в учёте, пока не будут выведены)
        int workerTarget = target + workersDeadKeep.Count;
        int apiTarget = wantApi + apisDeadKeep.Count;
        Fit(ref apiTarget, ref workerTarget, s);

        // ---- явно выводим лишние простаивающие (медленные первыми), чтобы не потерять работающие
        var ownedWorkers = workers.Where(e => !retireSet.Contains(e.Id)).ToList();
        var ownedApis = apis.Where(e => !retireSet.Contains(e.Id)).ToList();

        int surplusWorkers = ownedWorkers.Count - workerTarget;
        if (surplusWorkers > 0)
        {
            var deadKeepIds = new HashSet<long>(workersDeadKeep.Select(e => e.Id));
            var idle = ownedWorkers.Where(e => e.AssignedJobs == 0 && e.OutstandingCalls == 0)
                .OrderBy(e => deadKeepIds.Contains(e.Id) ? 0 : 1)
                .ThenBy(e => e.Speed / Math.Max(1.0, Record(e.Id).Slow))
                .ThenByDescending(e => e.Id)
                .ToList();
            foreach (var e in idle.Take(surplusWorkers)) retire.Add(e.Id);
            if (idle.Count < surplusWorkers) workerTarget = ownedWorkers.Count - idle.Count;
        }

        int surplusApis = ownedApis.Count - apiTarget;
        if (surplusApis > 0)
        {
            var deadKeepIds = new HashSet<long>(apisDeadKeep.Select(e => e.Id));
            var idle = ownedApis.Where(e => e.OutstandingCalls == 0)
                .OrderBy(e => deadKeepIds.Contains(e.Id) ? 0 : 1)
                .ThenBy(e => e.Speed)
                .ThenByDescending(e => e.Id)
                .ToList();
            foreach (var e in idle.Take(surplusApis)) retire.Add(e.Id);
            if (idle.Count < surplusApis) apiTarget = ownedApis.Count - idle.Count;
        }

        // Последний, обязательный зажим: движок бросает исключение при превышении лимитов.
        Fit(ref apiTarget, ref workerTarget, s);
        return new CapacityPlan(apiTarget, workerTarget, retire.Count > 0 ? retire : null);
    }

    // ======================================================================= RPC-политика (лаба 1)
    // Для каждого вида запроса свой "трекер квантиля": тайм-аут подстраивается так, чтобы доля
    // тайм-аутов первой попытки была около Rho. Повторы ограничены бюджетом токенов и временем жизни.
    private sealed class KindTracker
    {
        private readonly int _kind;
        private double _logTimeout;
        private long _count;
        private double _missRate;
        public double Tokens = TokenCap;

        public KindTracker(int kind)
        {
            _kind = kind;
            _logTimeout = Math.Log(T0[kind]);
        }

        public double Timeout(int attempt)
        {
            double t = Math.Exp(_logTimeout) * Margin * Math.Pow(Escalation, Math.Max(0, attempt - 1));
            return Math.Min(Math.Max(t, TMin[_kind]), TMax[_kind]);
        }

        public void UpdateFirstAttempt(bool success)
        {
            _count++;
            double step = Math.Max(EtaMin, Eta0 / (1.0 + _count / Warm * 3.0));
            double miss = success ? 0.0 : 1.0;
            _missRate += 0.1 * (miss - _missRate);
            if (_missRate > BoostRate) step = Math.Max(step, BoostStep);   // серия тайм-аутов - растём быстро
            _logTimeout += step * (miss - Rho);
            double lo = Math.Log(TMin[_kind] / Margin);
            double hi = Math.Log(TMax[_kind]);
            _logTimeout = Math.Min(Math.Max(_logTimeout, lo), hi);
        }
    }

    private sealed class RpcRouter : IRequestPolicy
    {
        private readonly svaga _owner;
        private readonly KindTracker[] _trackers = { new KindTracker(0), new KindTracker(1), new KindTracker(2) };
        private readonly Dictionary<long, int> _kindByRpc = new();
        private readonly Dictionary<long, double> _elapsedByRpc = new();

        public RpcRouter(svaga owner)
        {
            _owner = owner;
        }

        // RequestContext не содержит вида запроса. Но GetTimeout вызывается сразу после
        // SelectEndpoint (Preview/Generate) либо OnCacheRead (Metadata) для того же запроса,
        // поэтому вид запоминаем в _hintKind и привязываем к номеру RPC.
        public TimeSpan GetTimeout(RequestContext context, Random random)
        {
            if (context.Attempt == 1 || !_kindByRpc.ContainsKey(context.RequestId))
                _kindByRpc[context.RequestId] = _owner._hintKind;
            int kind = _kindByRpc[context.RequestId];
            double seconds = _trackers[kind].Timeout(context.Attempt);
            return TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond));
        }

        public RetryDecision OnResult(RequestObservation observation, Random random)
        {
            long id = observation.RequestId;
            int kind = _kindByRpc.TryGetValue(id, out int k) ? k : 1;
            var tracker = _trackers[kind];

            _elapsedByRpc.TryGetValue(id, out double total);
            total += observation.Elapsed.TotalSeconds;
            _elapsedByRpc[id] = total;

            bool success = observation.Outcome == RequestOutcome.Success;
            if (observation.Attempt == 1 && (success || observation.Outcome == RequestOutcome.Timeout))
                tracker.UpdateFirstAttempt(success);

            if (success)
            {
                tracker.Tokens = Math.Min(TokenCap, tracker.Tokens + TokenRatio);
                Forget(id);
                return RetryDecision.NoRetry();
            }

            if (observation.Attempt >= MaxAttempts[kind] || tracker.Tokens < 1.0 || total > Life[kind])
            {
                Forget(id);
                return RetryDecision.NoRetry();
            }

            tracker.Tokens -= 1.0;
            double delay = 0.0;
            if (observation.Outcome != RequestOutcome.Timeout)
                delay = 0.03 + 0.07 * Math.Min(3, observation.Attempt - 1) / 3.0 + 0.03 * _owner.Jitter();
            _elapsedByRpc[id] = total + delay;
            return RetryDecision.RetryAfter(TimeSpan.FromTicks((long)(delay * TimeSpan.TicksPerSecond)));
        }

        private void Forget(long id)
        {
            _kindByRpc.Remove(id);
            _elapsedByRpc.Remove(id);
        }
    }
}
