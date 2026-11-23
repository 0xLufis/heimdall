import { systemSettingJsonHandler } from '../../utils/systemSettingJson'

/** The fleet telemetry configuration (backend system setting `TelemetryConfigMaster`); `null` until one is saved. */
export default systemSettingJsonHandler('TelemetryConfigMaster', null, 'Failed to save telemetry config')
