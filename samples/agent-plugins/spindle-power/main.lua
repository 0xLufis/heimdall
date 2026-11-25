-- spindle-power: a Lua service plugin for the Heimdall edge agent (docs/api/LUA_AGENT_API.md).
--
-- Reads the spindle speed and torque the agent's PLC driver collects, derives the mechanical
-- spindle power P[kW] = torque[Nm] * speed[rpm] * 2*pi / 60 / 1000, sends it to the backend as a
-- metric, remembers the peak across restarts and raises an event when the power exceeds a limit.
-- Capabilities: plc.read (the two symbols), localapi (telemetry.emit, events.emit).

local cfg = {
    speed = agent.config("speedSymbol"), -- e.g. 'Line1/SpindleRpm'
    torque = agent.config("torqueSymbol"), -- e.g. 'Line1/SpindleTorqueNm'
    limit_kw = agent.config("limitKw"),
}

local over_limit = false

-- Pure helper, exported for the tests through the global table.
function spindle_power_kw(torque_nm, speed_rpm)
    return torque_nm * speed_rpm * 2 * math.pi / 60 / 1000
end

function on_start()
    log.info("spindle-power watching " .. cfg.speed .. " and " .. cfg.torque .. ", limit " .. cfg.limit_kw .. " kW")
end

function on_tick(dt)
    local values, missing = plc.read_many({ cfg.speed, cfg.torque })
    local speed, torque = values[cfg.speed], values[cfg.torque]
    if speed == nil or torque == nil then
        -- Never invent a value: no reading, no metric.
        for symbol, reason in pairs(missing) do
            log.debug(symbol .. ": " .. reason)
        end
        return
    end

    local kw = spindle_power_kw(torque, speed)
    telemetry.emit("spindle_power_kw", kw, { unit = "kW" })

    local peak = kv.get("peak_kw") or 0
    if kw > peak then
        kv.set("peak_kw", kw)
    end

    if kw > cfg.limit_kw and not over_limit then
        over_limit = true
        events.emit(
            "Warning",
            string.format("Spindle power %.1f kW above %.1f kW", kw, cfg.limit_kw),
            { power_kw = kw, limit_kw = cfg.limit_kw, at = time.now() }
        )
    elseif kw <= cfg.limit_kw then
        over_limit = false
    end
end

-- POST /api/plugins/spindle-power/actions/peak  -> { peak_kw = ... }
-- POST /api/plugins/spindle-power/actions/reset -> { peak_kw = 0 }
function on_action(name, args)
    if name == "reset" then
        kv.set("peak_kw", 0)
    end
    return { peak_kw = kv.get("peak_kw") or 0 }
end

function on_stop()
    log.info("spindle-power stopping, peak " .. (kv.get("peak_kw") or 0) .. " kW")
end
