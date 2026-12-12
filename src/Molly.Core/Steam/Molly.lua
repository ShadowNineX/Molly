-- UE4SS supplies the absolute script path as the Lua chunk name.
local folder = assert(debug.getinfo(1, "S").source:match("^@(.+)[/\\][Ss]cripts[/\\]main%.lua$"))
local dll = folder .. "\\Molly.Runtime.dll"
local start = assert(package.loadlib(dll, "luaopen_molly"))
local publish = assert(package.loadlib(dll, "molly_publish_lobby"))
local shutdown = assert(package.loadlib(dll, "molly_shutdown"))
local stopped = false
local timers = {}
local pending = {}
local cache = {}
local cacheOrder = {}
local serverName = "/Script/FSD.FSDGameUserSettings:SetGameServerName"
local preName, postName
local rowClass = "/Game/UI/Modding/ITM_Modding_ToolTip_Entry.ITM_Modding_ToolTip_Entry_C"

-- UE4SS removes its object and map listeners when the mod unloads. Stop our
-- queued work first, including the native pipe listener. Never shut down Steam.
ModRef.OnUnload = function()
    stopped = true
    shutdown()
    pending = {}
    for handle in pairs(timers) do CancelDelayedAction(handle) end
    if preName then UnregisterHook(serverName, preName, postName) end
end

local function later(ms, callback)
    local handle
    handle = ExecuteInGameThreadWithDelay(ms, function()
        timers[handle] = nil
        if not stopped then callback() end
    end)
    timers[handle] = true
    return handle
end

-- Each native call either echoes its true argument or returns no Lua values.
-- Only retry while Steam is still creating the lobby, never after publication.
if start(true) then
    local delays = { 250, 250, 500, 1000, 2000, 4000, 8000 }
    local timer
    local function attempt(index)
        timer = later(delays[index], function()
            timer = nil
            if publish(true) and index < #delays then attempt(index + 1) end
        end)
    end
    local function changed()
        if stopped then return end
        if timer then
            CancelDelayedAction(timer)
            timers[timer] = nil
        end
        attempt(1)
    end
    RegisterInitGameStatePostHook(changed)
    RegisterLoadMapPostHook(changed)
    -- Older builds may not expose this UFunction. Keep the session hooks active.
    local ok, pre, post = pcall(RegisterHook, serverName, function() end, changed)
    if ok then preName, postName = pre, post end
    changed()
end

local function requestOf(row)
    if not row:IsValid() or not row:IsVisible() then return nil end
    local field = row.MollyPendingId
    if not field then return nil end
    return field:ToString()
end

local function poll(session, id)
    local pipe = io.open([[\\.\pipe\Molly.DRG.]] .. session, "r+b")
    if not pipe then return nil end
    local reply
    if pipe:write(id .. "\n") and pipe:flush() then
        reply = pipe:read("*l")
    end
    pipe:close()
    return reply
end

local function display(row, title)
    if row.Name_Label and row.Name_Label:IsValid() then row.Name_Label:SetText(FText(title)) end
end

local function remember(key, title)
    if not cache[key] then
        if #cacheOrder == 256 then cache[table.remove(cacheOrder, 1)] = nil end
        table.insert(cacheOrder, key)
    end
    cache[key] = { title = title, retryAt = os.time() + 30 }
end

local function resolve(key, session, id, request)
    -- Validate row ownership on the game thread before every asynchronous read.
    local rows = request.rows
    for i = #rows, 1, -1 do
        if requestOf(rows[i]) ~= key then table.remove(rows, i) end
    end
    if #rows == 0 then
        pending[key] = nil
        return
    end
    ExecuteAsync(function()
        if stopped then return end
        local reply = poll(session, id)
        ExecuteInGameThread(function()
            if stopped or pending[key] ~= request then return end
            if (not reply or reply == "P") and request.remaining > 0 then
                request.remaining = request.remaining - 1
                later(250, function() resolve(key, session, id, request) end)
                return
            end
            pending[key] = nil
            local title = reply and reply:match("^T(.+)$")
            if title or reply == "X" then remember(key, title) end
            if not title then return end
            for _, row in ipairs(rows) do
                if requestOf(row) == key then display(row, title) end
            end
        end)
    end)
end

NotifyOnNewObject(rowClass, function(row)
    if stopped then return end
    -- Give Construct a chance to resolve local titles and discard brief hovers.
    later(80, function()
        local key = requestOf(row)
        if not key then return end
        local session, id = key:match("^([0-9a-f]+):([1-9][0-9]*)$")
        if not session or #session ~= 32 or #id > 10 or tonumber(id) > 2147483647 then return end
        local cached = cache[key]
        if cached and cached.title then
            display(row, cached.title)
        elseif cached and cached.retryAt > os.time() then
            return
        elseif pending[key] then
            table.insert(pending[key].rows, row)
        else
            local request = { rows = { row }, remaining = 24 }
            pending[key] = request
            resolve(key, session, id, request)
        end
    end)
end)
