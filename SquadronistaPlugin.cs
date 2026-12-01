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
    private MemberSelection? _pendingMemberSelection;
    private long _nextRosterRead;

    private sealed record MemberSelection(HashSet<string> Targets, nint Expedition, int MissionId, long Deadline)
    {
        public (int Index, string Name, int ExpectedStatus)? Awaiting { get; set; }
    }

    private readonly record struct MemberListEntry(int Index, string Name, int RawStatus)
    {
        public int Status => RawStatus & MemberStatusMask;
    }

    public bool IsSelectingMembers => _pendingMemberSelection != null;
    public string? MemberSelectionError { get; private set; }

    private const int MemberListStride = 15;
    private const int MemberListStatusOffset = 5;
    private const int MemberListNameOffset = 6;
    // Higher bits include mission affinity UI flags. Only the low nibble describes selection.
    private const int MemberStatusMask = 0xF;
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
        _addonLifecycle.RegisterListener(AddonEvent.PostRefresh, "GcArmyMemberList", UpdateSquadronState);
        _addonLifecycle.RegisterListener(AddonEvent.PostSetup, "GcArmyExpedition", UpdateExpeditionState);
        _addonLifecycle.RegisterListener(AddonEvent.PostUpdate, "GcArmyExpedition", CheckForMissionChange);
    }

    private void OnCommand(string command, string args) => ToggleMainWindow();

    private void ToggleMainWindow() => _mainWindow.IsOpen = !_mainWindow.IsOpen;

    private void ResetCharacterSpecificData(int type, int code)
    {
        _squadronState = null;
        _lastMissionSelection = null;
        ClearPendingMemberSelection();
        CurrentSquadronMissionResults = null;
        AvailableMissions = new List<SquadronMission>();
    }

    private void UpdateSquadronState(AddonEvent type, AddonArgs args) => _nextRosterRead = 0;

    private unsafe void ReadSquadronState(AtkUnitBase* memberList)
    {
        if (memberList == null || memberList->AtkValues == null)
            return;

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
            bool found = false;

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
                        var status = memberList->AtkValues[MemberListStatusOffset + z * MemberListStride];
                        if (status.Type != AtkValueType.Int ||
                            memberList->AtkValues[13 + z * 15].Type != AtkValueType.Int ||
                            memberList->AtkValues[14 + z * 15].Type != AtkValueType.Int ||
                            memberList->AtkValues[15 + z * 15].Type != AtkValueType.Int)
                            return;
                        found = true;
                        physical = memberList->AtkValues[13 + z * 15].Int;
                        mental = memberList->AtkValues[14 + z * 15].Int;
                        tactical = memberList->AtkValues[15 + z * 15].Int;
                        break;
                    }
                }
            }

            if (!found)
                return; // The addon and manager can update on different frames.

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

        if (_squadronState is { } current && current.Bonus == bonus &&
            current.Members.Count == members.Count && current.Members.Zip(members).All(pair =>
                (pair.First with { GrowthParams = null }) == (pair.Second with { GrowthParams = null })))
            return;

        if (_squadronState != null && IsSelectingMembers)
            FailSelection("Squadron data changed. Select the refreshed recommendation.");
        _pluginLog.Information($"Squadron bonus: {bonus} ({bonus.Total}/{bonus.Cap})");
        _squadronState = new SquadronState
        {
            Members = members.AsReadOnly(),
            Bonus = bonus,
            CurrentTraining = 0
        };

        CurrentSquadronMissionResults = null;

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
        _nextRosterRead = 0;
        _squadronState = null;
        ClearPendingMemberSelection();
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
            _nextRosterRead = 0;
            ClearPendingMemberSelection();
            CurrentSquadronMissionResults = null;
        }

        // A developer reload can happen with both native windows already open.
        if (AvailableMissions.Count == 0)
            AvailableMissions = _allMissions.ToList();
        var memberList = (AtkUnitBase*)_gameGui.GetAddonByName("GcArmyMemberList", 1).Address;
        long now = Environment.TickCount64;
        if (now >= _nextRosterRead && memberList != null && memberList->IsVisible && memberList->IsReady)
        {
            _nextRosterRead = now + 250;
            ReadSquadronState(memberList);
        }

        if (_pendingMemberSelection is { } pending)
            AdvanceMemberSelection((AtkUnitBase*)args.Addon.Address, memberList, pending, now);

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

    public void ClearPendingMemberSelection()
    {
        _pendingMemberSelection = null;
        MemberSelectionError = null;
    }

    public unsafe bool AreMembersSelected(IReadOnlyList<SquadronMember> members)
    {
        var list = (AtkUnitBase*)_gameGui.GetAddonByName("GcArmyMemberList", 1).Address;
        return members.Count == 4 && TryReadMemberListEntries(list, out var entries) &&
            entries.Where(entry => entry.Status == MemberStatusSelected).Select(entry => entry.Name)
                .ToHashSet(StringComparer.Ordinal).SetEquals(members.Select(member => member.Name));
    }

    public unsafe void SelectRecommendedMembers(IReadOnlyList<SquadronMember> members)
    {
        if (IsSelectingMembers)
            return;

        var expedition = (AtkUnitBase*)_gameGui.GetAddonByName("GcArmyExpedition", 1).Address;
        var targets = members.Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
        var missionId = Utils.SelectedMission;
        if (expedition == null || !expedition->IsVisible || !expedition->IsReady ||
            members.Count != 4 || targets.Count != 4 || missionId <= 0 || CurrentSquadronMissionResults?.Mission.Id != missionId)
        {
            FailSelection("The expedition or four-member recommendation is unavailable.");
            return;
        }

        MemberSelectionError = null;
        _pendingMemberSelection = new MemberSelection(targets, (nint)expedition, missionId, Environment.TickCount64 + 3000);
        var list = (AtkUnitBase*)_gameGui.GetAddonByName("GcArmyMemberList", 1).Address;
        if (list != null && list->IsVisible)
            return;

        var openArgs = stackalloc AtkValue[6];
        openArgs[0] = new AtkValue { Type = AtkValueType.Int, Int = 13 };
        for (var i = 1; i < 6; i++)
            openArgs[i] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        expedition->FireCallback(6U, openArgs, false);
    }

    private static unsafe bool TryReadMemberListEntries(AtkUnitBase* list, out List<MemberListEntry> entries)
    {
        entries = new List<MemberListEntry>(8);
        if (list == null || !list->IsVisible || !list->IsReady || list->AtkValues == null ||
            list->AtkValuesCount <= MemberListNameOffset + 7 * MemberListStride ||
            list->AtkValues[4].Type != AtkValueType.UInt || list->AtkValues[4].UInt > 8)
            return false;

        for (int slot = 0; slot < 8; slot++)
        {
            var name = list->AtkValues[MemberListNameOffset + slot * MemberListStride];
            if (name.Type != AtkValueType.String || string.IsNullOrEmpty(name.GetValueAsString()))
                continue;

            var status = list->AtkValues[MemberListStatusOffset + slot * MemberListStride];
            if (status.Type != AtkValueType.Int)
                return false;

            entries.Add(new MemberListEntry(slot, name.GetValueAsString(), status.Int));
        }

        return entries.Count == list->AtkValues[4].UInt &&
            entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() == entries.Count;
    }

    private unsafe void AdvanceMemberSelection(AtkUnitBase* expedition, AtkUnitBase* list, MemberSelection pending, long now)
    {
        if ((nint)expedition != pending.Expedition || !expedition->IsVisible || Utils.SelectedMission != pending.MissionId)
        {
            ClearPendingMemberSelection();
            return;
        }
        if (now >= pending.Deadline)
        {
            FailSelection("The game did not confirm selection. Try again after the list updates.");
            return;
        }
        if (!TryReadMemberListEntries(list, out var entries))
            return;

        if (pending.Awaiting is { } waiting)
        {
            if (!entries.Any(e => e.Index == waiting.Index && e.Name == waiting.Name && e.Status == waiting.ExpectedStatus))
                return; // Never repeat a toggle while its outcome is unknown.
            pending.Awaiting = null;
        }

        if (entries.Count(e => pending.Targets.Contains(e.Name) && e.Status is MemberStatusIdle or MemberStatusSelected) != 4 ||
            entries.Any(e => e.Status != MemberStatusSelected && (e.Status & 2) != 0))
        {
            FailSelection("A recommended member is missing or unavailable, or the list has an unknown selection state.");
            return;
        }

        int selectedCount = entries.Count(e => e.Status == MemberStatusSelected);
        if (selectedCount > 4)
        {
            FailSelection("The game reported more than four selected members.");
            return;
        }

        int changeTo;
        var next = entries.Find(e => e.Status == MemberStatusSelected && !pending.Targets.Contains(e.Name));
        if (next.Name != null)
            changeTo = MemberStatusIdle;
        else if (selectedCount < 4)
        {
            next = entries.Find(e => e.Status == MemberStatusIdle && pending.Targets.Contains(e.Name));
            changeTo = MemberStatusSelected;
        }
        else
        {
            _pluginLog.Information($"Verified selection for mission {pending.MissionId}: {string.Join(", ", pending.Targets)}");
            ClearPendingMemberSelection();
            return;
        }

        if (next.Name == null)
        {
            FailSelection("Unable to complete the four-member lineup.");
            return;
        }

        pending.Awaiting = (next.Index, next.Name, changeTo);
        _pluginLog.Debug($"Toggling squadron row {next.Index} ({next.Name}, 0x{next.RawStatus:X}) to {changeTo}");
        ToggleMemberSlot(list, next.Index);
    }

    private void FailSelection(string message)
    {
        _pendingMemberSelection = null;
        MemberSelectionError = message;
        _pluginLog.Warning(message);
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
