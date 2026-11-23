using System;

#nullable enable
namespace Squadronista.Solver;

public sealed class BonusAttributes : Attributes, IEquatable<BonusAttributes>
{
    public required int Cap { get; init; }

    public int Total => PhysicalAbility + MentalAbility + TacticalAbility;

    public BonusAttributes ApplyTraining(Training training)
    {
        int[] gains = [training.PhysicalGained, training.MentalGained, training.TacticalGained];
        int gain = gains[0] + gains[1] + gains[2];
        if (gain == 0)
            return this;

        int transfer = Math.Max(0, gain - Math.Max(0, Cap - Total));
        int[] stats = [PhysicalAbility, MentalAbility, TacticalAbility];
        int donors = (gains[0] == 0 ? 1 : 0) + (gains[1] == 0 ? 1 : 0) + (gains[2] == 0 ? 1 : 0);
        if (transfer > 0)
        {
            int remaining = transfer;
            for (int i = 0; i < stats.Length; i++)
            {
                if (gains[i] != 0)
                    continue;

                int deduction = Math.Min(stats[i], transfer / donors);
                stats[i] -= deduction;
                remaining -= deduction;
            }

            // If one donor runs out, take the remaining points from the other donor.
            for (int i = 0; i < stats.Length && remaining > 0; i++)
            {
                if (gains[i] != 0)
                    continue;

                int deduction = Math.Min(stats[i], remaining);
                stats[i] -= deduction;
                remaining -= deduction;
            }

            if (remaining > 0)
                return this;
        }

        return new BonusAttributes
        {
            PhysicalAbility = stats[0] + gains[0],
            MentalAbility = stats[1] + gains[1],
            TacticalAbility = stats[2] + gains[2],
            Cap = Cap
        };
    }

    public bool Equals(BonusAttributes? other)
    {
        if (other == null)
            return false;
        if (ReferenceEquals(this, other))
            return true;
        return base.Equals(other) && Cap == other.Cap;
    }

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj))
            return true;
        if (obj is not BonusAttributes other)
            return false;
        return Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(base.GetHashCode(), Cap);
    }

    public static bool operator ==(BonusAttributes? left, BonusAttributes? right)
    {
        return Equals(left, right);
    }

    public static bool operator !=(BonusAttributes? left, BonusAttributes? right)
    {
        return !Equals(left, right);
    }
}