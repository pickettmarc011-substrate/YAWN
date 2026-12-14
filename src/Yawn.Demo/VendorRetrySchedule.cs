using System.Collections.Immutable;
using Yawn.Core;

namespace Yawn.Demo;

internal sealed record VendorReadAttempt(int Number, DateTimeOffset At, Observation? Observation);

// Every listed attempt simulates a transient failure. Other attempts read the fixture register.
internal sealed record VendorRetrySchedule(int MaxAttempts, ImmutableArray<int> TransientAttempts)
{
    public ImmutableArray<VendorReadAttempt> Read(Observation registerEntry, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxAttempts);
        var attempts = ImmutableArray.CreateBuilder<VendorReadAttempt>();
        for (var index = 0; index < MaxAttempts; index++)
        {
            var number = index + 1;
            if (TransientAttempts.Contains(number))
            {
                attempts.Add(new(number, now, null));
                continue;
            }

            var current = registerEntry.ObservedAt <= now && registerEntry.ExpiresAt > now;
            var observation = new Observation(
                $"vendor-register-read-{number}", registerEntry.GroundCondition,
                current ? registerEntry.Value : Truth.Unknown, "synthetic-vendor-register",
                "scripted vendor-register read", now,
                current ? registerEntry.ExpiresAt : now.AddMinutes(5), registerEntry.EvidenceReference);
            attempts.Add(new(number, now, observation));
            break;
        }
        return attempts.ToImmutable();
    }
}
