using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace Squadronista;
public static class Utils
{
    public static unsafe int SelectedMission
    {
        get
        {
            var agent = AgentGcArmyExpedition.Instance();
            if (agent == null || !agent->IsAgentActive() || agent->ExpeditionData == null)
                return 0;

            // FFXIVClientStructs does not expose the selected expedition's sheet row ID.
            const int selectedMissionOffset = 0x1988;
            return *(int*)((byte*)agent->ExpeditionData + selectedMissionOffset);
        }
    }
}
