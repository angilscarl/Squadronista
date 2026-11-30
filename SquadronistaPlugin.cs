using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Squadronista.Solver;
using Squadronista.Windows;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

#nullable enable
namespace Squadronista;

public sealed class SquadronistaPlugin : IDalamudPlugin
{
    private readonly WindowSystem _windowSystem = new WindowSystem(nameof(SquadronistaPlugin));
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IClientState _clientState;
    private readonly IPluginLog _pluginLog;
    private readonly IDataManager _dataManager;
    private readonly IAddonLifecycle _addonLifecycle;
    private readonly ICommandManager _commandManager;
    private readonly IGameGui _gameGui;
    private readonly IReadOnlyList<SquadronMission> _allMissions;
    private readonly MainWindow _mainWindow;
    private readonly Dictionary<string, MissionAffinity> _affinities = new(StringComparer.OrdinalIgnoreCase);

    public string Name => "Squadronista";
    public IReadOnlyList<Training> Trainings { get; }
    public List<SquadronMission> AvailableMissions { get; private set; } = new();
    public MissionResults? CurrentSquadronMissionResults { get; private set; }
    private SquadronState? _squadronState;
    private (int Tab, int Row, int MissionId)? _lastMissionSelection;
    private IReadOnlyList<SquadronMember>? _pendingMemberSelection;

    private const int MemberListStride = 15;
    private const int MemberListStatusOffset = 5;
    private const int MemberListNameOffset = 6;
    private const int MemberStatusIdle = 1;
    private const int MemberStatusSelected = 3;

    public SquadronistaPlugin(
        IDalamudPluginInterface pluginInterface,
        IClientState clientState,
        IPluginLog pluginLog,
        IDataManager dataManager,
        IAddonLifecycle addonLifecycle,
        ICommandManager commandManager,
        IGameGui gameGui)
    {
        if (dataManager == null)
            throw new ArgumentNullException(nameof(dataManager));

        _pluginInterface = pluginInterface;
        _clientState = clientState;
        _pluginLog = pluginLog;
        _dataManager = dataManager;
        _addonLifecycle = addonLifecycle;
        _commandManager = commandManager;
        _gameGui = gameGui;

        // Load all missions from game data
        _allMissions = dataManager.GetExcelSheet<GcArmyExpedition>()
            ?.Where(x => x.RowId > 0)
            .Select(x => new SquadronMission
            {
                Id = (int)x.RowId,
                Name = x.Name.ToString(),
                Level = x.RequiredLevel,
                IsFlaggedMission = x.RowId switch
                {
                    7 or 14 or 15 or 34 => true,
                    _ => false
                },
                PossibleAttributes = Enumerable.Range(0, x.ExpeditionParams.Count)
                    .Select(i => new Attributes
                    {
                        PhysicalAbility = x.ExpeditionParams[i].RequiredPhysical,
                        MentalAbility = x.ExpeditionParams[i].RequiredMental,
                        TacticalAbility = x.ExpeditionParams[i].RequiredTactical
                    }).ToList().AsReadOnly()
            }).ToList().AsReadOnly() ?? new List<SquadronMission>().AsReadOnly();

        // Load all trainings from game data
        Trainings = dataManager.GetExcelSheet<GcArmyTraining>()
            ?.Where(x => x.RowId > 0)
            .Select(x => new Training
            {
                RowId = x.RowId,
                Name = x.Name.ToString(),
                PhysicalGained = x.PhysicalBonus,
                MentalGained = x.MentalBonus,
                TacticalGained = x.TacticalBonus,
                Experience = x.Experience
            }).ToList().AsReadOnly() ?? new List<Training>().AsReadOnly();

        foreach (var job in dataManager.GetExcelSheet<ClassJob>().Where(row => row.RowId > 0))
        {
            AddAffinity(new MissionAffinity(job.Name.ToString(), Job: job.RowId));
            AddAffinity(new MissionAffinity(job.NameFemale.ToString(), Job: job.RowId));
        }
        foreach (var race in dataManager.GetExcelSheet<Lumina.Excel.Sheets.Race>().Where(row => row.RowId > 0))
        {
            AddAffinity(new MissionAffinity(race.Masculine.ToString(), Race: (Solver.Race)race.RowId));
            AddAffinity(new MissionAffinity(race.Feminine.ToString(), Race: (Solver.Race)race.RowId));
        }

        _mainWindow = new MainWindow(this, pluginLog, addonLifecycle);
        _windowSystem.AddWindow(_mainWindow);

        // Register command
        _commandManager.AddHandler("/squadronista", new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the Squadronista window"
        });
        _commandManager.AddHandler("/squad", new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the Squadronista window (short alias)"
        });

        _pluginInterface.UiBuilder.Draw += _windowSystem.Draw;
        _pluginInterface.UiBuilder.OpenConfigUi += ToggleMainWindow;
        _clientState.Logout += ResetCharacterSpecificData;

        _addonLifecycle.RegisterListener(AddonEvent.PostSetup, "GcArmyMemberList", UpdateSquadronState);
        _addonLifecycle.RegisterListener(AddonEvent.PostSetup, "GcArmyExpedition", UpdateExpeditionState);
        _addonLifecycle.RegisterListener(AddonEvent.PostUpdate, "GcArmyExpedition", CheckForMissionChange);
    }

    private void OnCommand(string command, string args) => ToggleMainWindow();

    private void ToggleMainWindow() => _mainWindow.IsOpen = !_mainWindow.IsOpen;

    private void ResetCharacterSpecificData(int type, int code)
    {
        _squadronState = null;
        _lastMissionSelection = null;
        _pendingMemberSelection = null;
        CurrentSquadronMissionResults = null;
        AvailableMissions = new List<SquadronMission>();
    }

    private unsafe void UpdateSquadronState(AddonEvent type, AddonArgs args) =>
        ReadSquadronState((AtkUnitBase*)args.Addon.Address);

    private unsafe void ReadSquadronState(AtkUnitBase* memberList)
    {
        if (memberList == null || memberList->AtkValues == null)
            return;

        _pluginLog.Information("Updating squadron state...");

        var gcArmyManager = GcArmyManager.Instance();
        if (gcArmyManager == null)
        {
            _pluginLog.Warning("GcArmyManager is null");
            return;
        }

        if (gcArmyManager->Data == null)
        {
            _pluginLog.Warning("GcArmyManager Data is null - squadron data not loaded");
            return;
        }

        // Read squadron members
        var members = new List<SquadronMember>();
        var memberCount = gcArmyManager->GetMemberCount();
        _pluginLog.Debug($"Found {memberCount} squadron members");

        for (uint i = 0; i < memberCount && i < 8; i++)
        {
            var member = gcArmyManager->GetMember(i);
            if (member == null)
                continue;

            // Get member name from game data
            var name = $"Member {i + 1}"; // Default fallback

            // Try to get the actual name from ENpcResident
            if (member->ENpcResidentId > 0)
            {
                var enpcSheet = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.ENpcResident>();
                var enpcData = enpcSheet?.GetRowOrDefault(member->ENpcResidentId);
                var actualName = enpcData?.Singular.ToString();
                if (!string.IsNullOrEmpty(actualName))
                    name = actualName;
            }

            var physical = 0;
            var mental = 0;
            var tactical = 0;

            for (int z = 0; z < memberCount && z < 8; z++)
            {
                var nameIndex = 6 + z * 15;
                if (nameIndex + 9 >= memberList->AtkValuesCount)
                    break;

                var n2 = memberList->AtkValues[nameIndex];
                if (n2.Type == AtkValueType.String)
                {
                    if (n2.GetValueAsString() == name)
                    {
                        physical = memberList->AtkValues[13 + z * 15].Int;
                        mental = memberList->AtkValues[14 + z * 15].Int;
                        tactical = memberList->AtkValues[15 + z * 15].Int;
                        break;
                    }
                }
            }

            members.Add(SquadronMember.Create(
                name,
                member->Level,
                member->ClassJob,
                (Solver.Race)member->Race,
                member->Experience
            ).CalculateGrowth(
                _dataManager,
                member->ClassJob,
                member->Experience,
                (byte)physical,
                (byte)mental,
                (byte)tactical
            ) with { Chemistry = ReadChemistry(member) });
        }

        // GcArmyProgress.Unknown1 is the bonus cap for this progression row.
        var progress = _dataManager.GetExcelSheet<GcArmyProgress>()?.GetRowOrDefault(gcArmyManager->Data->Progress);
        int currentTotal = gcArmyManager->Data->BonusPhysical + gcArmyManager->Data->BonusMental + gcArmyManager->Data->BonusTactical;
        var bonus = new BonusAttributes
        {
            PhysicalAbility = gcArmyManager->Data->BonusPhysical,
            MentalAbility = gcArmyManager->Data->BonusMental,
            TacticalAbility = gcArmyManager->Data->BonusTactical,
            Cap = Math.Max(currentTotal, progress?.Unknown1 ?? currentTotal)
        };

        _pluginLog.Information($"Squadron bonus: {bonus} ({bonus.Total}/{bonus.Cap})");
        _squadronState = new SquadronState
        {
            Members = members.AsReadOnly(),
            Bonus = bonus,
            CurrentTraining = 0
        };

        CurrentSquadronMissionResults = null;

        if (_pendingMemberSelection is { } pending && memberList->IsVisible)
            ApplyMemberSelection(memberList, pending);
    }

    private void AddAffinity(MissionAffinity affinity)
    {
        if (!string.IsNullOrWhiteSpace(affinity.Name))
            _affinities.TryAdd(affinity.Name, affinity);
    }

    private unsafe SquadronChemistry? ReadChemistry(FFXIVClientStructs.FFXIV.Client.Game.GcArmyMember* member)
    {
        if (member->ActiveTrait == 0)
            return null;

        var trait = _dataManager.GetExcelSheet<GcArmyExpeditionTrait>().GetRowOrDefault(member->ActiveTrait);
        var condition = _dataManager.GetExcelSheet<GcArmyExpeditionTraitCond>().GetRowOrDefault(member->ActiveTraitCond);
        // API 15 exposes the active trait and condition, but not its zero-based value tier.
        const int activeTraitTierOffset = 0x21;
        int tier = ((byte*)member)[activeTraitTierOffset];
        if (trait is not { } row || condition is not { } conditionRow || tier > 4)
            return null;

        int[] values = [row.Unknown1, row.Unknown2, row.Unknown3, row.Unknown4, row.Unknown5];
        int[] chances = [row.Unknown6, row.Unknown7, row.Unknown8, row.Unknown9, row.Unknown10];
        return new SquadronChemistry(member->ActiveTrait, member->ActiveTraitCond, values[tier], chances[tier],
            conditionRow.Unknown0.ToString(), row.Unknown0.ToString());
    }

    private unsafe MissionAffinity[] ReadAffinities(AtkUnitBase* unit)
    {
        // These text nodes contain the three current mission affinity labels.
        var affinities = new List<MissionAffinity>(3);
        for (uint id = 27; id <= 29; id++)
        {
            var text = unit->GetTextNodeById(id);
            if (text == null || !text->AtkResNode.IsVisible())
                continue;

            var label = text->NodeText.ToString().Trim();
            if (_affinities.TryGetValue(label, out var affinity) &&
                !affinities.Any(existing => existing.Job == affinity.Job && existing.Race == affinity.Race))
                affinities.Add(affinity);
        }
        return affinities.ToArray();
    }

    private unsafe void UpdateExpeditionState(AddonEvent type, AddonArgs args)
    {
        _pluginLog.Information("Updating expedition state...");

        var addon = (AddonGcArmyExpedition*)args.Addon.Address;
        if (addon == null)
            return;

        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentGcArmyExpedition.Instance();
        if (agent == null)
            return;

        // Update available missions
        AvailableMissions = _allMissions.ToList();

        // Reset last selected mission to force recalculation
        _lastMissionSelection = null;
        CurrentSquadronMissionResults = null;
    }

    private unsafe void CheckForMissionChange(AddonEvent type, AddonArgs args)
    {
        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentGcArmyExpedition.Instance();
        if (agent == null)
            return;

        var selection = (agent->SelectedTab, agent->SelectedRow, Utils.SelectedMission);
        if (selection != _lastMissionSelection)
        {
            _lastMissionSelection = selection;
            CurrentSquadronMissionResults = null;
        }

        // A developer reload can happen with both native windows already open.
        if (AvailableMissions.Count == 0)
            AvailableMissions = _allMissions.ToList();
        if (_squadronState == null)
        {
            var memberList = _gameGui.GetAddonByName("GcArmyMemberList", 1);
            if (memberList.Address != nint.Zero)
                ReadSquadronState((AtkUnitBase*)memberList.Address);
        }

        // The addon can refresh its requirements after the agent changes selection.
        RecalculateMissionResults();
    }

    private unsafe void RecalculateMissionResults()
    {
        if (_squadronState == null || AvailableMissions.Count == 0)
            return;

        var missionId = Utils.SelectedMission;
        var selectedMission = AvailableMissions.FirstOrDefault(x => x.Id == missionId);
        if (selectedMission == null)
            return;
        var unit = (AtkUnitBase*)_gameGui.GetAddonByName("GcArmyExpedition", 1).Address;
        if (unit == null || !unit->IsVisible || !TryReadRequiredAttributesFromUld(unit, out var required))
            return;

        var affinities = ReadAffinities(unit);
        var previous = CurrentSquadronMissionResults;
        if (previous != null && previous.Mission.Id == missionId &&
            previous.MissionAttributes.PhysicalAbility == required.PhysicalAbility &&
            previous.MissionAttributes.MentalAbility == required.MentalAbility &&
            previous.MissionAttributes.TacticalAbility == required.TacticalAbility &&
            previous.Affinities.SequenceEqual(affinities))
            return;

        var idx = FindMatchingIndex(selectedMission.PossibleAttributes, required);
        if (idx < 0)
        {
            CurrentSquadronMissionResults = null;
            return;
        }

        var missionAttributes = selectedMission.PossibleAttributes[idx];
        var squadronState = _squadronState;
        _pluginLog.Information($"Matched mission {selectedMission.Id}: {selectedMission.Name} ({required.PhysicalAbility}/{required.MentalAbility}/{required.TacticalAbility})");
        CurrentSquadronMissionResults = new MissionResults
        {
            Mission = selectedMission,
            MissionAttributes = missionAttributes,
            Affinities = affinities,
            TaskResult = Task.Run(() =>
            {
                var solver = new SquadronSolver(_pluginLog, squadronState, Trainings);
                var results = solver.Calculate(selectedMission, missionAttributes, affinities);
                if (results.Results.Count > 0)
                {
                    var best = results.Results[0];
                    _pluginLog.Information($"Mission {selectedMission.Id}: {results.Results.Count} viable results, {best.Trainings.Count} training(s), " +
                        $"{best.PhysicalAbility}/{best.MentalAbility}/{best.TacticalAbility}, " +
                        $"affinity [{string.Join(", ", best.AffinityHits.Select(a => a.Name))}] / [{string.Join(", ", affinities.Select(a => a.Name))}], " +
                        $"level {best.TotalLevel}, chemistry [{string.Join("; ", best.ActiveTraits.Select(t =>
                            $"{t.Member.Name}: {t.Trait.Describe(t.Value, t.Chance)} ({t.Chance}%, enhanced={t.Enhanced})"))}]");
                }
                return results;
            })
        };
    }


    private static int FindMatchingIndex(IReadOnlyList<Attributes> possible, Attributes current)
    {
        for (int i = 0; i < possible.Count; i++)
        {
            var a = possible[i];
            if (a.PhysicalAbility == current.PhysicalAbility &&
                a.MentalAbility == current.MentalAbility &&
                a.TacticalAbility == current.TacticalAbility)
                return i;
        }
        return -1;
    }
    private static unsafe bool TryReadRequiredAttributesFromUld(AtkUnitBase* unit, out Attributes required)
    {
        required = default!;
        // The expedition's "ideal strength" container holds the three requirement values.
        var container = unit->GetComponentByNodeId(40);
        if (container == null ||
            !TryReadRequirement(container, 2, out var physical) ||
            !TryReadRequirement(container, 4, out var mental) ||
            !TryReadRequirement(container, 6, out var tactical) ||
            (physical == 0 && mental == 0 && tactical == 0))
            return false;

        required = new Attributes
        {
            PhysicalAbility = physical,
            MentalAbility = mental,
            TacticalAbility = tactical
        };
        return true;
    }

    private static unsafe bool TryReadRequirement(AtkComponentBase* container, uint nodeId, out int value)
    {
        value = 0;
        var attribute = container->UldManager.SearchNodeById(nodeId);
        var component = attribute == null ? null : attribute->GetAsAtkComponentNode();
        if (component == null || component->Component == null)
            return false;

        var node = component->Component->UldManager.SearchNodeById(2);
        var text = node == null ? null : node->GetAsAtkTextNode();
        return text != null && int.TryParse(text->NodeText.ToString(), out value);
    }

    public SquadronState? GetSquadronState() => _squadronState;

    public void ClearPendingMemberSelection() => _pendingMemberSelection = null;

    public unsafe bool AreMembersSelected(IReadOnlyList<SquadronMember> members)
    {
        var memberList = (AtkUnitBase*)_gameGui.GetAddonByName("GcArmyMemberList", 1).Address;
        if (memberList == null || !memberList->IsVisible)
            return false;

        var targetNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        var entries = ReadMemberListEntries(memberList);
        int selectedTotal = 0;
        int selectedTargets = 0;
        foreach (var (_, name, status) in entries)
        {
            if (status != MemberStatusSelected)
                continue;
            selectedTotal++;
            if (targetNames.Contains(name))
                selectedTargets++;
        }

        return selectedTotal == targetNames.Count && selectedTargets == targetNames.Count;
    }

    public unsafe void SelectRecommendedMembers(IReadOnlyList<SquadronMember> members)
    {
        var memberList = (AtkUnitBase*)_gameGui.GetAddonByName("GcArmyMemberList", 1).Address;
        if (memberList == null || !memberList->IsVisible)
        {
            var expedition = (AtkUnitBase*)_gameGui.GetAddonByName("GcArmyExpedition", 1).Address;
            if (expedition == null || !expedition->IsVisible)
                return;

            _pendingMemberSelection = members.ToArray();
            var openArgs = stackalloc AtkValue[6];
            openArgs[0] = new AtkValue { Type = AtkValueType.Int, Int = 13 };
            for (var i = 1; i < 6; i++)
                openArgs[i] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
            expedition->FireCallback(6U, openArgs, false);
            return;
        }

        ApplyMemberSelection(memberList, members);
    }

    private unsafe List<(int Index, string Name, int Status)> ReadMemberListEntries(AtkUnitBase* memberList)
    {
        var entries = new List<(int Index, string Name, int Status)>(8);
        if (memberList == null || memberList->AtkValues == null)
            return entries;

        for (int z = 0; z < 8; z++)
        {
            var statusIndex = MemberListStatusOffset + z * MemberListStride;
            var nameIndex = MemberListNameOffset + z * MemberListStride;
            if (nameIndex >= memberList->AtkValuesCount)
                break;

            var nameValue = memberList->AtkValues[nameIndex];
            if (nameValue.Type != AtkValueType.String)
                continue;

            var name = nameValue.GetValueAsString();
            if (string.IsNullOrEmpty(name))
                continue;

            entries.Add((z, name, memberList->AtkValues[statusIndex].Int));
        }

        return entries;
    }

    private unsafe void ApplyMemberSelection(AtkUnitBase* memberList, IReadOnlyList<SquadronMember> members)
    {
        var targetNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        var entries = ReadMemberListEntries(memberList);
        var toDeselect = new List<int>();
        var toSelect = new List<int>();
        int selectedCount = 0;

        foreach (var (index, name, status) in entries)
        {
            if (status == MemberStatusSelected)
            {
                selectedCount++;
                if (!targetNames.Contains(name))
                    toDeselect.Add(index);
            }
            else if (status == MemberStatusIdle && targetNames.Contains(name))
            {
                toSelect.Add(index);
            }
        }

        if (selectedCount - toDeselect.Count + toSelect.Count > 4)
        {
            _pluginLog.Warning("Aborted member selection: resulting squad size exceeds 4.");
            return;
        }

        foreach (var index in toDeselect)
            ToggleMemberSlot(memberList, index);
        foreach (var index in toSelect)
            ToggleMemberSlot(memberList, index);

        _pendingMemberSelection = null;
    }

    private static unsafe void ToggleMemberSlot(AtkUnitBase* memberList, int index)
    {
        var atkValues = stackalloc AtkValue[2];
        atkValues[0] = new AtkValue { Type = AtkValueType.Int, Int = 11 };
        atkValues[1] = new AtkValue { Type = AtkValueType.Int, Int = index };
        memberList->FireCallback(2U, atkValues, true);
    }

    public void Dispose()
    {
        _commandManager.RemoveHandler("/squadronista");
        _commandManager.RemoveHandler("/squad");
        _windowSystem.RemoveAllWindows();
        _pluginInterface.UiBuilder.Draw -= _windowSystem.Draw;
        _pluginInterface.UiBuilder.OpenConfigUi -= ToggleMainWindow;
        _clientState.Logout -= ResetCharacterSpecificData;
        _addonLifecycle.UnregisterListener(UpdateSquadronState);
        _addonLifecycle.UnregisterListener(UpdateExpeditionState);
        _addonLifecycle.UnregisterListener(CheckForMissionChange);
        _mainWindow.Dispose();
    }

    public class MissionResults
    {
        public required SquadronMission Mission { get; init; }
        public required Attributes MissionAttributes { get; set; }
        public required IReadOnlyList<MissionAffinity> Affinities { get; init; }
        public Task<SquadronSolver.CalculationResults>? TaskResult { get; init; }
    }
}
