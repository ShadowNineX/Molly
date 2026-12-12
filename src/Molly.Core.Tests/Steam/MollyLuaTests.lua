-- Run from the repository root with Lua 5.4. Simulate UE4SS without starting the game.
local source = assert(io.open("src/Molly.Core/Steam/Molly.lua", "rb"))
local script = source:read("*a")
source:close()

local notified, init, loaded, renamed, unregistered
local replies, calls = {}, 0
local session = "123456781234123412341234567890ab"
local key = session .. ":42"
local timers, async, game = {}, {}, {}
local nextHandle, publications, shutdowns, now = 0, 0, 0, 1000
local publishing, retry, background = true, true, false

local environment = setmetatable({
    ModRef = {},
    package = { loadlib = function(path, name)
        assert(path == [[C:\DRG\ue4ss\Mods\Molly\Molly.Runtime.dll]])
        if name == "luaopen_molly" then
            return function(arg) assert(arg == true) return publishing and arg or nil end
        elseif name == "molly_publish_lobby" then
            return function(arg)
                assert(not background and arg == true)
                publications = publications + 1
                return retry and arg or nil
            end
        end
        assert(name == "molly_shutdown")
        return function() shutdowns = shutdowns + 1 end
    end },
    RegisterInitGameStatePostHook = function(fn) init = fn end,
    RegisterLoadMapPostHook = function(fn) loaded = fn end,
    RegisterHook = function(name, _, post)
        assert(name == "/Script/FSD.FSDGameUserSettings:SetGameServerName")
        renamed = post
        return 7, 8
    end,
    UnregisterHook = function(name, pre, post)
        assert(name:match("SetGameServerName$") and pre == 7 and post == 8)
        unregistered = true
    end,
    NotifyOnNewObject = function(class, fn)
        assert(class == "/Game/UI/Modding/ITM_Modding_ToolTip_Entry.ITM_Modding_ToolTip_Entry_C")
        notified = fn
    end,
    ExecuteAsync = function(fn) table.insert(async, fn) end,
    ExecuteInGameThreadWithDelay = function(ms, fn)
        nextHandle = nextHandle + 1
        timers[nextHandle] = { delay = ms, run = fn }
        return nextHandle
    end,
    CancelDelayedAction = function(handle) assert(timers[handle]) timers[handle] = nil end,
    ExecuteInGameThread = function(fn) table.insert(game, fn) end,
    FText = function(text) return { text = text } end,
    os = { time = function() return now end },
    io = { open = function(path, mode)
        assert(background and path == [[\\.\pipe\Molly.DRG.]] .. session and mode == "r+b")
        calls = calls + 1
        return {
            write = function(_, value) assert(value == "42\n") return true end,
            flush = function() return true end,
            read = function() return table.remove(replies, 1) end,
            close = function() end
        }
    end }
}, { __index = _G })

local function runTimers(delay)
    local batch = {}
    for handle, timer in pairs(timers) do
        if not delay or timer.delay == delay then
            timers[handle] = nil
            table.insert(batch, timer.run)
        end
    end
    for _, run in ipairs(batch) do run() end
    return #batch
end

local function runAsync()
    background = true
    while #async > 0 do table.remove(async, 1)() end
    background = false
end

local function runGame()
    while #game > 0 do table.remove(game, 1)() end
end

local function idle()
    assert(not next(timers) and #async == 0 and #game == 0)
end

local function start()
    assert(load(script, [[@C:\DRG\ue4ss\Mods\Molly\Scripts\main.lua]], "t", environment))()
    assert(notified and environment.ModRef.OnUnload)
end

start()
assert(init and loaded and renamed and publications == 0)
init()
loaded()
assert(runTimers(250) == 1 and publications == 1)
retry = false
assert(runTimers(250) == 1 and publications == 2)
idle()
renamed()
assert(runTimers() == 1 and publications == 3)
idle()
retry = true
loaded()
for _ = 1, 7 do assert(runTimers() == 1) end
idle()

local function row(id)
    local widget = { key = id, valid = true, visible = true, title = "42" }
    function widget:IsValid() assert(not background) return self.valid end
    function widget:IsVisible() assert(not background) return self.visible end
    widget.MollyPendingId = { ToString = function() return widget.key end }
    widget.Name_Label = {
        IsValid = function() return widget.valid end,
        SetText = function(_, value) assert(not background) widget.title = value.text end
    }
    notified(widget)
    return widget
end

for _, invalid in ipairs({ "", "42", "abc:42", session .. ":042", session .. ":0", session .. ":2147483648" }) do
    row(invalid)
end
row(key).visible = false
runTimers(80)
assert(calls == 0)
idle()

-- Hover ends before the pending reply can be retried.
local abandoned = row(key)
replies = { "P" }
runTimers(80)
runAsync()
runGame()
abandoned.visible = false
runTimers()
assert(calls == 1)
idle()

local unavailable = row(key)
replies = { "X" }
runTimers(80)
runAsync()
runGame()
row(key)
runTimers(80)
assert(calls == 2 and unavailable.title == "42")
idle()

now = now + 31
local first, second, recycled, native, gone = row(key), row(key), row(key), row(key), row(key)
replies = { "P", "TDvärg & Co." }
runTimers(80)
assert(#async == 1)
runAsync()
runGame()
assert(calls == 3 and runTimers(250) == 1)
runAsync()
assert(calls == 4 and #game == 1 and first.title == "42")
recycled.key = session .. ":43"
native.key, native.title = "", "From DRG"
gone.valid = false
runGame()
assert(first.title == "Dvärg & Co." and second.title == first.title)
assert(recycled.title == "42" and native.title == "From DRG" and gone.title == "42")
local cached = row(key)
runTimers(80)
assert(cached.title == first.title and calls == 4)
idle()

-- Unload with a pending publication, a queued read and a new row.
loaded()
row(session .. ":43")
runTimers(80)
row(key)
environment.ModRef.OnUnload()
loaded()
runAsync()
assert(unregistered and shutdowns == 1 and calls == 4)
idle()

publishing, init, loaded, renamed = false, nil, nil, nil
start()
assert(not init and not loaded and not renamed)
idle()
environment.ModRef.OnUnload()
assert(shutdowns == 2)
print("PASS: bounded Steam events, idle and stale hovers, coalescing, caching and unload.")
