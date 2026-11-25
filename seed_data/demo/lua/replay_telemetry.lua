-- Demo telemetry replay helper (used by `scripts/seed_demo_data.py --push-runtime`).
-- Not registered as an automation script: it is executed once through
-- POST /api/v1/lua/execute with the data passed in the request *context*
-- (global `demo_series` = { { machine_id, metric, values = { ... } }, ... }),
-- so no data is ever spliced into Lua source code.
-- Effects: telemetry.emit only (fills the backend's in-memory telemetry buffer
-- that telemetry.get_latest / telemetry.get_history read).

-- Repeatable: a series whose values already are the newest history of its metric is skipped, so
-- running the push twice does not append the same samples again. Returns the number of samples emitted.

if demo_series == nil then
    return "no demo_series in context"
end

local function already_replayed(series)
    local count = #series.values
    if count == 0 then
        return true
    end
    local history = telemetry.get_history(series.machine_id, series.metric, count)
    if #history ~= count then
        return false
    end
    for i = 1, count do
        if math.abs(history[i].value - series.values[i]) > 1e-9 then
            return false
        end
    end
    return true
end

local emitted = 0
for _, series in ipairs(demo_series) do
    if not already_replayed(series) then
        for _, value in ipairs(series.values) do
            telemetry.emit(series.machine_id, series.metric, value, {})
            emitted = emitted + 1
        end
    end
end
return emitted
