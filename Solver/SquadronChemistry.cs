using System;
using System.Collections.Generic;
using System.Linq;

namespace Squadronista.Solver;

public sealed record MissionAffinity(string Name, uint Job = 0, Race Race = 0)
{
    public bool Matches(SquadronMember member) =>
        (Job != 0 && member.ClassJob == Job) || (Race != 0 && member.Race == Race);
}

public sealed record SquadronChemistry(int Effect, int Condition, int Value, int Chance, string ConditionName, string Template)
{
    private static readonly uint[] Jobs = [1, 3, 5, 4, 29, 2, 6, 7, 26];
    private static readonly Race[] Races = [Race.Hyur, Race.Elezen, Race.Miqote, Race.Lalafell, Race.Roegadyn, Race.AuRa];

    public bool IsLevelCondition => Condition is 2 or 3;

    public bool IsSatisfied(SquadronMember member, IReadOnlyList<SquadronMember> team, int missionLevel)
    {
        var companions = team.Where(other => !ReferenceEquals(other, member)).ToArray();
        return Condition switch
        {
            1 => true,
            2 => member.Level >= missionLevel,
            3 => member.Level >= 50,
            >= 4 and <= 9 => companions.Any(other => other.Race == Races[Condition - 4]),
            >= 10 and <= 18 => companions.Any(other => other.ClassJob == Jobs[Condition - 10]),
            19 => companions.Any(other => other.Race == member.Race),
            20 => companions.All(other => other.Race != member.Race),
            21 => companions.Any(other => other.ClassJob == member.ClassJob),
            22 => companions.All(other => other.ClassJob != member.ClassJob),
            23 => team.Select(other => other.Race).Distinct().Count() == team.Count,
            24 => team.Select(other => other.ClassJob).Distinct().Count() == team.Count,
            25 => team.Count(other => other.Race == member.Race) >= 3,
            26 => team.Count(other => other.ClassJob == member.ClassJob) >= 3,
            _ => false,
        };
    }

    // Base five keeps a single higher-priority effect ahead of up to four lower effects.
    public int RewardWeight => Effect switch
    {
        13 => 3125,
        22 or 23 => 625,
        14 => 125,
        7 or 8 => 25,
        9 => 5,
        _ => 1,
    };

    public string Describe(int value, int chance) => Template.Replace("%", $"{(Value > 0 ? value : chance)}%");
}

public sealed record ActiveChemistry(SquadronMember Member, SquadronChemistry Trait, bool ConditionMet, bool Enhanced)
{
    public int Value => Trait.Value * (Enhanced ? 2 : 1);
    public int Chance => Enhanced ? 100 : Trait.Chance;
}
