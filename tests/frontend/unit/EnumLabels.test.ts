import { describe, it, expect } from 'vitest'
import { enumLabel } from '~/utils/enumLabels'

describe('enumLabel', () => {
  it('splits PascalCase into sentence case', () => {
    expect(enumLabel('InProgress')).toBe('In progress')
    expect(enumLabel('BusinessUnit')).toBe('Business unit')
    expect(enumLabel('SubLine')).toBe('Sub line')
    expect(enumLabel('OfficeHours')).toBe('Office hours')
    expect(enumLabel('TelemetryChange')).toBe('Telemetry change')
    expect(enumLabel('ConveyorTransfer')).toBe('Conveyor transfer')
    expect(enumLabel('Technological')).toBe('Technological')
  })
  it('keeps acronyms upper case', () => {
    expect(enumLabel('CncMachining')).toBe('CNC machining')
    expect(enumLabel('UiExtension')).toBe('UI extension')
    expect(enumLabel('PLCRuntime')).toBe('PLC runtime')
    expect(enumLabel('ClientPc')).toBe('Client PC')
  })
  it('reads snake case and the explicit wordings', () => {
    expect(enumLabel('office_hours')).toBe('Office hours')
    expect(enumLabel('HandOff')).toBe('Hand off')
    expect(enumLabel('ToDo')).toBe('To do')
    expect(enumLabel('ETC')).toBe('Other')
  })
  it('leaves labels and user text alone and marks a missing value', () => {
    expect(enumLabel('Line 01 / Assembly')).toBe('Line 01 / Assembly')
    expect(enumLabel('  Paint shop ')).toBe('Paint shop')
    expect(enumLabel(null)).toBe('—')
    expect(enumLabel('')).toBe('—')
  })
})

describe('labels next to the enums that own them', () => {
  it('handover modes and automatic escalations read as words', async () => {
    const { handoverLabel, escalationActorLabel } = await import('~/utils/escalationMatrix')
    expect(handoverLabel('HandOff')).toBe('Hand off')
    expect(handoverLabel('ParallelWork')).toBe('Work in parallel')
    expect(handoverLabel('SomethingNew')).toBe('Something new')
    expect(escalationActorLabel('System:EscalationMatrix')).toBe('automatic, Escalation matrix')
    expect(escalationActorLabel('Iris Joule')).toBe('Iris Joule')
  })
  it('an id without a name is shortened and reads as an id', async () => {
    const { shortId } = await import('~/utils/entityLinks')
    expect(shortId('de30de30-36d4-5366-bfd0-b84a86ad0679')).toBe('de30de30…')
    expect(shortId('L01')).toBe('L01')
    expect(shortId(null)).toBe('—')
  })
})
