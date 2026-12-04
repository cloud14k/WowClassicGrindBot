-- Run with Lua 5.1 from the repository root.
local target = "Creature-test"
local tapDenied
local queued = {}
local observed = {}
local now = 100
local selectedTarget = target
local selectedDead = false
local addon = {
    C = { unitTarget = "target", Spell = { AutoShotId = 1 }, Loot = { Corpse = 2 } },
    ClientVersion = 20,
    playerGUID = "Player-test",
    petGUID = "Pet-test",
    eligibleKillCredit = {},
    playerPetSummons = {},
    sessionKillCount = 0,
    CombatCreatureDiedQueue = {
        push = function(_, guid) queued[#queued + 1] = guid end
    },
    ObservedCorpseQueue = {
        push = function(_, guid) observed[#observed + 1] = guid end
    },
    CombatDamageDoneQueue = { push = function() end },
    getNpcIdFromUUID = function(_, guid) return guid == target and 42 or 0 end,
    getGuidFromUUID = function(_, guid) return guid == target and 123 or 0 end,
    UnitIsTapDenied = function() return tapDenied end
}

local env = setmetatable({
    COMBATLOG_OBJECT_TYPE_NPC = 1,
    COMBATLOG_OBJECT_TYPE_PLAYER = 2,
    COMBATLOG_OBJECT_TYPE_PET = 4,
    COMBATLOG_OBJECT_TYPE_GUARDIAN = 8,
    COMBATLOG_OBJECT_REACTION_HOSTILE = 16,
    bit = { band = function(value, mask) return value % (mask * 2) >= mask and mask or 0 end },
    UnitGUID = function() return selectedTarget end,
    UnitIsDeadOrGhost = function() return selectedDead end,
    GetTime = function() return now end,
}, { __index = _G })
local chunk = assert(loadfile("Addons/DataToColor/EventHandlers.lua"))
setfenv(chunk, env)
chunk("DataToColor", { addon })

local function reset(eligible, denied)
    addon.eligibleKillCredit[target] = eligible
    addon.lastPolledDeathGUID = nil
    addon.lastHandledTargetDeathGUID = nil
    addon.sessionKillCount = 0
    tapDenied = denied
    queued = {}
end

local function combatDeath(subEvent)
    addon:OnCombatEvent(0, subEvent, false, "None", nil, 0, 0, target, nil,
        env.COMBATLOG_OBJECT_TYPE_NPC, 0)
end

reset(true, false)
combatDeath("UNIT_DIED")
addon:HandleTargetDeath(target, false, false, true)
combatDeath("PARTY_KILL")
assert(addon.sessionKillCount == 1 and #queued == 1 and queued[1] == 123)

reset(true, false)
addon:HandleTargetDeath(target, false, false, true)
combatDeath("UNIT_DIED")
assert(addon.sessionKillCount == 1 and #queued == 1 and queued[1] == 123)

reset(nil, false)
addon:HandleTargetDeath(target, false, false, true)
combatDeath("UNIT_DIED")
assert(addon.sessionKillCount == 0 and #queued == 0)

reset(true, true)
addon:HandleTargetDeath(target, true, false, true)
combatDeath("UNIT_DIED")
assert(addon.sessionKillCount == 0 and #queued == 0)

reset(nil, false)
addon:HandleTargetDeath(target, false, false, true)
addon:OnCombatEvent(0, "SPELL_PERIODIC_DAMAGE", false, addon.playerGUID, nil, 0, 0,
    target, nil, env.COMBATLOG_OBJECT_TYPE_NPC, 0)
addon:HandleTargetDeath(target, false, false, true)
assert(addon.sessionKillCount == 1 and #queued == 1)

reset(nil, false)
addon:RememberLiveTargetForCorpse(target, false)
addon:HandleTargetDeath(target, false, false, true)
selectedDead = true
addon:OnPlayerTargetDied()
assert(#observed == 1 and observed[1] == 123 and #queued == 0 and addon.sessionKillCount == 0)

addon:RememberLiveTargetForCorpse(target, false)
addon.lastObservedTargetGUID = target
selectedTarget = nil
addon:OnPlayerTargetDied()
assert(#observed == 2 and #queued == 0)

addon:RememberLiveTargetForCorpse(target, true)
addon:OnPlayerTargetDied()
assert(#observed == 2)

addon:RememberLiveTargetForCorpse(target, false)
now = now + 2
addon:OnPlayerTargetDied()
assert(#observed == 2)

addon:RememberLiveTargetForCorpse(target, false)
selectedTarget = target
selectedDead = false
addon:OnPlayerTargetDied()
assert(#observed == 2)

print("Kill credit regression: PASS")
