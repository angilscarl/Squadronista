using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Linq;

#nullable enable
namespace Squadronista.Solver;

public sealed class SquadronSolver
{
  public const int MaxTrainingSteps = 10;

  private readonly SquadronState _state;
  private readonly IReadOnlyList<Training> _trainings;
  private readonly List<List<SquadronMember>> _memberCombinations = new();

  public SquadronSolver(IPluginLog pluginLog, SquadronState state, IReadOnlyList<Training> trainings)
  {
    _state = state;
    _trainings = trainings;
    var members = state.Members;
    for (int a = 0; a < members.Count - 3; a++)
    for (int b = a + 1; b < members.Count - 2; b++)
    for (int c = b + 1; c < members.Count - 1; c++)
    for (int d = c + 1; d < members.Count; d++)
      _memberCombinations.Add(new List<SquadronMember> { members[a], members[b], members[c], members[d] });
  }

  public CalculationResults Calculate(SquadronMission mission, Attributes missionAttributes, IReadOnlyList<MissionAffinity>? affinities = null)
  {
    var results = new CalculationResults
    {
      IsFlaggedMission = mission.IsFlaggedMission
    };
    
    var candidates = SolveFor(mission, missionAttributes, 3, affinities).ToList();
    if (candidates.Count == 0 && !mission.IsFlaggedMission)
      candidates = SolveFor(mission, missionAttributes, 2, affinities).ToList();

    results.Results.AddRange(candidates
      .OrderByDescending(x => x.MatchingAttributes)
      .ThenByDescending(x => x.AffinityHits.Count)
      .ThenBy(x => x.TotalLevel)
      .ThenByDescending(x => x.ActiveTraits.Count(t => t.Trait.IsLevelCondition && t.ConditionMet))
      .ThenByDescending(x => x.ActiveTraits.Count)
      .ThenByDescending(x => x.ActiveTraits.Sum(t => t.Chance))
      .ThenByDescending(x => x.ActiveTraits.Sum(t => t.Trait.RewardWeight))
      .ThenByDescending(x => x.ActiveTraits.Sum(t => t.Value)));
    
    return results;
  }

  public IEnumerable<CalculationResult> SolveFor(
    SquadronMission mission,
    Attributes missionAttributes,
    int requiredMatchingStats,
    IReadOnlyList<MissionAffinity>? affinities = null)
  {
    affinities ??= Array.Empty<MissionAffinity>();
    var eligible = _memberCombinations.Where(team => team.Any(member => member.Level >= mission.Level))
      .Select(team => (Team: team,
        Hits: affinities.Where(affinity => team.Any(affinity.Matches)).ToArray(),
        Traits: GetActiveTraits(team, affinities, mission.Level))).ToArray();
    if (eligible.Length == 0)
      yield break;

    var visited = new HashSet<BonusAttributes> { _state.Bonus };
    var frontier = new List<(BonusAttributes Bonus, Training[] Steps)> { (_state.Bonus, Array.Empty<Training>()) };

    for (int depth = 0; depth <= MaxTrainingSteps && frontier.Count > 0; depth++)
    {
      bool found = false;
      foreach (var (bonus, steps) in frontier)
      {
        foreach (var (team, hits, traits) in eligible)
        {
          var result = new CalculationResult(team, bonus, hits, traits);
          int matches = (result.PhysicalAbility >= missionAttributes.PhysicalAbility ? 1 : 0)
                      + (result.MentalAbility >= missionAttributes.MentalAbility ? 1 : 0)
                      + (result.TacticalAbility >= missionAttributes.TacticalAbility ? 1 : 0);
          if (matches < requiredMatchingStats)
            continue;

          found = true;
          result.Trainings = steps;
          result.TrainingsCalculated = true;
          yield return result.WithExtra(mission, matches);
        }
      }

      if (found || depth == MaxTrainingSteps)
        yield break;

      var next = new List<(BonusAttributes Bonus, Training[] Steps)>();
      foreach (var (bonus, steps) in frontier)
      {
        foreach (var training in _trainings)
        {
          var trained = bonus.ApplyTraining(training);
          if (visited.Add(trained))
            next.Add((trained, steps.Append(training).ToArray()));
        }
      }

      frontier = next;
    }
  }

  private static ActiveChemistry[] GetActiveTraits(IReadOnlyList<SquadronMember> team, IReadOnlyList<MissionAffinity> affinities, int missionLevel)
  {
    var active = new List<ActiveChemistry>();
    foreach (var member in team)
    {
      if (member.Chemistry is not { } trait)
        continue;

      bool enhanced = affinities.Any(affinity => affinity.Matches(member));
      bool conditionMet = trait.IsSatisfied(member, team, missionLevel);
      if (enhanced || conditionMet)
        active.Add(new ActiveChemistry(member, trait, conditionMet, enhanced));
    }
    return active.OrderByDescending(t => t.Trait.IsLevelCondition && t.ConditionMet)
      .ThenByDescending(t => t.Chance)
      .ThenByDescending(t => t.Trait.RewardWeight)
      .ThenByDescending(t => t.Value)
      .ToArray();
  }

  public sealed class CalculationResult
  {
    public SquadronMission? Mission { get; private set; }

    public int MatchingAttributes { get; private set; }

    public int PhysicalAbility { get; }

    public int MentalAbility { get; }

    public int TacticalAbility { get; }

    public List<SquadronMember> Members { get; }

    public BonusAttributes Bonus { get; }

    public IReadOnlyList<MissionAffinity> AffinityHits { get; }
    public IReadOnlyList<ActiveChemistry> ActiveTraits { get; }

    public IReadOnlyList<Training> Trainings { get; set; } = new List<Training>().AsReadOnly();

    public bool TrainingsCalculated { get; set; }

    public int TotalLevel
    {
      get => this.Members.Sum(x => x.Level);
    }

    public CalculationResult(List<SquadronMember> members, BonusAttributes bonus,
      IReadOnlyList<MissionAffinity> affinityHits, IReadOnlyList<ActiveChemistry> activeTraits)
    {
      Members = members;
      Bonus = bonus;
      AffinityHits = affinityHits;
      ActiveTraits = activeTraits;
      PhysicalAbility = ApplyChemistry(1, member => member.PhysicalAbility) + bonus.PhysicalAbility;
      MentalAbility = ApplyChemistry(2, member => member.MentalAbility) + bonus.MentalAbility;
      TacticalAbility = ApplyChemistry(3, member => member.TacticalAbility) + bonus.TacticalAbility;
    }

    private int ApplyChemistry(int effect, Func<SquadronMember, int> getAttribute)
    {
      int total = Members.Sum(getAttribute);
      return total + ActiveTraits.Sum(active =>
        active.Trait.Effect == effect ? getAttribute(active.Member) * active.Value / 100 :
        active.Trait.Effect == effect + 3 ? total * active.Value / 100 : 0);
    }

    public SquadronSolver.CalculationResult WithExtra(
      SquadronMission mission,
      int matchingAttributes)
    {
      this.Mission = mission;
      this.MatchingAttributes = matchingAttributes;
      return this;
    }

    public int ToSuccessProbability() => this.MatchingAttributes != 3 ? 66 : 100;

    public string ToLabel()
    {
      if (this.Trainings.Count == 0)
        return $"{this.ToSuccessProbability()}%, no training";
      return $"{this.ToSuccessProbability()}%";
    }
  }

  public sealed class CalculationResults
  {
    public bool IsFlaggedMission { get; set; }

    public List<SquadronSolver.CalculationResult> Results { get; } = new List<SquadronSolver.CalculationResult>();
  }
}
