using RRC.Abstractions;

namespace RRC.Student;

public sealed class VolodyaRP : IRequestPolicy
{
    
    private const double TargetTimeoutRate = 0.02;


    private const double SafetyMargin = 1.5;

    private const double EscalationFactor = 2.0;

    private const double InitialTimeoutMs = 3000.0; // старт с запасом: длинный тайм-аут безвреден
    private const double MinTimeoutMs = 1.0;
    private const double MaxTimeoutMs = 60_000.0;

    // Размер шага обновления (в лог-масштабе): сначала большой, потом убывает до минимума.
    private const double StepStart = 0.4;
    private const double StepMin = 0.015;
    private const double WarmUpCount = 30.0;

    // ---- Ретраи -------------------------------------------------------------
    private const int MaxAttempts = 4;

    private const double TokensPerSuccess = 0.5;
    private const double MaxTokens = 30.0;

    private static readonly double LogMinTimeout = Math.Log(MinTimeoutMs);
    private static readonly double LogMaxTimeout = Math.Log(MaxTimeoutMs);


    private double _logTimeoutMs = Math.Log(InitialTimeoutMs);
    private long _firstAttemptCount;
    private double _retryTokens = MaxTokens;

    public TimeSpan GetTimeout(RequestContext context, Random random)
    {
        double ms = Math.Exp(_logTimeoutMs) * SafetyMargin;
        int escalations = Math.Max(0, context.Attempt - 1);
        ms *= Math.Pow(EscalationFactor, escalations);
        ms = Math.Clamp(ms, MinTimeoutMs, MaxTimeoutMs);

        // Через тики, чтобы не зависеть от округления TimeSpan.FromMilliseconds.
        return TimeSpan.FromTicks((long)(ms * TimeSpan.TicksPerMillisecond));
    }

    public RetryDecision OnResult(RequestObservation observation, Random random)
    {
        bool success = observation.Outcome == RequestOutcome.Success;

        
        if (observation.Attempt == 1)
            UpdateTimeoutEstimate(success);

        if (success)
        {
            _retryTokens = Math.Min(MaxTokens, _retryTokens + TokensPerSuccess);
            return RetryDecision.NoRetry();
        }

        if (observation.Attempt >= MaxAttempts || _retryTokens < 1.0)
            return RetryDecision.NoRetry();

        _retryTokens -= 1.0;

      
        return RetryDecision.RetryAfter(TimeSpan.Zero);
    }

    private void UpdateTimeoutEstimate(bool success)
    {
        _firstAttemptCount++;
        double step = Math.Max(StepMin, StepStart / (1.0 + _firstAttemptCount / WarmUpCount * 3.0));
        double missed = success ? 0.0 : 1.0;
        _logTimeoutMs = Math.Clamp(
            _logTimeoutMs + step * (missed - TargetTimeoutRate),
            LogMinTimeout,
            LogMaxTimeout);
    }
}
