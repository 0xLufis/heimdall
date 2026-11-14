import type { LuaScriptTriggerType } from '~/types/lua'

/** Starter scripts of the scripts page (one per trigger family). */
export interface LuaScriptTemplate {
  key: string
  label: string
  name: string
  triggerType: LuaScriptTriggerType
  code: string
}

export const NEW_SCRIPT_CODE = `-- Heimdall Sandboxed Lua Script
print('Executing custom plant automation rule...')

-- 1. Query machines
local active_machines = machines.list({ status = 'active' })
print('Active production stations: ' .. #active_machines)

-- 2. Inspect telemetry
for i = 1, #active_machines do
    local m = active_machines[i]
    local temp = telemetry.get_latest(m.id, 'temperature')
    if temp ~= nil and temp > 75.0 then
        print('Alert: Overheating detected on ' .. m.custom_identifier .. ': ' .. temp .. ' °C')
    end
end

return { status = 'Evaluation completed', evaluated_count = #active_machines }
`

export const SCRIPT_TEMPLATES: LuaScriptTemplate[] = [
  {
    key: 'telemetry',
    label: 'Telemetry Anomaly Spike Watchdog',
    name: 'Spindle Vibration & Temperature Watchdog',
    triggerType: 'TelemetryChange',
    code: `local machine_id = context_machine_id or '11111111-1111-1111-1111-111111111111'
local vib = telemetry.get_latest(machine_id, 'spindle_vibration')
local temp = telemetry.get_latest(machine_id, 'temperature')

print('Evaluating telemetry for machine: ' .. machine_id)
print('Current Vibration: ' .. tostring(vib) .. ' G, Temperature: ' .. tostring(temp) .. ' °C')

local history = telemetry.get_history(machine_id, 'spindle_vibration', 10)
local avg_vib = telemetry.moving_average(history, 5)

if vib ~= nil and avg_vib ~= nil and vib > (avg_vib * 1.5) then
    print('WARNING: Spindle vibration spike detected!')
    local spike_res = telemetry.detect_spike(vib, history, 2.0)
    if spike_res.is_spike then
        local t = tickets.create({
            title = '[AUTO-TELEMETRY] Excessive Spindle Vibration Spike',
            machine_id = machine_id,
            priority = 'High',
            sla_hours = 4.0
        })
        print('Created ticket: ' .. t.id)
        return t.id
    end
end
return 'Telemetry baseline normal'
`
  },
  {
    key: 'sla',
    label: 'SLA Preventive Maintenance Scheduler',
    name: 'SLA Preventive Maintenance Scheduler',
    triggerType: 'SlaPreventiveCheck',
    code: `print('Running Plant SLA Preventive Maintenance Scan...')
local machines_list = machines.list({ status = 'active' })

for i = 1, #machines_list do
    local m = machines_list[i]
    local hours = telemetry.get_latest(m.id, 'runtime_hours') or 0.0
    if hours >= 1400.0 then
        local existing = tickets.list({ machine_id = m.id, status = 'Open' })
        if #existing == 0 then
            local pm = tickets.trigger_preventive_maintenance(m.id, '1500h Periodic Overhaul', {
                priority = 'Medium',
                sla_hours = 24.0
            })
            print('Preventive maintenance ticket created: ' .. pm.id)
        end
    end
end
return 'SLA evaluation complete'
`
  },
  {
    key: 'scheduled',
    label: 'Nightly Shift Report (scheduled)',
    name: 'Nightly Station Health Report',
    triggerType: 'Scheduled',
    code: `-- Runs on its schedule (see the Schedule panel). Context:
--   context_scheduled_for            occurrence (ISO time)
--   context_run_trigger              Schedule | CatchUp | RunNow
--   context_target_station_ids       stations picked in the schedule (may be empty: all)
local targets = context_target_station_ids or {}
local stations = {}
if #targets > 0 then
    for _, id in ipairs(targets) do
        local m = machines.get(id)
        if m then table.insert(stations, m) end
    end
else
    stations = machines.list({})
end

local down = 0
for _, m in ipairs(stations) do
    if not machines.is_operational(m.id) then
        down = down + 1
        print('Not operational: ' .. (m.custom_identifier or m.name))
    end
end
print(string.format('%d of %d stations operational (run for %s)', #stations - down, #stations, tostring(context_scheduled_for)))
return { checked = #stations, not_operational = down }
`
  },
  {
    key: 'ui',
    label: 'Dynamic UI Extension Actions & Badges',
    name: 'Plant Dynamic UI Extension',
    triggerType: 'UiExtension',
    code: `print('Registering Dynamic UI Extensions...')

-- Server handler: runs on the backend (may write plant data).
ui.register_action({
    id = 'action_recalibrate_spindle',
    title = 'Recalibrate Spindle Drive',
    description = 'Executes closed-loop zero-offset calibration on the station axis drive.',
    target = 'machine',
    icon = 'i-lucide-wrench',
    color = 'indigo',
    handler = function(ctx)
        print('Recalibration triggered for machine ' .. tostring(ctx and ctx.machine_id))
        return { status = 'Calibration routine dispatched successfully' }
    end
})

-- Browser script: runs in the viewer's browser (read-only: ctx, ui.toast, ui.badge, fmt.*).
ui.register_action({
    id = 'action_station_summary',
    title = 'Station summary',
    target = 'machine',
    props = {
        client_script = [[
            local s = ctx.station or {}
            ui.toast((s.name or 'Station') .. ' is ' .. (s.status or 'unknown'), 'info')
            return 'Checked at ' .. fmt.datetime(ctx.now)
        ]]
    }
})

ui.register_badge({
    id = 'badge_sla_risk',
    title = 'SLA Critical',
    target = 'ticket',
    color = 'red',
    -- Optional browser script: return a label (or false to hide the badge).
    props = { client_script = [[ if ctx.ticket and ctx.ticket.priority == 'Critical' then return 'SLA Critical' end return false ]] }
})

return true
`
  }
]
