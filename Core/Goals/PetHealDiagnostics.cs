using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Linq;

namespace Core.Goals;

internal sealed class PetHealDiagnostics
{
    private long lastLog;

    public void Log(ILogger logger, string context, KeyAction action, PlayerReader player,
        AddonBits bits, bool spellInQueue)
    {
        if (!action.Name.Equals("Mend Pet", StringComparison.OrdinalIgnoreCase) ||
            !logger.IsEnabled(LogLevel.Information))
            return;

        int percent = player.PetHealthPercent();
        if (percent >= 50 || (percent < 0 && !bits.Pet() && player.PetGuid == 0))
            return;
        if (lastLog != 0 && Stopwatch.GetElapsedTime(lastLog) < TimeSpan.FromSeconds(5))
            return;
        lastLog = Stopwatch.GetTimestamp();

        bool ready = action.CanRun();
        string blocked = string.Join(", ", action.RequirementsRuntime
            .Where(r => r.BlocksAction && !r.HasRequirement())
            .Select(r => r.LogMessage()));
        logger.LogInformation("Pet heal diagnostic: context={Context} combat={Combat} targetAlive={TargetAlive} hasPet={HasPet} petGuid={PetGuid} health={Health} maxHealth={MaxHealth} healthPercent={HealthPercent} key={Key} slot={Slot} ready={Ready} blocked=[{Blocked}] cooldownMs={CooldownMs} retryDelayMs={RetryDelayMs} spellInQueue={SpellInQueue}",
            context, bits.Combat(), bits.Target_Alive(), bits.Pet(), player.PetGuid,
            player.PetHealth(), player.PetMaxHealth(), percent, action.Key, action.Slot,
            ready, blocked, action.GetRemainingCooldown(), action.RetryDelayRemainingMs, spellInQueue);
    }
}
