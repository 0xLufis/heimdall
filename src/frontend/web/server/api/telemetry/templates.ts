import { systemSettingJsonHandler } from '../../utils/systemSettingJson'

/** The telemetry templates (backend system setting `TelemetryTemplates`); an empty list until some are saved. */
export default systemSettingJsonHandler('TelemetryTemplates', [], 'Failed to save telemetry templates')
