-- This module belongs to DataToColor and is only enabled on Forever.
local interfaceVersion = select(4, GetBuildInfo())
if not interfaceVersion or interfaceVersion < 16000 or interfaceVersion >= 16100 then return end

-- Read-only visual probe: restricted values are passed directly to StatusBar.
local panel = CreateFrame("Frame", "ForeverBarProbeFrame", UIParent, "BackdropTemplate")
panel:SetSize(370, 149)
-- Leave the top edge clear for the existing pixel strip.
panel:SetPoint("TOPLEFT", UIParent, "TOPLEFT", 12, -32)
panel:SetFrameStrata("DIALOG")
panel:SetMovable(true)
panel:EnableMouse(true)
panel:RegisterForDrag("LeftButton")
panel:SetScript("OnDragStart", panel.StartMoving)
panel:SetScript("OnDragStop", panel.StopMovingOrSizing)
panel:SetBackdrop({ bgFile = "Interface\\Buttons\\WHITE8X8" })
panel:SetBackdropColor(0.04, 0.04, 0.04, 0.96)

local title = panel:CreateFontString(nil, "OVERLAY", "GameFontNormal")
title:SetPoint("TOPLEFT", 10, -7)
title:SetText("Status  |  drag  |  /fhprobe")

local function MakeBar(label, y, r, g, b)
    local text = panel:CreateFontString(nil, "OVERLAY", "GameFontNormalSmall")
    text:SetPoint("TOPLEFT", 10, y - 3)
    text:SetText(label)
    local bar = CreateFrame("StatusBar", nil, panel)
    bar:SetPoint("TOPLEFT", 110, y)
    bar:SetSize(240, 18)
    bar:SetStatusBarTexture("Interface\\Buttons\\WHITE8X8")
    bar:SetStatusBarColor(r, g, b, 1)
    local bg = bar:CreateTexture(nil, "BACKGROUND")
    bg:SetAllPoints(bar)
    bg:SetColorTexture(0.12, 0.12, 0.12, 1)
    -- Fiducials belong to the panel so they remain visible without a target.
    local left = panel:CreateTexture(nil, "OVERLAY")
    left:SetSize(5, 8)
    left:SetPoint("RIGHT", bar, "LEFT")
    left:SetColorTexture(0.83, 0.07, 0.70, 1)
    local right = panel:CreateTexture(nil, "OVERLAY")
    right:SetSize(5, 8)
    right:SetPoint("LEFT", bar, "RIGHT")
    right:SetColorTexture(0.04, 0.83, 0.76, 1)
    return bar, text
end

local health = MakeBar("Player HP", -29, 0.1, 0.9, 0.2)
local power = MakeBar("Player power", -58, 0.1, 0.5, 1.0)
local target, targetLabel = MakeBar("Target HP", -87, 1.0, 0.2, 0.15)
local pet, petLabel = MakeBar("Pet HP", -116, 0.1, 0.9, 0.2)
local lastError

local function Apply(bar, unit, getter, maximum)
    -- Do not compare, format, store or otherwise operate on secret values.
    bar:SetMinMaxValues(0, maximum(unit))
    bar:SetValue(getter(unit))
end

local function Update()
    -- Hide each bar before updating it. A failed API call must never leave an
    -- old fill visible under a new target or as a fresh player observation.
    local function refresh(bar, unit, getter, maximum)
        bar:Hide()
        local ok, err = pcall(Apply, bar, unit, getter, maximum)
        if ok then bar:Show() end
        return ok, err
    end
    local hpOk, hpError = refresh(health, "player", UnitHealth, UnitHealthMax)
    local powerOk, powerError = refresh(power, "player", UnitPower, UnitPowerMax)
    target:Hide()
    local targetOk, targetError = pcall(function()
        if UnitExists("target") then
            Apply(target, "target", UnitHealth, UnitHealthMax)
            target:Show()
            targetLabel:SetText("Target HP")
        else
            targetLabel:SetText("No target")
        end
    end)
    pet:Hide()
    local petOk, petError = pcall(function()
        if UnitExists("pet") then
            Apply(pet, "pet", UnitHealth, UnitHealthMax)
            pet:Show()
            petLabel:SetText("Pet HP")
        else
            petLabel:SetText("No pet")
        end
    end)
    local err = not petOk and petError or not hpOk and hpError or not powerOk and powerError or not targetOk and targetError
    if err and err ~= lastError then
        lastError = err
        print("Forever Bar Probe: " .. tostring(err))
    elseif not err then
        lastError = nil
    end
end

panel:SetScript("OnEvent", Update)
for _, event in ipairs({"PLAYER_ENTERING_WORLD", "PLAYER_TARGET_CHANGED", "UNIT_PET", "UNIT_HEALTH", "UNIT_MAXHEALTH", "UNIT_POWER_UPDATE", "UNIT_MAXPOWER", "UNIT_DISPLAYPOWER"}) do
    panel:RegisterEvent(event)
end
SLASH_FOREVERBARPROBE1 = "/fhprobe"
SlashCmdList.FOREVERBARPROBE = function()
    if panel:IsShown() then panel:Hide() else panel:Show(); Update() end
end
