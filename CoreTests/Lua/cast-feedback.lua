-- Run with Lua 5.1 from the repository root.
local secret = {}
local queued = {}
local addon = {
    C = { unitPlayer = "player", Spell = { AutoShotId = 75 } },
    Libs = { RangeCheck = {} },
    IsLegacy = function() return false end,
    playerGUID = "Player-test",
    globalTime = 10,
    lastCastEvent = 0,
    lastCastSpellId = 0,
    uiErrorMessageTime = 0,
    InvalidateActionUseableCache = function() end,
    castEventQueue = { push = function(_, event) queued[#queued + 1] = event end }
}
local env = setmetatable({
    COMBATLOG_OBJECT_TYPE_PLAYER = 2,
    COMBATLOG_OBJECT_TYPE_PET = 4,
    COMBATLOG_OBJECT_TYPE_GUARDIAN = 8,
    bit = { band = function() return 0 end },
    GetInventorySlotInfo = function() return 0 end,
    SPELL_FAILED_TOO_CLOSE = "目标过于接近",
    UIErrorsFrame = { AddMessage = function() end },
    issecretvalue = function(value) return value == secret end,
    IsCurrentAction = function(slot) return slot == 1 and secret or false end,
    IsAutoRepeatAction = function(slot) return slot == 2 end
}, { __index = _G })
env._G = env
local function loadAddonFile(file)
    local chunk = assert(loadfile("Addons/DataToColor/" .. file))
    setfenv(chunk, env)
    chunk("DataToColor", { addon })
end
loadAddonFile("EventHandlers.lua")

addon:OnUnitSpellCastSucceeded("UNIT_SPELLCAST_SUCCEEDED", "pet", "cast", secret)
assert(not addon.castFeedbackRestricted and #queued == 0)

addon:OnUnitSpellCastSucceeded("UNIT_SPELLCAST_SUCCEEDED", "player", "cast", secret)
assert(addon.castFeedbackRestricted and #queued == 0)
assert(addon.lastCastEvent == 0 and addon.lastCastSpellId == 0 and addon.uiErrorMessageTime == 0)

addon:OnUnitSpellCastSucceeded("UNIT_SPELLCAST_SUCCEEDED", "player", "cast", 1978, nil)
assert(#queued == 1 and queued[1] == 253 * 65536 + 1978)
assert(addon.lastCastEvent == 999999 and addon.lastCastSpellId == 1978 and addon.uiErrorMessageTime == 10)

addon.uiErrorMessage = 4
addon:OnUnitSpellCastFailed("UNIT_SPELLCAST_FAILED", "player", "cast", 1978)
assert(#queued == 2 and queued[2] == 4 * 65536 + 1978)

addon.castFeedbackRestricted = false
addon:OnCombatEvent(0, "SPELL_CAST_SUCCESS", false, addon.playerGUID, nil, 0, 0,
    "Creature-test", nil, 0, 0, secret)
assert(addon.castFeedbackRestricted and #queued == 2)

loadAddonFile("Query.lua")
addon.castFeedbackRestricted = false
assert(addon:isCurrentAction(1, 2) == 2 and addon.castFeedbackRestricted)

addon:InitializeErrorLists()
addon:OnUIErrorMessage(nil, env.SPELL_FAILED_TOO_CLOSE)
assert(addon.uiErrorMessage == 19, "Too-close UI text maps to the bot's error code")
addon:OnUnitSpellCastFailed("UNIT_SPELLCAST_FAILED", "player", "cast", 75)
assert(queued[3] == 19 * 65536 + 75, "Too-close Auto Shot error is published with its spell ID")

print("Cast feedback regression: PASS")
