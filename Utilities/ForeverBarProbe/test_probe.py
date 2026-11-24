"""Offline Lua smoke test; requires lupa (not needed by the addon)."""
from pathlib import Path
from lupa import LuaRuntime

lua = LuaRuntime(unpack_returned_tuples=True)
lua.execute(r'''
frames = {}
local methods = {}
function methods:SetSize(...) end
function methods:SetPoint(...) end
function methods:SetFrameStrata(...) end
function methods:SetMovable(...) end
function methods:EnableMouse(...) end
function methods:RegisterForDrag(...) end
function methods:SetBackdrop(...) end
function methods:SetBackdropColor(...) end
function methods:SetText(...) end
function methods:SetStatusBarTexture(...) end
function methods:SetStatusBarColor(...) end
function methods:SetAllPoints(...) end
function methods:SetColorTexture(...) end
function methods:SetMinMaxValues(...) end
function methods:SetValue(...) end
function methods:RegisterEvent(...) end
function methods:SetScript(name, fn) self[name] = fn end
function methods:Show() self.shown = true end
function methods:Hide() self.shown = false end
function methods:IsShown() return self.shown end
function methods:CreateFontString() return setmetatable({}, {__index = methods}) end
function methods:CreateTexture() return setmetatable({}, {__index = methods}) end
function CreateFrame(kind)
  local f = setmetatable({shown = true}, {__index = methods})
  table.insert(frames, f)
  return f
end
function GetBuildInfo() return nil,nil,nil,16001 end
function UnitExists(unit) return unit == "pet" and hasPet or unit == "target" and hasTarget end
function UnitHealth(unit) if failUnit == unit then error('simulated failure') end return 50 end
function UnitHealthMax(unit) return 100 end
function UnitPower(unit) return 50 end
function UnitPowerMax(unit) return 100 end
SlashCmdList = {}
UIParent = {}
hasTarget = true
hasPet = true
''')
source = Path(__file__).resolve().parents[2] / "Addons" / "DataToColor" / "ForeverProbe.lua"
lua.execute(source.read_text(encoding="utf-8"))
lua.execute('frames[1].OnEvent(); assert(frames[2].shown and frames[3].shown and frames[4].shown and frames[5].shown)')
lua.execute('failUnit="target"; frames[1].OnEvent(); assert(frames[2].shown and frames[3].shown and not frames[4].shown)')
lua.execute('failUnit=nil; hasTarget=false; frames[1].OnEvent(); assert(not frames[4].shown)')
lua.execute('failUnit="player"; frames[1].OnEvent(); assert(not frames[2].shown and frames[3].shown)')
lua.execute('failUnit="pet"; frames[1].OnEvent(); assert(not frames[5].shown)')
lua.execute('failUnit=nil; hasPet=false; frames[1].OnEvent(); assert(not frames[5].shown)')
print("Forever probe visibility: PASS")

# Exercise the real wrapper in isolation, including the sticky unknown flag.
versions = source.with_name("Versions.lua").read_text(encoding="utf-8")
wrapper = versions[versions.index("local function ModernAura"):versions.index("local WOW_PROJECT_ID")]
aura = LuaRuntime(unpack_returned_tuples=True)
aura.execute('''
DataToColor = {}
C_UnitAuras = {}
function C_UnitAuras.GetAuraDataByIndex() return currentAura end
function issecretvalue(value) return value == secret end
secret = {}
''')
aura.execute(wrapper)
aura.execute('''
currentAura = nil
assert(DataToColor.UnitBuff("player",1) == nil and not DataToColor.AuraDataRestricted)
currentAura = { name="Test", icon=1, applications=1, duration=10, expirationTime=10, spellId=123 }
assert(DataToColor.UnitBuff("player",1) == "Test" and not DataToColor.AuraDataRestricted)
currentAura.icon = secret
assert(DataToColor.UnitBuff("player",1) == nil and DataToColor.AuraDataRestricted)
currentAura = nil
assert(DataToColor.UnitBuff("player",1) == nil and DataToColor.AuraDataRestricted)
''')
print("Forever aura restriction marker: PASS")

main = source.with_name("DataToColor.lua").read_text(encoding="utf-8")
flush_code = main[main.index("function DataToColor:SafeFlushState()"):main.index("function DataToColor:ConsumeChanges()")]
flush = LuaRuntime(unpack_returned_tuples=True)
flush.execute('''
DataToColor = {}
function DataToColor:Print(message) lastMessage = message end
function DataToColor:FushState() if shouldFail then error("test refresh error") end end
''')
flush.execute(flush_code)
flush.execute('''
shouldFail = true
DataToColor:SafeFlushState()
assert(DataToColor.FlushFailed and DataToColor.LastFlushError:find("test refresh error"))
assert(lastMessage:find("Flush failed"))
shouldFail = false
DataToColor:SafeFlushState()
assert(not DataToColor.FlushFailed and DataToColor.LastFlushError == nil)
''')
print("Forever refresh failure and recovery: PASS")
