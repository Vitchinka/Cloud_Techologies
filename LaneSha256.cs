using System.Buffers.Binary;
using System.Buffers.Text;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace DC.Compute;

/// <summary>
/// Быстрый перебор nonce: SHA-256 сразу для нескольких nonce (по одному на "дорожку" SIMD-регистра).
///
/// Почему это возможно и быстро:
///  * сообщение "BSU-POW-1|seed|task|nonce" короче 56 байт, значит ровно один блок SHA-256 (одно сжатие);
///  * нам нужны только первые d &lt;= 24 бит хеша, то есть только первое слово результата (a + IV0);
///  * поиск идёт по "плиткам" из 10 000 подряд идущих nonce (nonce = q * 10000 + v, v = 0..9999):
///    старшие цифры q фиксированы на всю плитку, меняются только 4 последние цифры;
///    поэтому почти все слова сообщения общие для всех дорожек и строятся один раз на плитку;
///  * дорожки обрабатывают соседние nonce (v, v+1, ...), в регистре Vector&lt;uint&gt; их 8 (AVX2) или 4.
///
/// Каждый найденный кандидат перепроверяется штатным SHA256.HashData (как у валидатора), а при запуске
/// ядро самотестируется; при любом расхождении решатель автоматически переключается на обычный SHA-256.
/// </summary>
internal static class LaneSha256
{
    public const int TileSize = 10_000;
    public const ulong NotFound = ulong.MaxValue;
    public const ulong Fault = ulong.MaxValue - 1;
    private const ulong MaxTile = 900_000_000_000_000UL;   // q * 10000 всегда помещается в long

    public static readonly int Lanes = Vector<uint>.Count;

    private static readonly uint[] K =
    {
        0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
        0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
        0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
        0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
        0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
        0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
        0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
        0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u,
    };

    private static readonly uint[] InitialState =
    {
        0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au, 0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u,
    };

    private static readonly Vector<uint>[] KVector = BuildKVector();
    private static readonly Vector<uint> Iv0 = new(InitialState[0]);

    // Четыре последние десятичные цифры для v = 0..9999 в виде ASCII, упакованного big-endian ("0007" -> 0x30303037).
    private static readonly uint[] Digits = BuildDigits();

    private static int _disabled;
    private static readonly Lazy<bool> SelfTestResult = new(SelfTestCore, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Есть ли аппаратная поддержка SIMD и подходит ли ширина регистра под плитку.</summary>
    public static bool Supported => Vector.IsHardwareAccelerated && Lanes >= 4 && TileSize % Lanes == 0;

    /// <summary>SIMD можно использовать: поддерживается, прошёл самотест и не был отключён после сбоя.</summary>
    public static bool IsReady => Volatile.Read(ref _disabled) == 0 && Supported && SelfTestResult.Value;

    /// <summary>Описание выбранной ширины SIMD-регистра (для отчёта и бенчмарка).</summary>
    public static string Description => $"SIMD {Lanes} x uint ({Lanes * 4} бит)";

    public static void Disable() => Volatile.Write(ref _disabled, 1);

    private static Vector<uint>[] BuildKVector()
    {
        var table = new Vector<uint>[K.Length];
        for (int index = 0; index < K.Length; index++) table[index] = new Vector<uint>(K[index]);
        return table;
    }

    private static uint[] BuildDigits()
    {
        var table = new uint[TileSize];
        for (int v = 0; v < TileSize; v++)
        {
            uint d3 = (uint)('0' + v / 1000);
            uint d2 = (uint)('0' + v / 100 % 10);
            uint d1 = (uint)('0' + v / 10 % 10);
            uint d0 = (uint)('0' + v % 10);
            table[v] = (d3 << 24) | (d2 << 16) | (d1 << 8) | d0;
        }
        return table;
    }

    /// <summary>
    /// Просматривает nonce из плитки [q*10000, q*10000+9999] в порядке возрастания и возвращает наименьший
    /// подходящий в этой плитке (первые биты хеша, заданные mask, равны нулю) либо NotFound.
    /// Прерывается (NotFound), если выполняется stop[stopIndex] &lt; начала плитки (например, ответ для задачи
    /// уже найден и туда записан 0) либо запрошена отмена.
    /// Возвращает Fault, если найденный кандидат не прошёл проверку штатным SHA-256 (ошибка ядра).
    /// hashes — сколько хешей реально вычислено (включая дорожки пакета, где нашёлся ответ).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static ulong ScanTile(ReadOnlySpan<byte> prefix, ulong q, uint mask,
        long[] stop, int stopIndex, CancellationToken cancellationToken, out long hashes)
    {
        hashes = 0;
        if (q == 0 || q > MaxTile) throw new ArgumentOutOfRangeException(nameof(q));
        int lanes = Lanes;
        ulong tileStart = q * TileSize;
        long limit = (long)tileStart;

        // Сообщение: prefix | цифры q | 4 цифры v (пока нули) | 0x80 | нули | длина в битах.
        Span<byte> text = stackalloc byte[64];
        text.Clear();
        prefix.CopyTo(text);
        if (!Utf8Formatter.TryFormat(q, text[prefix.Length..], out int outerLength))
            throw new InvalidOperationException("Could not encode the tile number.");
        int total = prefix.Length + outerLength + 4;
        if (total > 55) throw new InvalidOperationException("The message does not fit into one SHA-256 block.");
        text[total] = 0x80;

        Span<uint> constants = stackalloc uint[16];
        for (int j = 0; j < 16; j++)
            constants[j] = BinaryPrimitives.ReadUInt32BigEndian(text.Slice(4 * j, 4));
        constants[15] = (uint)(total * 8);

        // Четыре меняющиеся цифры лежат в байтах [total-4, total): они попадают в слова wordIndex и wordIndex+1.
        int offset = total - 4;
        int wordIndex = offset >> 2;
        int byteOffset = offset & 3;
        int shiftRight = 8 * byteOffset;
        int shiftLeft = 32 - shiftRight;

        Span<Vector<uint>> w = stackalloc Vector<uint>[64];
        for (int j = 0; j < 16; j++) w[j] = new Vector<uint>(constants[j]);
        Vector<uint> lowBase = w[wordIndex];
        Vector<uint> highBase = w[wordIndex + 1];
        Vector<uint> maskVector = new Vector<uint>(mask);

        for (int batch = 0, v = 0; v < TileSize; batch++, v += lanes)
        {
            // Раз в 16 пакетов (~128 хешей) смотрим, не найден ли ответ и не отменён ли поиск.
            if ((batch & 15) == 0 &&
                (Volatile.Read(ref stop[stopIndex]) < limit || cancellationToken.IsCancellationRequested))
                return NotFound;

            Vector<uint> digits = new Vector<uint>(Digits, v);
            if (byteOffset == 0)
            {
                w[wordIndex] = lowBase | digits;
            }
            else
            {
                w[wordIndex] = lowBase | Vector.ShiftRightLogical(digits, shiftRight);
                w[wordIndex + 1] = highBase | Vector.ShiftLeft(digits, shiftLeft);
            }

            Vector<uint> first = HashFirstWord(w);
            hashes += lanes;

            if (Vector.EqualsAny(first & maskVector, Vector<uint>.Zero))
            {
                for (int lane = 0; lane < lanes; lane++)
                {
                    if ((first[lane] & mask) != 0) continue;
                    ulong nonce = tileStart + (ulong)(v + lane);
                    return Verify(prefix, nonce, mask) ? nonce : Fault;
                }
            }
        }
        return NotFound;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> Rotr(Vector<uint> x, int n)
        => Vector.ShiftRightLogical(x, n) | Vector.ShiftLeft(x, 32 - n);

    /// <summary>Одно сжатие SHA-256 для всех дорожек; возвращает первое слово хеша (a + IV0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Vector<uint> HashFirstWord(Span<Vector<uint>> w)
    {
        for (int t = 16; t < 64; t++)
        {
            Vector<uint> x15 = w[t - 15];
            Vector<uint> x2 = w[t - 2];
            Vector<uint> s0 = Rotr(x15, 7) ^ Rotr(x15, 18) ^ Vector.ShiftRightLogical(x15, 3);
            Vector<uint> s1 = Rotr(x2, 17) ^ Rotr(x2, 19) ^ Vector.ShiftRightLogical(x2, 10);
            w[t] = w[t - 16] + s0 + w[t - 7] + s1;
        }

        Vector<uint> a = new(InitialState[0]);
        Vector<uint> b = new(InitialState[1]);
        Vector<uint> c = new(InitialState[2]);
        Vector<uint> d = new(InitialState[3]);
        Vector<uint> e = new(InitialState[4]);
        Vector<uint> f = new(InitialState[5]);
        Vector<uint> g = new(InitialState[6]);
        Vector<uint> h = new(InitialState[7]);

        for (int t = 0; t < 64; t++)
        {
            Vector<uint> bigS1 = Rotr(e, 6) ^ Rotr(e, 11) ^ Rotr(e, 25);
            Vector<uint> ch = g ^ (e & (f ^ g));
            Vector<uint> t1 = h + bigS1 + ch + KVector[t] + w[t];
            Vector<uint> bigS0 = Rotr(a, 2) ^ Rotr(a, 13) ^ Rotr(a, 22);
            Vector<uint> maj = (a & b) | (c & (a | b));
            Vector<uint> t2 = bigS0 + maj;
            h = g;
            g = f;
            f = e;
            e = d + t1;
            d = c;
            c = b;
            b = a;
            a = t1 + t2;
        }
        return a + Iv0;
    }

    /// <summary>Независимая проверка кандидата штатным SHA256.HashData (так же, как делает валидатор).</summary>
    private static bool Verify(ReadOnlySpan<byte> prefix, ulong nonce, uint mask)
    {
        Span<byte> message = stackalloc byte[prefix.Length + 20];
        prefix.CopyTo(message);
        if (!Utf8Formatter.TryFormat(nonce, message[prefix.Length..], out int digits)) return false;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(message[..(prefix.Length + digits)], hash);
        return (BinaryPrimitives.ReadUInt32BigEndian(hash) & mask) == 0;
    }

    private static ulong ReferenceTile(ReadOnlySpan<byte> prefix, ulong q, uint mask)
    {
        ulong start = q * TileSize;
        for (int i = 0; i < TileSize; i++)
            if (Verify(prefix, start + (ulong)i, mask)) return start + (ulong)i;
        return NotFound;
    }

    /// <summary>
    /// Самотест: на нескольких seed/задачах и плитках (все варианты выравнивания цифр в словах сообщения)
    /// первое найденное ядром решение должно совпасть с найденным штатным SHA-256.
    /// </summary>
    private static bool SelfTestCore()
    {
        try
        {
            if (!Supported) return false;
            string[] seeds = { "000000", "123456", "909090" };
            int[] tasks = { 0, 7, 10, 99 };                       // 1 и 2 цифры в номере задачи
            ulong[] tiles = { 1, 2, 9, 10, 11, 99, 100, 1234, 99999, 100000 };   // 1..6 цифр в q
            const uint mask = 0xFF800000u;                        // 9 бит: решение в плитке почти наверняка есть
            var stop = new long[1];
            foreach (string seed in seeds)
            {
                foreach (int task in tasks)
                {
                    byte[] prefix = Encoding.UTF8.GetBytes(FormattableString.Invariant($"BSU-POW-1|{seed}|{task}|"));
                    foreach (ulong q in tiles)
                    {
                        stop[0] = long.MaxValue;
                        ulong simd = ScanTile(prefix, q, mask, stop, 0, CancellationToken.None, out _);
                        if (simd == Fault || simd != ReferenceTile(prefix, q, mask)) return false;
                    }
                }
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
