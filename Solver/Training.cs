#nullable enable
namespace Squadronista.Solver;

public class Training
{
  public required uint RowId { get; init; }

  public required string Name { get; init; }

  public required int PhysicalGained { get; init; }

  public required int MentalGained { get; init; }

  public required int TacticalGained { get; init; }

  public uint Experience { get; init; }
}
