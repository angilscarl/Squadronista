using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Squadronista.Solver;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

#nullable enable
namespace Squadronista.Windows;

internal sealed class MainWindow : Window, IDisposable
{
    private readonly SquadronistaPlugin _plugin;
    private readonly IPluginLog _pluginLog;
    private readonly IAddonLifecycle _addonLifecycle;

    public MainWindow(
        SquadronistaPlugin plugin,
        IPluginLog pluginLog,
        IAddonLifecycle addonLifecycle)
        : base("Squadronista##SquadronistaMainWindow")
    {
        _plugin = plugin;
        _pluginLog = pluginLog;
        _addonLifecycle = addonLifecycle;
        
        Position = new Vector2(100f, 100f);
        PositionCondition = ImGuiCond.FirstUseEver;
        Flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(150f, 50f),
            MaximumSize = new Vector2(9999f, 9999f)
        };
        
        _addonLifecycle.RegisterListener(AddonEvent.PostSetup, "GcArmyExpedition", ExpeditionPostSetup);
        _addonLifecycle.RegisterListener(AddonEvent.PreFinalize, "GcArmyExpedition", ExpeditionPreFinalize);
        _addonLifecycle.RegisterListener(AddonEvent.PostUpdate, "GcArmyExpedition", ExpeditionPostUpdate);
    }

    private unsafe void ExpeditionPostSetup(AddonEvent type, AddonArgs args)
    {
        IsOpen = true;
        _pluginLog.Information("Opening GC member list...");
        
        var atkValues = stackalloc AtkValue[6];
        atkValues[0] = new AtkValue { Type = AtkValueType.Int, Int = 13 };
        for (var i = 1; i < 6; i++)
            atkValues[i] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        
        var addon = (AddonGcArmyExpedition*)args.Addon.Address;
        addon->AtkUnitBase.FireCallback(6U, atkValues, false);
    }

    private void ExpeditionPreFinalize(AddonEvent type, AddonArgs args)
    {
        IsOpen = false;
        _plugin.ClearPendingMemberSelection();
    }

    private unsafe void ExpeditionPostUpdate(AddonEvent type, AddonArgs args)
    {
        var unitBase = (AtkUnitBase*)args.Addon.Address;
        short x = 0, y = 0;
        unitBase->GetPosition(&x, &y);
        ushort width = 0, height = 0;
        unitBase->GetSize(&width, &height, true);
        PositionCondition = ImGuiCond.Always;
        Position = new Vector2(x + width, y);
    }

    public override unsafe void Draw()
    {
        var agentExpedition = AgentGcArmyExpedition.Instance();
        if (agentExpedition == null || agentExpedition->SelectedRow >= _plugin.AvailableMissions.Count)
        {
            ImGui.Text($"Could not find mission... ({(agentExpedition != null ? agentExpedition->SelectedRow.ToString(CultureInfo.InvariantCulture) : "null")}; {_plugin.AvailableMissions.Count})");
            return;
        }

        var selectedMission = _plugin.AvailableMissions.FirstOrDefault(x => x.Id == Utils.SelectedMission);
        if(selectedMission == null) return;
        if (_plugin.CurrentSquadronMissionResults == null)
        {
            ImGui.Text("Rebuilding...");
            return;
        }

        var missionResults = _plugin.CurrentSquadronMissionResults;
        if (missionResults.Mission.Id != selectedMission.Id)
        {
            ImGui.Text("Recalculating...");
            return;
        }

        var state = _plugin.GetSquadronState();
        if (state == null)
        {
            ImGui.Text("Squadron state is null");
            return;
        }

        // Display mission name with requirements in parentheses
        ImGui.Text($"{selectedMission.Name} ({missionResults.MissionAttributes.PhysicalAbility} / {missionResults.MissionAttributes.MentalAbility} / {missionResults.MissionAttributes.TacticalAbility})");
        
        var task = missionResults.TaskResult;
        if (task != null && task.IsCompletedSuccessfully())
        {
            DrawCalculationResult(state.Bonus, missionResults, task.Result);
        }
        else if (task != null && !task.IsCompleted)
        {
            ImGui.Text("Calculating...");
        }
        else
        {
            ImGui.TextColored(ImGuiColors.DalamudRed, "No combination of members can achieve this.");
        }
    }

    private void DrawCalculationResult(BonusAttributes bonus, SquadronistaPlugin.MissionResults missionResults, SquadronSolver.CalculationResults calculationResults)
    {
        var bestResult = calculationResults.Results.FirstOrDefault();
        if (bestResult == null)
        {
            ImGui.TextColored(ImGuiColors.DalamudRed, $"No lineup meets the requirements within {SquadronSolver.MaxTrainingSteps} training sessions.");
            return;
        }

        var totalPhysical = bestResult.PhysicalAbility;
        var totalMental = bestResult.MentalAbility;
        var totalTactical = bestResult.TacticalAbility;

        var successRate = bestResult.ToSuccessProbability();
        var rateColor = successRate == 100 ? ImGuiColors.HealerGreen : ImGuiColors.DalamudYellow;
        ImGui.TextColored(rateColor, $"{successRate}%");
        ImGui.SameLine();
        
        // Display training status
        var trainingCount = bestResult.Trainings.Count;
        if (trainingCount == 0)
        {
            ImGui.Text("no training");
        }
        else
        {
            ImGui.Text($"{trainingCount} training{(trainingCount > 1 ? "s" : "")}");
        }

        var alreadySelected = _plugin.AreMembersSelected(bestResult.Members);
        ImGui.BeginDisabled(alreadySelected || _plugin.IsSelectingMembers);
        if (ImGui.Button(alreadySelected ? "已选中推荐队员" : "一键选择推荐队员"))
            _plugin.SelectRecommendedMembers(bestResult.Members);
        ImGui.EndDisabled();
        if (_plugin.IsSelectingMembers)
            ImGui.TextUnformatted("Updating squadron lineup...");
        if (_plugin.MemberSelectionError is { } error)
            ImGui.TextWrapped(error);

        // Display squad members header
        if (missionResults.Affinities.Count > 0)
        {
            ImGui.Text($"Mission affinity: {string.Join(", ", missionResults.Affinities.Select(a => a.Name))}");
            string hits = bestResult.AffinityHits.Count == 0 ? "None" : string.Join(", ", bestResult.AffinityHits.Select(a => a.Name));
            ImGui.Text($"Matched ({bestResult.AffinityHits.Count}/{missionResults.Affinities.Count}): {hits}");
        }

        ImGui.Text($"Squadron Members (total level {bestResult.TotalLevel})");

        // Display each member with their individual stats
        foreach (var member in bestResult.Members)
        {
            ImGui.Indent();
            ImGui.TextColored(ImGuiColors.HealerGreen, $"{member.Name} Lv{member.Level}");
            
            // Display member's individual stats in smaller text
            ImGui.SameLine();
            ImGui.TextDisabled($"({member.PhysicalAbility}/{member.MentalAbility}/{member.TacticalAbility})");
            ImGui.Unindent();
        }

        if (bestResult.ActiveTraits.Count > 0)
        {
            ImGui.Spacing();
            ImGui.Text("Active chemistry");
            foreach (var active in bestResult.ActiveTraits)
            {
                string condition = active.Enhanced ? "Mission affinity" : active.Trait.ConditionName;
                ImGui.TextWrapped($"{active.Member.Name}: {active.Trait.Describe(active.Value, active.Chance)} [{condition}]");
            }
        }

        // Display trainings if any
        if (trainingCount > 0)
        {
            ImGui.Spacing();
            ImGui.Text($"Squadron bonus ({bonus.Total}/{bonus.Cap}): {bonus}");
            for (int i = 0; i < trainingCount; i++)
            {
                var training = bestResult.Trainings[i];
                bonus = bonus.ApplyTraining(training);
                ImGui.TextColored(ImGuiColors.DalamudYellow, $"{i + 1}. {training.Name}  ->  {bonus} ({bonus.Total}/{bonus.Cap})");
            }
        }

        // Display final stats
        ImGui.Spacing();
        ImGui.Text("Final Stats: ");
        ImGui.SameLine();
        
        // Color code each stat based on whether it meets the requirement
        var physColor = totalPhysical >= missionResults.MissionAttributes.PhysicalAbility ? ImGuiColors.HealerGreen : ImGuiColors.DalamudRed;
        var mentColor = totalMental >= missionResults.MissionAttributes.MentalAbility ? ImGuiColors.HealerGreen : ImGuiColors.DalamudRed;
        var tactColor = totalTactical >= missionResults.MissionAttributes.TacticalAbility ? ImGuiColors.HealerGreen : ImGuiColors.DalamudRed;
        
        ImGui.TextColored(physColor, totalPhysical.ToString());
        ImGui.SameLine();
        ImGui.Text(" / ");
        ImGui.SameLine();
        ImGui.TextColored(mentColor, totalMental.ToString());
        ImGui.SameLine();
        ImGui.Text(" / ");
        ImGui.SameLine();
        ImGui.TextColored(tactColor, totalTactical.ToString());
    }

    public void Dispose()
    {
        _addonLifecycle.UnregisterListener(ExpeditionPostSetup);
        _addonLifecycle.UnregisterListener(ExpeditionPreFinalize);
        _addonLifecycle.UnregisterListener(ExpeditionPostUpdate);
    }
}
