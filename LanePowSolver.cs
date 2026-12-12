using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DC.Compute;

/// <summary>Какой движок SHA-256 использовать.</summary>
public enum HashEngine
{
    /// <summary>Один раз измерить оба движка на этой машине и выбрать более быстрый.</summary>
    Auto,
    /// <summary>Штатный SHA256.HashData (может использовать SHA-NI).</summary>
    Scalar,
    /// <summary>Векторное ядро <see cref="LaneSha256"/> (несколько nonce за одно сжатие).</summary>
    Simd,
}

/// <summary>
/// Решатель Proof-of-Work с динамическим планированием и SIMD-хешированием.
///
/// Отличия от базового <see cref="PowSolver"/>:
///  * работа нарезана не на 100 задач, а на "плитки" по 10 000 nonce. Плитка — единица работы,
///    которую воркер забирает из общего динамического пула, поэтому медленные задачи не создают
///    "хвост" из простаивающих воркеров;
///  * воркеры берут задачу с наименьшим числом выданных плиток, а не фиксированную долю задач,
///    как это делает Parallel.For с диапазонным разбиением;
///  * SHA-256 считается сразу для 8 (AVX2) nonce в векторном ядре; при старте ядро проходит
///    самотест, а на машинах с SHA-NI движок выбирается по результатам короткого замера;
///  * отмена проверяется внутри плитки (каждые ~128 хешей), поэтому Cancel срабатывает быстро;
///  * телеметрия получает назначения крупными "отрезками", а не на каждый хеш.
/// </summary>
public sealed class LanePowSolver : IPowSolver
{
    public const int TaskCount = 100;
    public const int MaximumDifficultyBits = 24;
    public const int MaximumWorkers = 100;

    /// <summary>Сколько плиток воркер обрабатывает за одно назначение (для телеметрии/балансировки).</summary>
    private const int TilesPerStretch = 16;

    private const int TileSize = LaneSha256.TileSize;

    private readonly HashEngine _engine;

    public LanePowSolver(HashEngine engine = HashEngine.Auto) => _engine = engine;

    /// <summary>Название движка, который выберет режим Auto на этой машине (для отчёта/бенчмарка).</summary>
    public static string DescribeAutoEngine()
        => !LaneSha256.IsReady ? "scalar SHA256.HashData (SIMD недоступен)"
            : AutoPrefersSimd.Value ? LaneSha256.Description
            : "scalar SHA256.HashData";

    public Task<PowResult> SolveAsync(string seed, int difficultyBits, int workerCount,
        IProgress<PowProgress>? progress, CancellationToken cancellationToken, PowTelemetry? telemetry = null)
    {
        if (seed is null || seed.Length != 6 || seed.Any(character => character is < '0' or > '9'))
            throw new ArgumentException("The seed must contain exactly six decimal digits (0–9).", nameof(seed));
        if (difficultyBits is < 1 or > MaximumDifficultyBits)
            throw new ArgumentOutOfRangeException(nameof(difficultyBits), "Difficulty must be between 1 and 24 bits.");
        if (workerCount is < 1 or > MaximumWorkers)
            throw new ArgumentOutOfRangeException(nameof(workerCount), "Worker count must be between 1 and 100.");

        return Task.Run(() => RunCore(seed, difficultyBits, workerCount, progress, cancellationToken, telemetry),
            cancellationToken);
    }

    private PowResult RunCore(string seed, int difficultyBits, int workerCount,
        IProgress<PowProgress>? progress, CancellationToken cancellationToken, PowTelemetry? telemetry)
    {
        // Самотест SIMD и выбор движка выполняются до запуска секундомера: они не входят во время решения.
        bool useSimd = _engine switch
        {
            HashEngine.Simd => LaneSha256.IsReady,
            HashEngine.Scalar => false,
            _ => LaneSha256.IsReady && AutoPrefersSimd.Value,
        };

        var prefixes = new byte[TaskCount][];
        for (int task = 0; task < TaskCount; task++)
            prefixes[task] = Encoding.UTF8.GetBytes(FormattableString.Invariant($"BSU-POW-1|{seed}|{task}|"));

        uint mask = difficultyBits >= 32 ? 0u : 0xFFFFFFFFu << (32 - difficultyBits);
        var state = new RunState(prefixes, mask, useSimd, progress, telemetry, cancellationToken);

        var elapsed = Stopwatch.StartNew();
        telemetry?.Start();
        try
        {
            var workers = new Task[workerCount];
            for (int index = 0; index < workerCount; index++)
            {
                int workerIndex = index;
                workers[index] = Task.Factory.StartNew(
                    () => WorkerLoop(state, workerIndex),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            Task.WaitAll(workers);
            cancellationToken.ThrowIfCancellationRequested();
            elapsed.Stop();

            var solutions = new PowSolution[TaskCount];
            for (int task = 0; task < TaskCount; task++)
                solutions[task] = state.Results[task]
                    ?? throw new InvalidOperationException($"Task {task} was not solved.");
            return new PowResult(Array.AsReadOnly(solutions), elapsed.Elapsed,
                Volatile.Read(ref state.Completed), workerCount, Interlocked.Read(ref state.TotalHashes));
        }
        finally
        {
            telemetry?.Finish();
        }
    }

    private static void WorkerLoop(RunState state, int workerIndex)
    {
        int stretch = 0;
        while (!state.Cancellation.IsCancellationRequested
               && Volatile.Read(ref state.Completed) < TaskCount)
        {
            int task = PickTask(state, workerIndex * 7 + stretch * 13);
            if (task < 0) return;

            int lane = state.Telemetry?.BeginWork(task) ?? -1;
            long stretchHashes = 0;
            try
            {
                for (int step = 0; step < TilesPerStretch; step++)
                {
                    if (state.Cancellation.IsCancellationRequested
                        || Volatile.Read(ref state.Results[task]) is not null) break;

                    long q = Interlocked.Increment(ref state.Cursor[task]);
                    if (q == 1)
                    {
                        state.Progress?.Report(new PowProgress(task, null,
                            Volatile.Read(ref state.Completed), Interlocked.Read(ref state.TotalHashes)));
                    }

                    long tileHashes;
                    ulong nonce = state.UseSimd && LaneSha256.IsReady
                        ? LaneSha256.ScanTile(state.Prefixes[task], (ulong)q, state.Mask,
                            state.Stop, task, state.Cancellation, out tileHashes)
                        : ScanScalarTile(state.Prefixes[task], (ulong)q, state.Mask,
                            state.Stop, task, state.Cancellation, out tileHashes);

                    stretchHashes += tileHashes;
                    Interlocked.Add(ref state.TotalHashes, tileHashes);

                    if (nonce == LaneSha256.Fault)
                    {
                        // Страховка: ядро нашло кандидата, который не подтвердил штатный SHA-256.
                        // Отключаем SIMD для всего запуска и пересчитываем эту же плитку обычным путём.
                        LaneSha256.Disable();
                        nonce = ScanScalarTile(state.Prefixes[task], (ulong)q, state.Mask,
                            state.Stop, task, state.Cancellation, out tileHashes);
                        stretchHashes += tileHashes;
                        Interlocked.Add(ref state.TotalHashes, tileHashes);
                    }

                    if (nonce != LaneSha256.NotFound)
                    {
                        Publish(state, task, nonce);
                        break;
                    }
                }
            }
            finally
            {
                if (stretchHashes > 0) state.Telemetry?.AddAttempts(lane, task, stretchHashes);
                if (lane >= 0) state.Telemetry?.EndWork(lane);
            }
            stretch++;
        }
    }

    /// <summary>Незанятая задача с наименьшим числом уже выданных плиток.</summary>
    private static int PickTask(RunState state, int rotation)
    {
        int bestTask = -1;
        long bestIssued = long.MaxValue;
        int start = rotation % TaskCount;
        for (int offset = 0; offset < TaskCount; offset++)
        {
            int task = start + offset;
            if (task >= TaskCount) task -= TaskCount;
            if (Volatile.Read(ref state.Results[task]) is not null) continue;
            long issued = Volatile.Read(ref state.Cursor[task]);
            if (issued < bestIssued)
            {
                bestIssued = issued;
                bestTask = task;
            }
        }
        return bestTask;
    }

    private static void Publish(RunState state, int task, ulong nonce)
    {
        var candidate = new PowSolution(task, nonce);
        if (Interlocked.CompareExchange(ref state.Results[task], candidate, null) is not null) return;

        // 0 < начала любой плитки: другие воркеры увидят это в ScanTile и быстро остановят задачу.
        Volatile.Write(ref state.Stop[task], 0L);
        int completed = Interlocked.Increment(ref state.Completed);
        state.Telemetry?.Solved(task);
        state.Progress?.Report(new PowProgress(task, candidate, completed,
            Interlocked.Read(ref state.TotalHashes)));
    }

    /// <summary>Обычный перебор одной плитки штатным SHA256.HashData — запасной движок.</summary>
    private static ulong ScanScalarTile(ReadOnlySpan<byte> prefix, ulong q, uint mask,
        long[] stop, int stopIndex, CancellationToken cancellationToken, out long hashes)
    {
        hashes = 0;
        ulong start = q * TileSize;
        Span<byte> message = stackalloc byte[prefix.Length + 20];
        prefix.CopyTo(message);
        Span<byte> hash = stackalloc byte[32];
        long done = 0;
        try
        {
            for (int index = 0; index < TileSize; index++)
            {
                if ((index & 255) == 0
                    && (Volatile.Read(ref stop[stopIndex]) < (long)start
                        || cancellationToken.IsCancellationRequested))
                    return LaneSha256.NotFound;

                ulong nonce = start + (ulong)index;
                if (!Utf8Formatter.TryFormat(nonce, message[prefix.Length..], out int digits))
                    throw new InvalidOperationException("Could not encode the nonce.");
                SHA256.HashData(message[..(prefix.Length + digits)], hash);
                done = index + 1;
                if ((BinaryPrimitives.ReadUInt32BigEndian(hash) & mask) == 0) return nonce;
            }
            return LaneSha256.NotFound;
        }
        finally
        {
            hashes = done;
        }
    }

    private sealed class RunState
    {
        public RunState(byte[][] prefixes, uint mask, bool useSimd,
            IProgress<PowProgress>? progress, PowTelemetry? telemetry, CancellationToken cancellation)
        {
            Prefixes = prefixes;
            Mask = mask;
            UseSimd = useSimd;
            Progress = progress;
            Telemetry = telemetry;
            Cancellation = cancellation;
        }

        public byte[][] Prefixes { get; }
        public uint Mask { get; }
        public bool UseSimd { get; }
        public IProgress<PowProgress>? Progress { get; }
        public PowTelemetry? Telemetry { get; }
        public CancellationToken Cancellation { get; }

        public PowSolution?[] Results { get; } = new PowSolution?[TaskCount];
        public long[] Cursor { get; } = new long[TaskCount];
        public long[] Stop { get; } = Enumerable.Repeat(long.MaxValue, TaskCount).ToArray();
        public int Completed;
        public long TotalHashes;
    }

    private static readonly Lazy<bool> AutoPrefersSimd = new(MeasureEngines, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Короткий замер обоих движков на одной и той же полной плитке. Нужен, потому что на процессорах
    /// с SHA-NI штатный SHA256.HashData может оказаться быстрее AVX2-ядра, и наоборот.
    /// </summary>
    private static bool MeasureEngines()
    {
        if (!LaneSha256.IsReady) return false;
        try
        {
            byte[] prefix = Encoding.UTF8.GetBytes("BSU-POW-1|000000|0|");
            var stop = new long[1];
            const uint mask = 0xFFFFFFFFu;   // 32 нулевых бита: заведомо полная плитка без попаданий

            stop[0] = long.MaxValue;
            ScanScalarTile(prefix, 1, mask, stop, 0, CancellationToken.None, out _);
            stop[0] = long.MaxValue;
            LaneSha256.ScanTile(prefix, 1, mask, stop, 0, CancellationToken.None, out _);

            long scalarTicks = long.MaxValue;
            long simdTicks = long.MaxValue;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                stop[0] = long.MaxValue;
                var watch = Stopwatch.StartNew();
                ScanScalarTile(prefix, 1, mask, stop, 0, CancellationToken.None, out _);
                watch.Stop();
                scalarTicks = Math.Min(scalarTicks, watch.ElapsedTicks);

                stop[0] = long.MaxValue;
                watch.Restart();
                LaneSha256.ScanTile(prefix, 1, mask, stop, 0, CancellationToken.None, out _);
                watch.Stop();
                simdTicks = Math.Min(simdTicks, watch.ElapsedTicks);
            }
            return simdTicks < scalarTicks;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
