namespace EagleEyes.Service.Clips;

/// <summary>What to do after one extraction attempt failed.</summary>
public enum ClipRetryDecision
{
    /// <summary>Wait and try again.</summary>
    Retry,

    /// <summary>Stop; trying again cannot help (no footage, partial footage, file missing).</summary>
    GiveUpPermanent,

    /// <summary>Stop; a transient failure used up its attempts.</summary>
    GiveUpExhausted,
}

/// <summary>The retry rule. Pure.</summary>
public static class ClipRetryPolicy
{
    /// <summary>Decides after a planner refusal. Never retried: the footage will not appear or return.</summary>
    /// <param name="reason">Why the planner refused.</param>
    /// <returns>Always <see cref="ClipRetryDecision.GiveUpPermanent"/>.</returns>
    public static ClipRetryDecision AfterPlannerRefusal(ClipUnavailableReason reason) => ClipRetryDecision.GiveUpPermanent;

    /// <summary>Decides after an ffmpeg or object store failure.</summary>
    /// <param name="attemptsMade">Attempts made so far, the one that just failed included.</param>
    /// <param name="maxAttempts">Attempts allowed in total.</param>
    /// <returns>Retry while attempts remain, otherwise exhausted.</returns>
    public static ClipRetryDecision AfterTransientFailure(int attemptsMade, int maxAttempts) =>
        attemptsMade < maxAttempts ? ClipRetryDecision.Retry : ClipRetryDecision.GiveUpExhausted;
}
